using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// Checking file allocation table entries, cluster chains and cluster ownership.
/// </summary>
public partial class ExFatDoctor
{
    private void CheckMediaEntries()
    {
        if (_fat[0] != ExFatDoctorVolume.MediaEntry)
        {
            AddIssue("MediaEntry", 0, null,
                $"File allocation table entry 0 has value 0x{_fat[0]:x8}, expected 0x{ExFatDoctorVolume.MediaEntry:x8}",
                true);
            SetEntry(0, ExFatDoctorVolume.MediaEntry);
        }

        if (_fat[1] != ExFatDoctorVolume.EndOfChain)
        {
            AddIssue("MediaEntry", 1, null,
                $"File allocation table entry 1 has value 0x{_fat[1]:x8}, expected 0x{ExFatDoctorVolume.EndOfChain:x8}",
                true);
            SetEntry(1, ExFatDoctorVolume.EndOfChain);
        }
    }

    private void SetEntry(uint cluster, uint value)
    {
        if (_fat[cluster] == value)
        {
            return;
        }

        _fat[cluster] = value;
        _fatChanged = true;
    }

    private void Claim(uint cluster)
    {
        _owned[(int)cluster] = true;
        _ownedClusters++;
    }

    private void Release(uint cluster)
    {
        _owned[(int)cluster] = false;
        _ownedClusters--;
    }

    private void ReportProgress() => _progress(Math.Min(_ownedClusters, _allocatedClusters), _allocatedClusters);

    private bool IsAllocated(uint cluster)
    {
        var index = cluster - 2;
        return (_bitmap[index / 8] & (1 << (int)(index % 8))) != 0;
    }

    /// <summary>
    /// Follow and claim fat chain starting with first cluster, which must be usable. Chain is truncated at clusters,
    /// which are invalid, bad or already used by this or another chain. Max clusters limits number of clusters
    /// followed.
    /// </summary>
    private List<uint> FollowChain(uint firstCluster, long? maxClusters, string path)
    {
        var clusters = new List<uint>();
        var cluster = firstCluster;
        while (true)
        {
            Claim(cluster);
            clusters.Add(cluster);

            var next = _fat[cluster];
            if (next == ExFatDoctorVolume.EndOfChain || (maxClusters.HasValue && clusters.Count >= maxClusters))
            {
                break;
            }

            if (next == ExFatDoctorVolume.BadCluster)
            {
                AddIssue("BadClusterInChain", next, path,
                    $"Cluster chain continues with bad cluster after cluster {cluster}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, ExFatDoctorVolume.EndOfChain);
                break;
            }

            if (!_volume.IsPointer(next))
            {
                AddIssue("InvalidFatEntry", cluster, path,
                    $"Cluster {cluster} points to invalid cluster 0x{next:x8}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, ExFatDoctorVolume.EndOfChain);
                break;
            }

            if (_owned[(int)next])
            {
                var isLoop = clusters.Contains(next);
                AddIssue(isLoop ? "ChainLoop" : "CrossLinkedChain", next, path,
                    isLoop
                        ? $"Cluster chain loops back to cluster {next}, chain is truncated at cluster {cluster}"
                        : $"Cluster chain is cross-linked with another directory or file at cluster {next}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, ExFatDoctorVolume.EndOfChain);
                break;
            }

            cluster = next;
        }

        ReportProgress();
        return clusters;
    }

    /// <summary>
    /// Claim contiguous clusters starting with first cluster, which must be usable. Clusters are truncated at
    /// clusters outside cluster heap or already used.
    /// </summary>
    private List<uint> ClaimContiguous(uint firstCluster, long count, string path)
    {
        var clusters = new List<uint>();
        for (var i = 0L; i < count; i++)
        {
            var cluster = (uint)(firstCluster + i);
            if (i > 0 && (!_volume.IsPointer(cluster) || firstCluster + i > uint.MaxValue))
            {
                AddIssue("ContiguousClusters", cluster, path,
                    $"Contiguous clusters starting at cluster {firstCluster} exceed cluster heap, clusters are truncated at cluster {cluster - 1}");
                break;
            }

            if (i > 0 && _owned[(int)cluster])
            {
                AddIssue("CrossLinkedClusters", cluster, path,
                    $"Contiguous clusters starting at cluster {firstCluster} are cross-linked with another directory or file at cluster {cluster}, clusters are truncated at cluster {cluster - 1}");
                break;
            }

            Claim(cluster);
            clusters.Add(cluster);
        }

        ReportProgress();
        return clusters;
    }

    /// <summary>
    /// Clusters used are allocated in allocation bitmap. Allocation bitmap is rebuilt from clusters used, so clusters
    /// not allocated are fixed by rebuild.
    /// </summary>
    private void CheckAllocated(List<uint> clusters, string path, string name)
    {
        var unallocated = clusters.LongCount(x => !IsAllocated(x));
        if (unallocated > 0)
        {
            AddIssue("UnallocatedClusters", clusters[0], path,
                $"{name} uses {unallocated} cluster(s) not allocated in allocation bitmap");
        }
    }

    private string DescribeInvalidCluster(uint cluster, bool noFatChain)
    {
        if (!_volume.IsPointer(cluster))
        {
            return $"invalid cluster {cluster}";
        }

        if (_owned[(int)cluster])
        {
            return $"cluster {cluster}, which is already used by another directory or file";
        }

        return !noFatChain && _fat[cluster] == ExFatDoctorVolume.BadCluster
            ? $"bad cluster {cluster}"
            : $"cluster {cluster}";
    }

    private bool IsUsable(uint cluster, bool noFatChain) =>
        _volume.IsPointer(cluster) && !_owned[(int)cluster] &&
        (noFatChain || _fat[cluster] != ExFatDoctorVolume.BadCluster);

    private async Task<byte[]> ReadClusters(List<uint> clusters, CancellationToken token)
    {
        var data = new byte[clusters.Count * ClusterSize];
        await _volume.ReadClusters(clusters, data, token);
        return data;
    }

    /// <summary>
    /// Resolve clusters of allocation bitmap or up-case table from first cluster and data length. Clusters are
    /// contiguous, if first cluster doesn't have a fat entry, otherwise fat chain is followed. Returns null, if
    /// first cluster is invalid.
    /// </summary>
    private List<uint> ResolveSystemAllocation(uint firstCluster, ulong dataLength, string name)
    {
        var count = (long)((dataLength + (ulong)ClusterSize - 1) / (ulong)ClusterSize);
        if (count == 0 || !IsUsable(firstCluster, false))
        {
            return null;
        }

        var clusters = _fat[firstCluster] == 0
            ? ClaimContiguous(firstCluster, count, name)
            : FollowChain(firstCluster, count, name);
        if (_fat[firstCluster] != 0 && clusters.Count == count && _fat[clusters[^1]] != ExFatDoctorVolume.EndOfChain)
        {
            AddIssue("ChainTooLong", clusters[^1], name,
                $"{name} cluster chain continues after cluster {clusters[^1]}. Chain is truncated");
            SetEntry(clusters[^1], ExFatDoctorVolume.EndOfChain);
        }

        return clusters;
    }
}

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// Checking file allocation tables and cluster chains.
/// </summary>
public partial class Fat32Doctor
{
    /// <summary>
    /// Read file allocation tables. Active fat is used and entries, which are invalid in active fat, are taken
    /// from other fats, if valid there. Fats are compared, if mirroring is enabled.
    /// </summary>
    private async Task ReadFats(CancellationToken token)
    {
        _log("Reading file allocation tables");
        _fat = await _volume.ReadFat(_volume.ActiveFat, token);
        _diskFreeClusters = CountFreeClusters();

        if (Layout.IsMirroringDisabled)
        {
            return;
        }

        for (var fatNumber = 0; fatNumber < Layout.NumberOfFats; fatNumber++)
        {
            if (fatNumber == _volume.ActiveFat)
            {
                continue;
            }

            token.ThrowIfCancellationRequested();

            var copy = await _volume.ReadFat(fatNumber, token);
            long differences = 0;
            for (var cluster = 2; cluster < _fat.Length; cluster++)
            {
                if ((copy[cluster] & Fat32DoctorVolume.EntryMask) == (_fat[cluster] & Fat32DoctorVolume.EntryMask))
                {
                    continue;
                }

                differences++;
                if (!_volume.IsValidEntry(_fat[cluster]) && _volume.IsValidEntry(copy[cluster]))
                {
                    _fat[cluster] = copy[cluster];
                }
            }

            if (differences > 0)
            {
                AddIssue("FatMismatch", 0, null,
                    $"File allocation table {fatNumber + 1} is different from file allocation table {_volume.ActiveFat + 1} in {differences} entries");
                _fatChanged = true;
            }
        }
    }

    private void CheckFatEntries()
    {
        var media = _volume.BootSectorValid ? _volume.BootSector[0x15] : _volume.BackupBootSectorBytes[0x15];
        if ((_fat[0] & 0x0FFFFF00) != 0x0FFFFF00 || (_fat[0] & 0xff) != media)
        {
            AddIssue("MediaEntry", 0, null,
                $"File allocation table entry 0 has value 0x{_fat[0]:x8}, expected media byte 0x{media:x2}", true);
            _fat[0] = 0x0FFFFF00U | media;
            _fatChanged = true;
        }

        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            if (_volume.IsValidEntry(_fat[cluster]))
            {
                continue;
            }

            AddIssue("InvalidFatEntry", cluster, null,
                $"Cluster {cluster} points to invalid cluster {_fat[cluster] & Fat32DoctorVolume.EntryMask}");
            SetEntry(cluster, Fat32DoctorVolume.EndOfChainMarker);
        }
    }

    /// <summary>
    /// Set fat entry keeping reserved upper 4 bits.
    /// </summary>
    private void SetEntry(uint cluster, uint value)
    {
        _fat[cluster] = (_fat[cluster] & ~Fat32DoctorVolume.EntryMask) | (value & Fat32DoctorVolume.EntryMask);
        _fatChanged = true;
    }

    private uint GetEntry(uint cluster) => _fat[cluster] & Fat32DoctorVolume.EntryMask;

    private bool IsFree(uint cluster) => GetEntry(cluster) == 0;

    private bool IsUsable(uint cluster) =>
        _volume.IsPointer(cluster) && Fat32DoctorVolume.IsUsed(_fat[cluster]) && !_owned[(int)cluster];

    /// <summary>
    /// Follow and claim chain starting with first cluster. Chain is truncated at clusters, which are free, bad or
    /// already used by this or another chain.
    /// </summary>
    private List<uint> FollowChain(uint firstCluster, string path)
    {
        var clusters = new List<uint>();
        var cluster = firstCluster;
        while (true)
        {
            _owned[(int)cluster] = true;
            _ownedClusters++;
            clusters.Add(cluster);

            var next = GetEntry(cluster);
            if (next >= Fat32DoctorVolume.EndOfChain || !_volume.IsPointer(next))
            {
                break;
            }

            if (_owned[(int)next])
            {
                AddIssue(clusters.Contains(next) ? "ChainLoop" : "CrossLinkedChain", next, path,
                    clusters.Contains(next)
                        ? $"Cluster chain loops back to cluster {next}, chain is truncated at cluster {cluster}"
                        : $"Cluster chain is cross-linked with another chain at cluster {next}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, Fat32DoctorVolume.EndOfChainMarker);
                break;
            }

            if (!Fat32DoctorVolume.IsUsed(_fat[next]))
            {
                AddIssue("FreeClusterInChain", next, path,
                    $"Cluster chain continues with {(IsFree(next) ? "free" : "bad")} cluster {next}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, Fat32DoctorVolume.EndOfChainMarker);
                break;
            }

            cluster = next;
        }

        ReportProgress();
        return clusters;
    }

    private void ReportProgress() => _progress(Math.Min(_ownedClusters, _usedClusters), _usedClusters);

    /// <summary>
    /// Free clusters in chain from index.
    /// </summary>
    private void FreeClusters(List<uint> clusters, int index)
    {
        for (var i = index; i < clusters.Count; i++)
        {
            SetEntry(clusters[i], 0);
            _owned[(int)clusters[i]] = false;
            _ownedClusters--;
        }

        clusters.RemoveRange(index, clusters.Count - index);
    }
}

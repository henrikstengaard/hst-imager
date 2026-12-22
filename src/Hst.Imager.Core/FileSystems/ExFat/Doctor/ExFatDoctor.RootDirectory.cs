using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// Checking root directory, allocation bitmap, up-case table and volume label entries.
/// </summary>
public partial class ExFatDoctor
{
    /// <summary>
    /// Check root directory with allocation bitmap, up-case table and volume label. Returns root directory or null,
    /// if file system can't be checked.
    /// </summary>
    private async Task<DirectoryState> CheckRootDirectory(CancellationToken token)
    {
        _log("Checking root directory");

        var rootCluster = _volume.BootSector.RootCluster;
        if (_fat[rootCluster] == ExFatDoctorVolume.BadCluster)
        {
            AddIssue("RootDirectory", rootCluster, "/", $"Root directory cluster {rootCluster} is marked bad",
                false, false);
            return null;
        }

        var rootClusters = FollowChain(rootCluster, null, "/");
        var root = new DirectoryState(rootClusters, "/", await ReadClusters(rootClusters, token));
        _directories.Add(root);
        _unverifiedAllocations.Add((rootClusters, "/", "Root directory"));

        var listing = ExFatDirectoryEntries.Read(root.Data);
        if (!await CheckAllocationBitmapEntry(root, listing, token) || !await CheckUpCaseTableEntry(root, listing, token))
        {
            return null;
        }

        CheckVolumeLabel(root, listing);

        // clusters of root directory and allocation bitmap are checked after allocation bitmap is read
        foreach (var (clusters, path, name) in _unverifiedAllocations)
        {
            CheckAllocated(clusters, path, name);
        }

        _unverifiedAllocations.Clear();
        return root;
    }

    private async Task<bool> CheckAllocationBitmapEntry(DirectoryState root, ExFatDirectoryListing listing,
        CancellationToken token)
    {
        var expected = _volume.IsTexFat ? 2 : 1;
        var bitmaps = listing.AllocationBitmaps.Select(x => (Index: x, Number: root.Data[x * 32 + 1] & 1))
            .ToList();
        var active = bitmaps.Where(x => x.Number == _volume.ActiveFat).Select(x => (int?)x.Index).FirstOrDefault();
        if (active == null)
        {
            AddIssue("AllocationBitmap", root.FirstCluster, "/",
                "Root directory doesn't have an allocation bitmap directory entry", false, false);
            return false;
        }

        // extra allocation bitmap entries are removed, inactive allocation bitmap of TexFAT is kept
        var kept = new List<int> { active.Value };
        if (_volume.IsTexFat)
        {
            kept.AddRange(bitmaps.Where(x => x.Number != _volume.ActiveFat).Take(1).Select(x => x.Index));
        }

        var extra = bitmaps.Select(x => x.Index).Except(kept).ToList();
        if (bitmaps.Count != expected && extra.Count > 0)
        {
            AddIssue("AllocationBitmap", root.FirstCluster, "/",
                $"Root directory has {bitmaps.Count} allocation bitmap directory entries, expected {expected}. Extra entries are removed");
            foreach (var index in extra)
            {
                ExFatDirectoryEntries.Delete(root.Data, index, 1);
            }

            root.Changed = true;
        }

        var bitmapLength = (Layout.ClusterCount + 7UL) / 8;
        foreach (var index in kept)
        {
            var firstCluster = ExFatDirectoryEntries.ReadFirstCluster(root.GetEntry(index));
            var dataLength = ExFatDirectoryEntries.ReadDataLength(root.GetEntry(index));
            var isActive = index == active.Value;
            if (dataLength < bitmapLength)
            {
                AddIssue("AllocationBitmap", firstCluster, "/",
                    $"Allocation bitmap has data length {dataLength}, expected at least {bitmapLength}", false,
                    false);
                return false;
            }

            var clusters = ResolveSystemAllocation(firstCluster, dataLength, "Allocation bitmap");
            if (clusters == null || (ulong)clusters.Count * (ulong)ClusterSize < bitmapLength)
            {
                AddIssue("AllocationBitmap", firstCluster, "/",
                    $"Allocation bitmap uses {DescribeInvalidCluster(firstCluster, false)} and can't be read", false,
                    false);
                return false;
            }

            _unverifiedAllocations.Add((clusters, "/", "Allocation bitmap"));
            if (!isActive)
            {
                continue;
            }

            _bitmapClusters = clusters;
            _bitmapData = await ReadClusters(clusters, token);
            _bitmap = _bitmapData.AsSpan(0, (int)bitmapLength).ToArray();
        }

        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            if (IsAllocated(cluster))
            {
                _allocatedClusters++;
            }
        }

        return true;
    }

    private async Task<bool> CheckUpCaseTableEntry(DirectoryState root, ExFatDirectoryListing listing,
        CancellationToken token)
    {
        if (listing.UpCaseTables.Count == 0)
        {
            AddIssue("UpCaseTable", root.FirstCluster, "/",
                "Root directory doesn't have an up-case table directory entry", false, false);
            return false;
        }

        if (listing.UpCaseTables.Count > 1)
        {
            AddIssue("UpCaseTable", root.FirstCluster, "/",
                $"Root directory has {listing.UpCaseTables.Count} up-case table directory entries, expected 1. Extra entries are removed");
            foreach (var extraIndex in listing.UpCaseTables.Skip(1))
            {
                ExFatDirectoryEntries.Delete(root.Data, extraIndex, 1);
            }

            root.Changed = true;
        }

        var index = listing.UpCaseTables[0];
        var storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(root.GetEntry(index)[4..]);
        var firstCluster = ExFatDirectoryEntries.ReadFirstCluster(root.GetEntry(index));
        var dataLength = ExFatDirectoryEntries.ReadDataLength(root.GetEntry(index));

        var clusters = dataLength is > 0 and <= 128 * 1024
            ? ResolveSystemAllocation(firstCluster, dataLength, "Up-case table")
            : null;
        if (clusters != null)
        {
            _unverifiedAllocations.Add((clusters, "/", "Up-case table"));
        }

        byte[] table = null;
        if (clusters != null && (ulong)clusters.Count * (ulong)ClusterSize >= dataLength)
        {
            table = (await ReadClusters(clusters, token)).AsSpan(0, (int)dataLength).ToArray();
            var checksum = ExFatDirectoryEntries.CalculateTableChecksum(table);
            if (checksum == storedChecksum)
            {
                _upCase = ExFatDirectoryEntries.DecodeUpCaseTable(table);
                return true;
            }

            AddIssue("UpCaseTable", firstCluster, "/",
                $"Up-case table has checksum 0x{checksum:x8}, expected 0x{storedChecksum:x8}. Recommended up-case table is written",
                false, CanRewriteUpCaseTable(clusters));
        }
        else
        {
            AddIssue("UpCaseTable", firstCluster, "/",
                $"Up-case table with data length {dataLength} uses {DescribeInvalidCluster(firstCluster, false)} and can't be read. Recommended up-case table is written",
                false, CanRewriteUpCaseTable(clusters));
        }

        // recommended up-case table is used for name hashes, when up-case table is damaged
        _upCase = ExFatDirectoryEntries.DecodeUpCaseTable(ExFatUpCaseTable.CompressedTable);
        if (!CanRewriteUpCaseTable(clusters))
        {
            return true;
        }

        // up-case table is truncated to clusters used by recommended up-case table
        var tableBytes = ExFatDirectoryEntries.CreateUpCaseTableBytes();
        var count = (int)((tableBytes.Length + ClusterSize - 1) / ClusterSize);
        for (var i = count; i < clusters.Count; i++)
        {
            Release(clusters[i]);
        }

        if (_fat[clusters[0]] != 0)
        {
            SetEntry(clusters[count - 1], ExFatDoctorVolume.EndOfChain);
        }

        clusters.RemoveRange(count, clusters.Count - count);
        _upCaseClusters = clusters;
        _upCaseRewrite = new byte[count * ClusterSize];
        tableBytes.CopyTo(_upCaseRewrite, 0);

        BinaryPrimitives.WriteUInt32LittleEndian(root.GetEntry(index)[4..], ExFatUpCaseTable.TableChecksum);
        ExFatDirectoryEntries.WriteDataLength(root.GetEntry(index), (ulong)tableBytes.Length);
        root.Changed = true;
        return true;
    }

    private bool CanRewriteUpCaseTable(List<uint> clusters) =>
        clusters != null && clusters.Count * ClusterSize >= ExFatUpCaseTable.CompressedTable.Length * 2;

    private void CheckVolumeLabel(DirectoryState root, ExFatDirectoryListing listing)
    {
        if (listing.VolumeLabels.Count > 1)
        {
            AddIssue("VolumeLabel", root.FirstCluster, "/",
                $"Root directory has {listing.VolumeLabels.Count} volume label directory entries, expected 1. Extra entries are removed",
                true);
            foreach (var index in listing.VolumeLabels.Skip(1))
            {
                ExFatDirectoryEntries.Delete(root.Data, index, 1);
            }

            root.Changed = true;
        }

        if (listing.VolumeLabels.Count == 0)
        {
            return;
        }

        var entry = root.GetEntry(listing.VolumeLabels[0]);
        if (entry[1] > ExFatDirectoryEntries.MaxVolumeLabelLength)
        {
            AddIssue("VolumeLabel", root.FirstCluster, "/",
                $"Volume label has length {entry[1]}, max length is {ExFatDirectoryEntries.MaxVolumeLabelLength}. Volume label is truncated",
                true);
            entry[1] = ExFatDirectoryEntries.MaxVolumeLabelLength;
            root.Changed = true;
        }
    }
}

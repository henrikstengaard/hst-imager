using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// Checking directories, entry sets and their allocations.
/// </summary>
public partial class ExFatDoctor
{
    /// <summary>
    /// Check root directory and all directories and files in it.
    /// </summary>
    private async Task CheckDirectories(DirectoryState root, CancellationToken token)
    {
        _log("Checking directories and files");

        var queue = new Queue<DirectoryState>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            await CheckDirectory(queue.Dequeue(), queue, root, token);
        }
    }

    private async Task CheckDirectory(DirectoryState directory, Queue<DirectoryState> queue, DirectoryState root,
        CancellationToken token)
    {
        var isRoot = directory == root;
        var listing = ExFatDirectoryEntries.Read(directory.Data);

        if (!isRoot)
        {
            _result.Stats.Directories++;
            var systemEntries = listing.AllocationBitmaps.Concat(listing.UpCaseTables).Concat(listing.VolumeLabels)
                .ToList();
            if (systemEntries.Count > 0)
            {
                AddIssue("InvalidEntry", directory.FirstCluster, directory.Path,
                    $"Directory has {systemEntries.Count} allocation bitmap, up-case table or volume label directory entries, which are only allowed in root directory. Entries are removed");
                foreach (var index in systemEntries)
                {
                    ExFatDirectoryEntries.Delete(directory.Data, index, 1);
                }

                directory.Changed = true;
            }
        }

        if (listing.OrphanSecondaryEntries.Count > 0)
        {
            AddIssue("OrphanSecondaryEntry", directory.FirstCluster, directory.Path,
                $"Directory has {listing.OrphanSecondaryEntries.Count} secondary directory entries without a primary directory entry. Entries are removed",
                true);
            foreach (var index in listing.OrphanSecondaryEntries)
            {
                ExFatDirectoryEntries.Delete(directory.Data, index, 1);
            }

            directory.Changed = true;
        }

        if (listing.UnknownCriticalEntries.Count > 0)
        {
            AddIssue("UnknownEntry", directory.FirstCluster, directory.Path,
                $"Directory has {listing.UnknownCriticalEntries.Count} critical directory entries of unknown type",
                true, false);
        }

        foreach (var allocation in listing.OtherAllocations)
        {
            CheckOtherAllocation(directory, allocation);
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var set in listing.Sets)
        {
            token.ThrowIfCancellationRequested();
            await CheckEntrySet(directory, set, names, queue, token);
        }
    }

    private async Task CheckEntrySet(DirectoryState directory, ExFatEntrySet set, HashSet<string> names,
        Queue<DirectoryState> queue, CancellationToken token)
    {
        var path = directory.Path == "/" ? $"/{set.Name}" : $"{directory.Path}/{set.Name}";
        if (!set.IsComplete)
        {
            var reason = !set.HasStreamExtension
                ? "doesn't have a stream extension directory entry"
                : set.NameLength == 0
                    ? "has name length 0"
                    : $"has {set.NameEntries} file name directory entries, but name length {set.NameLength} requires {ExFatDirectoryEntries.GetNameEntries(set.NameLength)}";
            AddIssue("InvalidEntrySet", directory.FirstCluster, directory.Path,
                $"Directory entry set at entry {set.Index} {reason}. Entry set is removed");
            ExFatDirectoryEntries.Delete(directory.Data, set.Index, set.Entries);
            directory.Changed = true;
            return;
        }

        var setChanged = false;
        if (set.StoredSecondaryCount != set.SecondaryCount)
        {
            AddIssue("SecondaryCount", directory.FirstCluster, path,
                $"Directory entry set has secondary count {set.StoredSecondaryCount}, but {set.SecondaryCount} secondary directory entries follow");
            directory.Data[set.Index * ExFatDirectoryEntries.EntrySize + 1] = (byte)set.SecondaryCount;
            setChanged = true;
        }
        else if (!set.IsChecksumValid)
        {
            AddIssue("SetChecksum", directory.FirstCluster, path,
                $"Directory entry set has checksum 0x{set.StoredChecksum:x4}, expected 0x{set.CalculatedChecksum:x4}");
            setChanged = true;
        }

        var nameHash = ExFatDirectoryEntries.CalculateNameHash(set.Name, _upCase);
        if (nameHash != set.NameHash)
        {
            AddIssue("NameHash", directory.FirstCluster, path,
                $"Directory entry set has name hash 0x{set.NameHash:x4}, expected 0x{nameHash:x4}");
            ExFatDirectoryEntries.WriteNameHash(directory.GetEntry(set.StreamIndex), nameHash);
            setChanged = true;
        }

        var upperName = new string(set.Name.Select(x => (char)_upCase[x]).ToArray());
        if (!names.Add(upperName))
        {
            AddIssue("DuplicateName", directory.FirstCluster, path,
                $"Directory contains more than one entry with name '{set.Name}'", true, false);
        }

        var (clusters, delete, allocationChanged) = ResolveEntryAllocation(directory, set.StreamIndex, 1, true,
            set.IsDirectory, path);
        if (delete)
        {
            ExFatDirectoryEntries.Delete(directory.Data, set.Index, set.Entries);
            directory.Changed = true;
            return;
        }

        if (setChanged || allocationChanged)
        {
            ExFatDirectoryEntries.UpdateSetChecksum(directory.Data, set.Index);
            directory.Changed = true;
        }

        if (!set.IsDirectory)
        {
            _result.Stats.Files++;
            return;
        }

        if (clusters.Count == 0)
        {
            _result.Stats.Directories++;
            return;
        }

        var subdirectory = new DirectoryState(clusters, path, await ReadClusters(clusters, token));
        _directories.Add(subdirectory);
        queue.Enqueue(subdirectory);
    }

    /// <summary>
    /// Check allocation of benign primary entry or vendor allocation secondary entry. Allocation is cleared, if it
    /// uses invalid clusters.
    /// </summary>
    private void CheckOtherAllocation(DirectoryState directory, ExFatAllocationEntry allocation)
    {
        var (_, _, changed) = ResolveEntryAllocation(directory, allocation.Index, allocation.FlagsOffset, false,
            false, directory.Path);
        if (!changed)
        {
            return;
        }

        if (allocation.SetIndex >= 0)
        {
            ExFatDirectoryEntries.UpdateSetChecksum(directory.Data, allocation.SetIndex);
        }

        directory.Changed = true;
    }

    /// <summary>
    /// Resolve and claim clusters of allocation in directory entry at index. Entry is updated, if data length is
    /// invalid or clusters can't be used. Returns clusters, if directory entry set must be deleted and if entry was
    /// changed.
    /// </summary>
    private (List<uint> Clusters, bool Delete, bool Changed) ResolveEntryAllocation(DirectoryState directory,
        int index, int flagsOffset, bool isStream, bool isDirectory, string path)
    {
        var entry = directory.GetEntry(index);
        var flags = entry[flagsOffset];
        if ((flags & ExFatDirectoryEntries.FlagAllocationPossible) == 0)
        {
            return ([], false, false);
        }

        var name = isDirectory ? "Directory" : isStream ? "File" : "Allocation";
        var noFatChain = (flags & ExFatDirectoryEntries.FlagNoFatChain) != 0;
        var firstCluster = ExFatDirectoryEntries.ReadFirstCluster(entry);
        var dataLength = ExFatDirectoryEntries.ReadDataLength(entry);
        var validDataLength = isStream ? BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]) : dataLength;
        var changed = false;

        if (validDataLength > dataLength)
        {
            AddIssue("ValidDataLength", firstCluster, path,
                $"{name} has valid data length {validDataLength} larger than data length {dataLength}");
            validDataLength = dataLength;
            ExFatDirectoryEntries.WriteValidDataLength(entry, validDataLength);
            changed = true;
        }

        if (dataLength == 0)
        {
            if (firstCluster != 0)
            {
                AddIssue("EmptyFileCluster", firstCluster, path,
                    $"{name} has data length 0, but uses cluster {firstCluster}. First cluster is set to 0", true);
                ExFatDirectoryEntries.WriteFirstCluster(entry, 0);
                entry[flagsOffset] = (byte)(flags & ~ExFatDirectoryEntries.FlagNoFatChain);
                changed = true;
            }

            return ([], false, changed);
        }

        if (!IsUsable(firstCluster, noFatChain))
        {
            var invalid = DescribeInvalidCluster(firstCluster, noFatChain);
            if (isDirectory)
            {
                AddIssue("InvalidDirectoryCluster", firstCluster, path,
                    $"Directory uses {invalid}, directory entry is removed");
                return ([], true, changed);
            }

            AddIssue(isStream ? "InvalidFileCluster" : "InvalidAllocationCluster", firstCluster, path,
                $"{name} uses {invalid}, {(isStream ? "file is truncated to 0 bytes" : "allocation is removed")}");
            ExFatDirectoryEntries.WriteFirstCluster(entry, 0);
            ExFatDirectoryEntries.WriteDataLength(entry, 0);
            if (isStream)
            {
                ExFatDirectoryEntries.WriteValidDataLength(entry, 0);
            }

            entry[flagsOffset] = (byte)(flags & ~ExFatDirectoryEntries.FlagNoFatChain);
            return ([], false, true);
        }

        var count = (long)Math.Min((dataLength + (ulong)ClusterSize - 1) / (ulong)ClusterSize, Layout.ClusterCount);
        var clusters = noFatChain
            ? ClaimContiguous(firstCluster, count, path)
            : FollowChain(firstCluster, count, path);

        if (!noFatChain && clusters.Count == count && _fat[clusters[^1]] != ExFatDoctorVolume.EndOfChain)
        {
            AddIssue("ChainTooLong", clusters[^1], path,
                $"{name} has data length {dataLength} using {count} clusters, but its cluster chain continues after cluster {clusters[^1]}. Chain is truncated");
            SetEntry(clusters[^1], ExFatDoctorVolume.EndOfChain);
        }

        var usableLength = (ulong)clusters.Count * (ulong)ClusterSize;
        if (usableLength < dataLength)
        {
            AddIssue(isDirectory ? "DirectorySize" : "DataLength", firstCluster, path,
                $"{name} has data length {dataLength}, but only {clusters.Count} clusters can be used. Data length is set to {usableLength}");
            ExFatDirectoryEntries.WriteDataLength(entry, usableLength);
            if (isStream && validDataLength > usableLength)
            {
                ExFatDirectoryEntries.WriteValidDataLength(entry, usableLength);
            }

            changed = true;
        }

        CheckAllocated(clusters, path, name);
        return (clusters, false, changed);
    }
}

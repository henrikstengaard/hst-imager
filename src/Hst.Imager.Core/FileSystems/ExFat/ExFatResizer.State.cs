using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.ExFat;

/// <summary>
/// Reading file system state: file allocation table, allocation bitmap, directories and allocations.
/// </summary>
public static partial class ExFatResizer
{
    private static async Task<Result<FileSystemState>> ReadState(Stream stream, long offset,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        var bootSectorResult = await ExFatBootSector.Read(stream, offset, token);
        if (bootSectorResult.IsFaulted)
        {
            return new Result<FileSystemState>(bootSectorResult.Error);
        }

        var bootSector = bootSectorResult.Value;
        var layout = bootSector.Layout;
        if ((bootSector.VolumeFlags & ExFatBootSector.VolumeFlagVolumeDirty) != 0)
        {
            return new Result<FileSystemState>(new Error(
                "exFAT file system is marked dirty, as it wasn't cleanly unmounted. Check and repair file system with chkdsk or fsck.exfat"));
        }

        if (bootSector.NumberOfFats != 1 || (bootSector.VolumeFlags & ExFatBootSector.VolumeFlagActiveFat) != 0)
        {
            return new Result<FileSystemState>(new Error(
                "exFAT file system with two file allocation tables (TexFAT) isn't supported"));
        }

        if ((long)layout.ClusterCount + 2 > Array.MaxLength)
        {
            return new Result<FileSystemState>(new Error(
                $"exFAT file system with {layout.ClusterCount} clusters has too many clusters to be resized"));
        }

        progress?.Report(new FileSystemResizeProgress("Checking file system", 0, 0));

        var fat = await ReadFat(stream, offset, layout, token);
        var used = new BitArray((int)(layout.ClusterCount + 2));
        var allocations = new List<Allocation>();
        var directories = new List<Directory>();

        var root = new Allocation { Kind = AllocationKind.RootDirectory, IsDirectory = true };
        var rootError = ResolveRootDirectory(layout, fat, used, root, bootSector.RootCluster);
        if (rootError != null)
        {
            return new Result<FileSystemState>(rootError);
        }

        allocations.Add(root);

        var queue = new Queue<Allocation>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();

            var directoryAllocation = queue.Dequeue();
            var data = await ReadClusters(stream, offset, layout, directoryAllocation.Clusters, token);
            var directory = new Directory(directoryAllocation, data);
            directories.Add(directory);

            var entriesResult = ReadEntries(directory, directoryAllocation == root);
            if (entriesResult.IsFaulted)
            {
                return new Result<FileSystemState>(entriesResult.Error);
            }

            foreach (var (allocation, firstCluster, dataLength) in entriesResult.Value)
            {
                var error = ResolveAllocation(layout, fat, used, allocation, firstCluster, dataLength);
                if (error != null)
                {
                    return new Result<FileSystemState>(error);
                }

                allocations.Add(allocation);
                if (allocation.IsDirectory && allocation.Clusters.Length > 0)
                {
                    queue.Enqueue(allocation);
                }
            }

            if (directoryAllocation == root)
            {
                var bitmapCount = entriesResult.Value.Count(x => x.Allocation.Kind == AllocationKind.AllocationBitmap);
                var upCaseCount = entriesResult.Value.Count(x => x.Allocation.Kind == AllocationKind.UpCaseTable);
                if (bitmapCount != 1 || upCaseCount != 1)
                {
                    return new Result<FileSystemState>(CreateFileSystemError(
                        $"Root directory has {bitmapCount} allocation bitmaps and {upCaseCount} up-case tables"));
                }
            }
        }

        var bitmapAllocation = allocations.First(x => x.Kind == AllocationKind.AllocationBitmap);
        var bitmapLength = (int)((layout.ClusterCount + 7) / 8);
        if ((long)bitmapAllocation.Clusters.Length * layout.BytesPerCluster < bitmapLength)
        {
            return new Result<FileSystemState>(CreateFileSystemError("Allocation bitmap is too small"));
        }

        var bitmap = (await ReadClusters(stream, offset, layout, bitmapAllocation.Clusters, token))
            .AsSpan(0, bitmapLength).ToArray();

        // clusters used must be allocated in allocation bitmap. clusters allocated, which aren't used and aren't bad,
        // are lost clusters, which are freed like chkdsk does, as they aren't used by any file or directory
        var bad = new BitArray(used.Length);
        long usedClusters = 0;
        long lostClusters = 0;
        for (var cluster = 2U; cluster <= MaxCluster(layout); cluster++)
        {
            var isAllocated = IsAllocated(bitmap, cluster);
            if (used[(int)cluster])
            {
                usedClusters++;
                if (!isAllocated)
                {
                    return new Result<FileSystemState>(CreateFileSystemError(
                        $"Cluster {cluster} is used, but not allocated in allocation bitmap"));
                }

                continue;
            }

            if (fat[cluster] == BadCluster)
            {
                bad[(int)cluster] = true;
                continue;
            }

            if (isAllocated)
            {
                lostClusters++;
            }
        }

        return new Result<FileSystemState>(new FileSystemState(bootSector, fat, used, bad, bitmap, usedClusters,
            lostClusters, allocations, directories));
    }

    private static bool IsAllocated(byte[] bitmap, uint cluster)
    {
        var index = cluster - 2;
        return (bitmap[index / 8] & (1 << (int)(index % 8))) != 0;
    }

    private static async Task<uint[]> ReadFat(Stream stream, long offset, ExFatLayout layout,
        CancellationToken token)
    {
        var entries = new uint[layout.ClusterCount + 2];
        var buffer = new byte[ChunkSize];

        // read whole sectors, as physical drives only support reading sectors
        var size = ((long)entries.Length * 4 + layout.BytesPerSector - 1) / layout.BytesPerSector *
                   layout.BytesPerSector;

        stream.Seek(offset + (long)layout.FatOffset * layout.BytesPerSector, SeekOrigin.Begin);
        for (long position = 0; position < size; position += buffer.Length)
        {
            var length = (int)Math.Min(buffer.Length, size - position);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), token);
            var first = position / 4;
            var count = (int)Math.Min(length / 4, entries.Length - first);
            for (var i = 0; i < count; i++)
            {
                entries[first + i] = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(i * 4));
            }
        }

        return entries;
    }

    private static async Task<byte[]> ReadClusters(Stream stream, long offset, ExFatLayout layout,
        uint[] clusters, CancellationToken token)
    {
        var clusterSize = layout.BytesPerCluster;
        var data = new byte[(long)clusters.Length * clusterSize];
        for (var i = 0; i < clusters.Length;)
        {
            // read runs of consecutive clusters
            var run = 1;
            while (i + run < clusters.Length && clusters[i + run] == clusters[i] + run &&
                   (long)(run + 1) * clusterSize <= ChunkSize * 16)
            {
                run++;
            }

            stream.Seek(offset + GetClusterOffset(layout, clusters[i]), SeekOrigin.Begin);
            await stream.ReadExactlyAsync(data.AsMemory((int)((long)i * clusterSize), run * clusterSize), token);
            i += run;
        }

        return data;
    }

    private static Error ResolveRootDirectory(ExFatLayout layout, uint[] fat, BitArray used, Allocation root,
        uint firstCluster)
    {
        var clusters = new List<uint>();
        var cluster = firstCluster;
        while (true)
        {
            if (!IsPointer(layout, cluster))
            {
                return CreateFileSystemError($"Root directory uses invalid cluster {cluster}");
            }

            if (used[(int)cluster])
            {
                return CreateFileSystemError($"Root directory cluster {cluster} is used more than once");
            }

            used[(int)cluster] = true;
            clusters.Add(cluster);

            var next = fat[cluster];
            if (next == EndOfChain)
            {
                break;
            }

            cluster = next;
        }

        root.Clusters = clusters.ToArray();
        return null;
    }

    /// <summary>
    /// Resolve clusters of allocation from first cluster and data length. Clusters are contiguous for allocations
    /// without fat chain and otherwise follow fat chain.
    /// </summary>
    private static Error ResolveAllocation(ExFatLayout layout, uint[] fat, BitArray used, Allocation allocation,
        uint firstCluster, ulong dataLength)
    {
        var name = allocation.Kind switch
        {
            AllocationKind.AllocationBitmap => "Allocation bitmap",
            AllocationKind.UpCaseTable => "Up-case table",
            _ => allocation.IsDirectory ? "Directory" : "File"
        };

        var count = (dataLength + (ulong)layout.BytesPerCluster - 1) / (ulong)layout.BytesPerCluster;
        if (count == 0)
        {
            return null;
        }

        if (count > layout.ClusterCount)
        {
            return CreateFileSystemError($"{name} has data length {dataLength} larger than file system");
        }

        if (!IsPointer(layout, firstCluster))
        {
            return CreateFileSystemError($"{name} uses invalid cluster {firstCluster}");
        }

        // allocation bitmap and up-case table without fat entry for first cluster are contiguous
        var isContiguous = allocation.NoFatChain ||
                           (allocation.Kind != AllocationKind.Entry && fat[firstCluster] == 0);

        var clusters = new uint[count];
        var cluster = firstCluster;
        for (var i = 0UL; i < count; i++)
        {
            if (i > 0)
            {
                cluster = isContiguous ? cluster + 1 : fat[cluster];
            }

            if (!IsPointer(layout, cluster))
            {
                return CreateFileSystemError($"{name} uses invalid cluster {cluster}");
            }

            if (used[(int)cluster])
            {
                return CreateFileSystemError($"{name} cluster {cluster} is used more than once");
            }

            used[(int)cluster] = true;
            clusters[i] = cluster;
        }

        if (!isContiguous && fat[cluster] != EndOfChain)
        {
            return CreateFileSystemError($"{name} cluster chain doesn't end after {count} clusters");
        }

        allocation.Clusters = clusters;
        return null;
    }

    /// <summary>
    /// Read directory entries with allocations. Entry sets are checked with their set checksum.
    /// </summary>
    private static Result<List<(Allocation Allocation, uint FirstCluster, ulong DataLength)>> ReadEntries(
        Directory directory, bool isRoot)
    {
        var data = directory.Data;
        var allocations = new List<(Allocation, uint, ulong)>();

        for (var offset = 0; offset < data.Length; offset += DirectoryEntrySize)
        {
            var entryType = data[offset];
            if (entryType == 0)
            {
                break;
            }

            // entries not in use
            if ((entryType & 0x80) == 0)
            {
                continue;
            }

            switch (entryType)
            {
                case AllocationBitmapEntryType or UpCaseTableEntryType:
                    if (!isRoot)
                    {
                        return CreateEntriesError($"Directory entry type {entryType:x2} outside root directory");
                    }

                    if (entryType == AllocationBitmapEntryType && (data[offset + 1] & 1) != 0)
                    {
                        return new Result<List<(Allocation, uint, ulong)>>(new Error(
                            "exFAT file system with two allocation bitmaps (TexFAT) isn't supported"));
                    }

                    allocations.Add((new Allocation
                    {
                        Kind = entryType == AllocationBitmapEntryType
                            ? AllocationKind.AllocationBitmap
                            : AllocationKind.UpCaseTable,
                        Owner = directory,
                        EntryOffset = offset
                    }, ReadFirstCluster(data, offset), ReadDataLength(data, offset)));
                    continue;
                case VolumeLabelEntryType:
                    continue;
            }

            var isFile = entryType == FileEntryType;
            var isBenignPrimary = entryType is >= 0xA0 and <= 0xBF;
            if (!isFile && !isBenignPrimary)
            {
                return CreateEntriesError(entryType >= 0xC0
                    ? $"Secondary directory entry type {entryType:x2} without primary directory entry"
                    : $"Unknown critical directory entry type {entryType:x2}");
            }

            var secondaryCount = data[offset + 1];
            var setEntries = secondaryCount + 1;
            if (offset + setEntries * DirectoryEntrySize > data.Length)
            {
                return CreateEntriesError($"Directory entry set at offset {offset} exceeds directory");
            }

            var setChecksum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 2));
            if (CalculateSetChecksum(data.AsSpan(offset, setEntries * DirectoryEntrySize)) != setChecksum)
            {
                return CreateEntriesError($"Directory entry set at offset {offset} has invalid checksum");
            }

            if (isFile && (secondaryCount < 2 || data[offset + DirectoryEntrySize] != StreamExtensionEntryType))
            {
                return CreateEntriesError($"File directory entry at offset {offset} has no stream extension");
            }

            var isDirectory = isFile &&
                              (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 4)) &
                               DirectoryAttribute) != 0;

            // benign primary entries use generic primary entry template with flags at offset 4
            if (isBenignPrimary)
            {
                AddGenericAllocation(allocations, directory, offset, offset, setEntries, offset + 4, false);
            }

            for (var i = 1; i < setEntries; i++)
            {
                var secondaryOffset = offset + i * DirectoryEntrySize;
                var secondaryType = data[secondaryOffset];
                if (secondaryType < 0xC0)
                {
                    return CreateEntriesError(
                        $"Directory entry set at offset {offset} has invalid secondary entry type {secondaryType:x2}");
                }

                // secondary entries use generic secondary entry template with flags at offset 1
                AddGenericAllocation(allocations, directory, secondaryOffset, offset, setEntries,
                    secondaryOffset + 1, isDirectory && secondaryType == StreamExtensionEntryType);
            }

            offset += secondaryCount * DirectoryEntrySize;
        }

        return new Result<List<(Allocation, uint, ulong)>>(allocations);
    }

    private static void AddGenericAllocation(List<(Allocation, uint, ulong)> allocations, Directory directory,
        int entryOffset, int setOffset, int setEntries, int flagsOffset, bool isDirectory)
    {
        var flags = directory.Data[flagsOffset];
        if ((flags & FlagAllocationPossible) == 0)
        {
            return;
        }

        allocations.Add((new Allocation
        {
            Kind = AllocationKind.Entry,
            Owner = directory,
            EntryOffset = entryOffset,
            SetOffset = setOffset,
            SetEntries = setEntries,
            FlagsOffset = flagsOffset,
            NoFatChain = (flags & FlagNoFatChain) != 0,
            IsDirectory = isDirectory
        }, ReadFirstCluster(directory.Data, entryOffset), ReadDataLength(directory.Data, entryOffset)));
    }

    private static uint ReadFirstCluster(byte[] data, int entryOffset) =>
        ExFatDirectoryEntries.ReadFirstCluster(data.AsSpan(entryOffset));

    private static ulong ReadDataLength(byte[] data, int entryOffset) =>
        ExFatDirectoryEntries.ReadDataLength(data.AsSpan(entryOffset));

    private static ushort CalculateSetChecksum(ReadOnlySpan<byte> entries) =>
        ExFatDirectoryEntries.CalculateSetChecksum(entries);

    private static Result<List<(Allocation, uint, ulong)>> CreateEntriesError(string message) =>
        new(CreateFileSystemError(message));
}

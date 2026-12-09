using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;

namespace Hst.Imager.Core.FileSystems.ExFat;

/// <summary>
/// Resizes exFAT file systems in place. Shrinking relocates clusters at end of file system to free clusters before new
/// end. Expanding a file system, which requires a larger file allocation table, renumbers all clusters to keep data at
/// its position and only relocates clusters used by the larger file allocation table. Allocation bitmap is resized and
/// rebuilt for new number of clusters, which frees lost clusters allocated, but not used by any file or directory.
/// Allocation bitmap keeps its first cluster and up-case table is kept contiguous. Contiguous files and directories
/// without fat chain, which have clusters relocated, get a fat chain.
/// </summary>
public static class ExFatResizer
{
    private const uint EndOfChain = 0xFFFFFFFF;
    private const uint BadCluster = 0xFFFFFFF7;
    private const int ChunkSize = 1024 * 1024;
    private const int DirectoryEntrySize = ExFatDirectoryEntries.EntrySize;
    private const byte AllocationBitmapEntryType = ExFatDirectoryEntries.AllocationBitmapEntryType;
    private const byte UpCaseTableEntryType = ExFatDirectoryEntries.UpCaseTableEntryType;
    private const byte VolumeLabelEntryType = ExFatDirectoryEntries.VolumeLabelEntryType;
    private const byte FileEntryType = ExFatDirectoryEntries.FileEntryType;
    private const byte StreamExtensionEntryType = ExFatDirectoryEntries.StreamExtensionEntryType;
    private const byte FlagAllocationPossible = ExFatDirectoryEntries.FlagAllocationPossible;
    private const byte FlagNoFatChain = ExFatDirectoryEntries.FlagNoFatChain;
    private const ushort DirectoryAttribute = ExFatDirectoryEntries.AttributeDirectory;

    private enum AllocationKind
    {
        RootDirectory,
        AllocationBitmap,
        UpCaseTable,
        Entry
    }

    /// <summary>
    /// Directory with its data read into memory, so directory entry sets spanning clusters can be updated.
    /// </summary>
    private class Directory(Allocation allocation, byte[] data)
    {
        public Allocation Allocation { get; } = allocation;
        public byte[] Data { get; } = data;
        public bool IsChanged { get; set; }
    }

    /// <summary>
    /// Clusters allocated by root directory, allocation bitmap, up-case table or a directory entry. Directory entry
    /// with first cluster, data length and flags is at entry offset in owner directory. Set offset is offset of
    /// primary directory entry of entry set with set checksum, -1 if entry isn't part of an entry set.
    /// </summary>
    private class Allocation
    {
        public AllocationKind Kind { get; init; }
        public Directory Owner { get; init; }
        public int EntryOffset { get; init; }
        public int SetOffset { get; init; } = -1;
        public int SetEntries { get; init; }
        public int FlagsOffset { get; init; } = -1;
        public bool NoFatChain { get; init; }
        public bool IsDirectory { get; init; }
        public uint[] Clusters { get; set; } = [];
    }

    private record FileSystemState(ExFatBootSector BootSector, uint[] Fat, BitArray Used, BitArray Bad,
        byte[] Bitmap, long UsedClusters, long LostClusters, List<Allocation> Allocations,
        List<Directory> Directories)
    {
        public ExFatLayout Layout => BootSector.Layout;
        public Allocation AllocationBitmap => Allocations.First(x => x.Kind == AllocationKind.AllocationBitmap);
    }

    /// <summary>
    /// Plan for resizing file system. Clusters keeping their position get new cluster number cluster - shift.
    /// Bitmap clusters are clusters of resized allocation bitmap in resized file system.
    /// </summary>
    private record ResizePlan(ExFatLayout Old, ExFatLayout New, uint Shift, Dictionary<uint, uint> Relocations,
        uint[] BitmapClusters)
    {
        public uint Map(uint cluster) =>
            Relocations.TryGetValue(cluster, out var newCluster) ? newCluster : cluster - Shift;

        /// <summary>
        /// Cluster keeps its position in resized file system.
        /// </summary>
        public bool IsKept(uint cluster) => cluster >= Shift + 2 && cluster - Shift <= MaxCluster(New);
    }

    /// <summary>
    /// Allocation with clusters and flags in resized file system.
    /// </summary>
    private record AllocationUpdate(Allocation Allocation, uint[] Clusters, bool NoFatChain);

    /// <summary>
    /// Stream at offset starts with an exFAT file system.
    /// </summary>
    public static async Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token = default) =>
        (await ExFatBootSector.Read(stream, offset, token)).IsSuccess;

    /// <summary>
    /// Get min size file system can be shrunk to. File system is checked, which can take a while for large file
    /// systems.
    /// </summary>
    public static async Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, null, token);
        return stateResult.IsFaulted
            ? new Result<long>(stateResult.Error)
            : new Result<long>(GetMinSize(stateResult.Value));
    }

    /// <summary>
    /// Get max size exFAT file system at offset in stream can be expanded to, which is limited by max number of
    /// clusters.
    /// </summary>
    public static async Task<Result<long>> GetMaxSize(Stream stream, long offset, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, null, token);
        if (stateResult.IsFaulted)
        {
            return new Result<long>(stateResult.Error);
        }

        var state = stateResult.Value;
        var layout = state.Layout;

        // current size is valid and sizes larger than max size are not, so max size is found with binary search
        var low = (long)layout.VolumeLength;
        var high = long.MaxValue / layout.BytesPerSector;
        while (high - low > 1)
        {
            token.ThrowIfCancellationRequested();
            var middle = low + (high - low) / 2;
            if (CreatePlan(state, middle).IsSuccess)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return new Result<long>(low * layout.BytesPerSector);
    }

    /// <summary>
    /// Resize exFAT file system at offset in stream to new size. Dry run checks file system and plans resize without
    /// writing anything. Cancelling a resize, which isn't a dry run, damages file system.
    /// </summary>
    /// <param name="stream">Stream with file system.</param>
    /// <param name="offset">Offset of file system in stream.</param>
    /// <param name="newSize">New size of file system in bytes.</param>
    /// <param name="dryRun">Check file system and plan resize without writing anything.</param>
    /// <param name="progress">Progress.</param>
    /// <param name="token">Cancellation token.</param>
    public static async Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize,
        bool dryRun, IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, progress, token);
        if (stateResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(stateResult.Error);
        }

        var state = stateResult.Value;
        var old = state.Layout;
        var newVolumeLength = newSize / old.BytesPerSector;

        var planResult = CreatePlan(state, newVolumeLength);
        if (planResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(planResult.Error);
        }

        var plan = planResult.Value;
        var updates = CreateAllocationUpdates(state, plan);

        var messages = new List<string>();
        if (plan.Shift > 0)
        {
            messages.Add(
                $"File allocation table size is changed from {old.FatLength} to {plan.New.FatLength} sectors, which renumbers all clusters");
        }

        if (plan.Relocations.Count > 0)
        {
            var relocatedSize = (long)plan.Relocations.Count * old.BytesPerCluster;
            messages.Add($"Relocating {plan.Relocations.Count} clusters ({relocatedSize.FormatBytes()})");
        }

        if (state.LostClusters > 0)
        {
            messages.Add(
                $"Freeing {state.LostClusters} lost clusters, which are allocated but not used by any file or directory");
        }

        var converted = updates.Count(x => x.Allocation.NoFatChain && !x.NoFatChain);
        if (converted > 0)
        {
            messages.Add($"{converted} contiguous files or directories with relocated clusters get a fat chain");
        }

        var result = new FileSystemResizeResult
        {
            OldSize = (long)old.VolumeLength * old.BytesPerSector,
            NewSize = (long)plan.New.VolumeLength * old.BytesPerSector,
            ClustersRelocated = plan.Relocations.Count,
            Messages = messages
        };

        if (dryRun || plan.New.VolumeLength == old.VolumeLength)
        {
            return new Result<FileSystemResizeResult>(result);
        }

        token.ThrowIfCancellationRequested();

        await RelocateClusters(stream, offset, plan, progress);
        var rootCluster = UpdateDirectoryEntries(state, plan, updates);
        await WriteDirectories(stream, offset, plan, state.Directories, updates, progress);
        await WriteFat(stream, offset, plan, state, updates, progress);
        var usedClusters = await WriteBitmap(stream, offset, plan, state, updates);
        await UpdateBootRegions(stream, offset, plan.New, rootCluster, usedClusters, state.BootSector.PercentInUse);
        await stream.FlushAsync(CancellationToken.None);

        return new Result<FileSystemResizeResult>(result);
    }

    /// <summary>
    /// Update partition offset, which is the start sector of partition, in main and backup boot regions.
    /// </summary>
    public static async Task<Result> UpdatePartitionOffset(Stream stream, long offset, long startSector,
        CancellationToken token)
    {
        var bootSectorResult = await ExFatBootSector.Read(stream, offset, token);
        if (bootSectorResult.IsFaulted)
        {
            return new Result(bootSectorResult.Error);
        }

        await ExFatBootSector.UpdateBootRegions(stream, offset, bootSectorResult.Value.Layout.BytesPerSector,
            bytes => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(64), (ulong)startSector));
        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }

    private static uint MaxCluster(ExFatLayout layout) => layout.ClusterCount + 1;

    private static long GetClusterOffset(ExFatLayout layout, uint cluster) => layout.GetClusterOffset(0, cluster);

    private static uint GetBitmapClusters(ExFatLayout layout, ulong clusterCount) =>
        (uint)(((clusterCount + 7) / 8 + (ulong)layout.BytesPerCluster - 1) / (ulong)layout.BytesPerCluster);

    /// <summary>
    /// Get min size, which is the smallest number of clusters with room for all used clusters and an allocation
    /// bitmap for the number of clusters. Bad clusters in kept clusters can't be used for relocated clusters. Size
    /// is increased, if free clusters are too fragmented for allocation bitmap or up-case table, which must be
    /// contiguous.
    /// </summary>
    private static long GetMinSize(FileSystemState state)
    {
        var layout = state.Layout;
        var low = GetMinVolumeLength(state);
        var high = (long)layout.VolumeLength;
        if (CreatePlan(state, low).IsSuccess)
        {
            return low * layout.BytesPerSector;
        }

        // smallest volume length with a plan is found with binary search, as current volume length has a plan
        while (high - low > 1)
        {
            var middle = low + (high - low) / 2;
            if (CreatePlan(state, middle).IsSuccess)
            {
                high = middle;
            }
            else
            {
                low = middle;
            }
        }

        return high * layout.BytesPerSector;
    }

    private static long GetMinVolumeLength(FileSystemState state)
    {
        var layout = state.Layout;
        var usedClusters = state.UsedClusters - state.AllocationBitmap.Clusters.Length;
        var minClusters = (ulong)layout.ClusterCount;
        long goodClusters = 0;
        for (var cluster = 2U; cluster <= MaxCluster(layout); cluster++)
        {
            if (!state.Bad[(int)cluster])
            {
                goodClusters++;
            }

            var clusterCount = (ulong)cluster - 1;
            if (goodClusters >= usedClusters + GetBitmapClusters(layout, clusterCount))
            {
                minClusters = clusterCount;
                break;
            }
        }

        var minVolumeLength = Math.Max(layout.ClusterHeapOffset + minClusters * (ulong)layout.SectorsPerCluster,
            (ulong)(ExFatFormatter.MinVolumeSize / layout.BytesPerSector));
        return (long)Math.Min(minVolumeLength, layout.VolumeLength);
    }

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

    private static Result<ResizePlan> CreatePlan(FileSystemState state, long newVolumeLength)
    {
        var old = state.Layout;
        var spc = (long)old.SectorsPerCluster;

        var minVolumeLength = ExFatFormatter.MinVolumeSize / old.BytesPerSector;
        if (newVolumeLength < minVolumeLength || newVolumeLength <= old.ClusterHeapOffset + spc)
        {
            var minSize = Math.Max(minVolumeLength, old.ClusterHeapOffset + spc + 1) * old.BytesPerSector;
            return new Result<ResizePlan>(new Error(
                $"exFAT file system requires a min size of '{minSize.FormatBytes()}' ({minSize} bytes)"));
        }

        // file allocation table is kept, if it has room for clusters or can be expanded up to cluster heap.
        // otherwise it's expanded by a whole number of clusters, which moves start of cluster heap
        long shift = 0;
        long clusterHeapOffset = old.ClusterHeapOffset;
        var clusterCount = (newVolumeLength - clusterHeapOffset) / spc;
        long fatLength = Math.Max(old.FatLength, GetFatSectors(old, clusterCount));
        var maxClusterCount = Math.Min(ExFatFormatter.MaxClusterCount, Array.MaxLength - 2L);
        if (fatLength > old.ClusterHeapOffset - old.FatOffset)
        {
            // too many clusters for any larger file allocation table
            if (clusterCount > maxClusterCount + GetFatSectors(old, maxClusterCount) / spc + 2)
            {
                return new Result<ResizePlan>(CreateMaxClustersError(old, maxClusterCount));
            }

            // expanding file allocation table by one cluster adds sectors per cluster and reduces sectors needed by
            // at most one sector, so shift is at least shortage of sectors divided by sectors per cluster + 1
            var shortage = fatLength - (old.ClusterHeapOffset - old.FatOffset);
            shift = Math.Max(0, shortage / (spc + 1) - 1);
            while (true)
            {
                shift++;
                clusterHeapOffset = old.ClusterHeapOffset + shift * spc;
                if (clusterHeapOffset + spc > newVolumeLength || clusterHeapOffset > uint.MaxValue)
                {
                    return new Result<ResizePlan>(new Error(
                        "exFAT file system doesn't have room for a larger file allocation table"));
                }

                clusterCount = (newVolumeLength - clusterHeapOffset) / spc;
                fatLength = clusterHeapOffset - old.FatOffset;
                if (GetFatSectors(old, clusterCount) <= fatLength)
                {
                    break;
                }
            }
        }

        if (clusterCount > maxClusterCount || fatLength > uint.MaxValue)
        {
            return new Result<ResizePlan>(CreateMaxClustersError(old, maxClusterCount));
        }

        var layout = old with
        {
            VolumeLength = (ulong)newVolumeLength,
            FatLength = (uint)fatLength,
            ClusterHeapOffset = (uint)clusterHeapOffset,
            ClusterCount = (uint)clusterCount
        };

        var plan = new ResizePlan(old, layout, (uint)shift, new Dictionary<uint, uint>(), []);
        var context = new PlanContext(state, plan);

        // allocation bitmap and up-case table must be contiguous, as some implementations read them without using
        // file allocation table. allocation bitmap keeps its first cluster number, usually cluster 2 at start of
        // cluster heap, as some implementations expect it to be there. clusters used in its place are relocated.
        // allocation bitmap is rebuilt, so its old clusters aren't copied and are free
        var oldBitmapClusters = state.AllocationBitmap.Clusters;
        var oldBitmap = new HashSet<uint>(oldBitmapClusters);
        context.Freed.UnionWith(oldBitmap);
        var newBitmapCount = GetBitmapClusters(layout, layout.ClusterCount);
        var bitmapStart = oldBitmapClusters[0];
        var evicted = new HashSet<uint>();
        if (CanPlaceBitmap(state, plan, bitmapStart, newBitmapCount))
        {
            for (var cluster = bitmapStart; cluster < bitmapStart + newBitmapCount; cluster++)
            {
                var oldCluster = (long)cluster + plan.Shift;
                if (oldCluster <= MaxCluster(old) && state.Used[(int)oldCluster] &&
                    !oldBitmap.Contains((uint)oldCluster))
                {
                    evicted.Add((uint)oldCluster);
                }
            }
        }
        else
        {
            // bad clusters prevent allocation bitmap from keeping its first cluster number
            bitmapStart = context.FindFree(newBitmapCount);
            if (bitmapStart == 0)
            {
                return new Result<ResizePlan>(new Error(
                    "exFAT file system doesn't have enough contiguous free space for allocation bitmap"));
            }
        }

        context.Reserve(bitmapStart, newBitmapCount);
        var bitmapClusters = Enumerable.Range(0, (int)newBitmapCount).Select(i => bitmapStart + (uint)i).ToArray();

        // up-case table is moved to contiguous free clusters, if it isn't kept
        var upCaseClusters = state.Allocations.First(x => x.Kind == AllocationKind.UpCaseTable).Clusters;
        var upCase = new HashSet<uint>();
        if (upCaseClusters.Any(x => !plan.IsKept(x) || evicted.Contains(x)))
        {
            var upCaseStart = context.FindFree((uint)upCaseClusters.Length);
            if (upCaseStart == 0)
            {
                return new Result<ResizePlan>(new Error(
                    "exFAT file system doesn't have enough contiguous free space for up-case table"));
            }

            context.Reserve(upCaseStart, (uint)upCaseClusters.Length);
            for (var i = 0; i < upCaseClusters.Length; i++)
            {
                plan.Relocations[upCaseClusters[i]] = upCaseStart + (uint)i;
                upCase.Add(upCaseClusters[i]);
            }
        }

        // other used clusters not kept or in place of allocation bitmap are relocated to clusters, which are free in
        // resized file system
        var relocate = new List<uint>();
        for (var cluster = 2U; cluster <= MaxCluster(old); cluster++)
        {
            if (state.Used[(int)cluster] && !oldBitmap.Contains(cluster) && !upCase.Contains(cluster) &&
                (!plan.IsKept(cluster) || evicted.Contains(cluster)))
            {
                relocate.Add(cluster);
            }
        }

        var target = 2U;
        foreach (var cluster in relocate)
        {
            while (target <= MaxCluster(layout) && context.IsOccupied(target))
            {
                target++;
            }

            if (target > MaxCluster(layout))
            {
                var size = (long)relocate.Count * old.BytesPerCluster;
                return new Result<ResizePlan>(new Error(
                    $"exFAT file system doesn't have enough free space to relocate '{size.FormatBytes()}' ({size} bytes) used at end of it"));
            }

            plan.Relocations[cluster] = target++;
        }

        return new Result<ResizePlan>(plan with { BitmapClusters = bitmapClusters });
    }

    /// <summary>
    /// Allocation bitmap can be placed at start cluster in resized file system, if clusters are within file system
    /// and none of them are bad.
    /// </summary>
    private static bool CanPlaceBitmap(FileSystemState state, ResizePlan plan, uint start, uint count)
    {
        if ((ulong)start + count - 1 > MaxCluster(plan.New))
        {
            return false;
        }

        for (var cluster = start; cluster < start + count; cluster++)
        {
            var oldCluster = (long)cluster + plan.Shift;
            if (oldCluster <= MaxCluster(plan.Old) && state.Bad[(int)oldCluster])
            {
                return false;
            }
        }

        return true;
    }

    private static Error CreateMaxClustersError(ExFatLayout layout, long maxClusterCount) =>
        new($"exFAT file system with cluster size {layout.BytesPerCluster} bytes can't have more than {maxClusterCount} clusters. Use a smaller size");

    private static long GetFatSectors(ExFatLayout layout, long clusterCount) =>
        ((clusterCount + 2) * 4 + layout.BytesPerSector - 1) / layout.BytesPerSector;

    /// <summary>
    /// Clusters occupied in resized file system while planning resize. Clusters keeping their position, which are
    /// used or bad, are occupied unless they are freed. Reserved clusters are occupied by allocation bitmap and
    /// moved up-case table.
    /// </summary>
    private class PlanContext(FileSystemState state, ResizePlan plan)
    {
        private readonly List<(uint Start, uint Count)> _reserved = [];

        public HashSet<uint> Freed { get; } = [];

        public bool IsOccupied(uint newCluster)
        {
            foreach (var (start, count) in _reserved)
            {
                if (newCluster >= start && newCluster - start < count)
                {
                    return true;
                }
            }

            var oldCluster = (long)newCluster + plan.Shift;
            if (oldCluster > MaxCluster(plan.Old))
            {
                return false;
            }

            return (state.Used[(int)oldCluster] && !Freed.Contains((uint)oldCluster)) || state.Bad[(int)oldCluster];
        }

        /// <summary>
        /// Find first contiguous free clusters in resized file system. Returns 0, if not found.
        /// </summary>
        public uint FindFree(uint count)
        {
            var run = 0U;
            for (var cluster = 2U; cluster <= MaxCluster(plan.New); cluster++)
            {
                run = IsOccupied(cluster) ? 0 : run + 1;
                if (run == count)
                {
                    return cluster - count + 1;
                }
            }

            return 0;
        }

        public void Reserve(uint start, uint count) => _reserved.Add((start, count));
    }

    /// <summary>
    /// Create allocations with clusters in resized file system. Allocations without fat chain get a fat chain, if
    /// their clusters are no longer contiguous.
    /// </summary>
    private static List<AllocationUpdate> CreateAllocationUpdates(FileSystemState state, ResizePlan plan)
    {
        var updates = new List<AllocationUpdate>(state.Allocations.Count);
        foreach (var allocation in state.Allocations)
        {
            var clusters = allocation.Kind == AllocationKind.AllocationBitmap
                ? plan.BitmapClusters
                : allocation.Clusters.Select(plan.Map).ToArray();
            var noFatChain = allocation.NoFatChain && IsContiguous(clusters);
            updates.Add(new AllocationUpdate(allocation, clusters, noFatChain));
        }

        return updates;
    }

    private static bool IsContiguous(uint[] clusters)
    {
        for (var i = 1; i < clusters.Length; i++)
        {
            if (clusters[i] != clusters[i - 1] + 1)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task RelocateClusters(Stream stream, long offset, ResizePlan plan,
        IProgress<FileSystemResizeProgress> progress)
    {
        if (plan.Relocations.Count == 0)
        {
            return;
        }

        const string stage = "Relocating data";
        var clusterSize = plan.Old.BytesPerCluster;
        var maxRunClusters = Math.Max(1, ChunkSize / clusterSize);
        var buffer = new byte[(long)maxRunClusters * clusterSize];
        var relocations = plan.Relocations.OrderBy(x => x.Key).ToList();
        var bytesTotal = (long)relocations.Count * clusterSize;
        long bytesProcessed = 0;
        progress?.Report(new FileSystemResizeProgress(stage, 0, bytesTotal));

        // clusters are relocated in runs of consecutive clusters relocated to consecutive clusters
        for (var i = 0; i < relocations.Count;)
        {
            var run = 1;
            while (run < maxRunClusters && i + run < relocations.Count &&
                   relocations[i + run].Key == relocations[i].Key + run &&
                   relocations[i + run].Value == relocations[i].Value + run)
            {
                run++;
            }

            var length = run * clusterSize;
            stream.Seek(offset + GetClusterOffset(plan.Old, relocations[i].Key), SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), CancellationToken.None);
            stream.Seek(offset + GetClusterOffset(plan.New, relocations[i].Value), SeekOrigin.Begin);
            await stream.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None);

            i += run;
            bytesProcessed += length;
            progress?.Report(new FileSystemResizeProgress(stage, bytesProcessed, bytesTotal));
        }
    }

    /// <summary>
    /// Update first cluster, flags and data length of directory entries in directories read into memory and update
    /// set checksum of entry sets changed. Returns first cluster of root directory in resized file system.
    /// </summary>
    private static uint UpdateDirectoryEntries(FileSystemState state, ResizePlan plan,
        List<AllocationUpdate> updates)
    {
        uint rootCluster = 0;
        var changedSets = new HashSet<(Directory, int, int)>();
        foreach (var update in updates)
        {
            var allocation = update.Allocation;
            if (allocation.Kind == AllocationKind.RootDirectory)
            {
                rootCluster = update.Clusters[0];
                continue;
            }

            if (update.Clusters.Length == 0)
            {
                continue;
            }

            var data = allocation.Owner.Data;
            var entry = data.AsSpan(allocation.EntryOffset, DirectoryEntrySize);
            var isChanged = false;

            if (BinaryPrimitives.ReadUInt32LittleEndian(entry[20..]) != update.Clusters[0])
            {
                BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], update.Clusters[0]);
                isChanged = true;
            }

            if (allocation.NoFatChain && !update.NoFatChain)
            {
                data[allocation.FlagsOffset] = (byte)(data[allocation.FlagsOffset] & ~FlagNoFatChain);
                isChanged = true;
            }

            if (allocation.Kind == AllocationKind.AllocationBitmap)
            {
                var bitmapLength = (plan.New.ClusterCount + 7UL) / 8;
                if (BinaryPrimitives.ReadUInt64LittleEndian(entry[24..]) != bitmapLength)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(entry[24..], bitmapLength);
                    isChanged = true;
                }
            }

            if (!isChanged)
            {
                continue;
            }

            allocation.Owner.IsChanged = true;
            if (allocation.SetOffset >= 0)
            {
                changedSets.Add((allocation.Owner, allocation.SetOffset, allocation.SetEntries));
            }
        }

        foreach (var (directory, setOffset, setEntries) in changedSets)
        {
            var checksum = CalculateSetChecksum(directory.Data.AsSpan(setOffset, setEntries * DirectoryEntrySize));
            BinaryPrimitives.WriteUInt16LittleEndian(directory.Data.AsSpan(setOffset + 2), checksum);
        }

        return rootCluster;
    }

    /// <summary>
    /// Write directories changed to their clusters in resized file system.
    /// </summary>
    private static async Task WriteDirectories(Stream stream, long offset, ResizePlan plan,
        List<Directory> directories, List<AllocationUpdate> updates, IProgress<FileSystemResizeProgress> progress)
    {
        var changed = directories.Where(x => x.IsChanged).ToList();
        if (changed.Count == 0)
        {
            return;
        }

        progress?.Report(new FileSystemResizeProgress("Updating directories", 0, 0));

        var clustersByAllocation = updates.ToDictionary(x => x.Allocation, x => x.Clusters);
        var clusterSize = plan.New.BytesPerCluster;
        foreach (var directory in changed)
        {
            var clusters = clustersByAllocation[directory.Allocation];
            for (var i = 0; i < clusters.Length; i++)
            {
                stream.Seek(offset + GetClusterOffset(plan.New, clusters[i]), SeekOrigin.Begin);
                await stream.WriteAsync(directory.Data.AsMemory(i * clusterSize, clusterSize),
                    CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Write file allocation table of resized file system with fat chains of allocations and bad clusters kept.
    /// </summary>
    private static async Task WriteFat(Stream stream, long offset, ResizePlan plan, FileSystemState state,
        List<AllocationUpdate> updates, IProgress<FileSystemResizeProgress> progress)
    {
        var layout = plan.New;
        var fat = new uint[layout.ClusterCount + 2];
        fat[0] = state.Fat[0];
        fat[1] = state.Fat[1];

        foreach (var update in updates.Where(x => !x.NoFatChain && x.Clusters.Length > 0))
        {
            for (var i = 0; i < update.Clusters.Length; i++)
            {
                fat[update.Clusters[i]] = i + 1 < update.Clusters.Length ? update.Clusters[i + 1] : EndOfChain;
            }
        }

        for (var cluster = 2U; cluster <= MaxCluster(plan.Old); cluster++)
        {
            if (state.Bad[(int)cluster] && plan.IsKept(cluster))
            {
                fat[cluster - plan.Shift] = BadCluster;
            }
        }

        const string stage = "Writing file allocation table";
        var fatBytes = (long)layout.FatLength * layout.BytesPerSector;
        var buffer = new byte[ChunkSize];
        progress?.Report(new FileSystemResizeProgress(stage, 0, fatBytes));

        stream.Seek(offset + (long)layout.FatOffset * layout.BytesPerSector, SeekOrigin.Begin);
        for (long position = 0; position < fatBytes; position += buffer.Length)
        {
            var length = (int)Math.Min(buffer.Length, fatBytes - position);
            Array.Clear(buffer, 0, length);
            var first = position / 4;
            var count = (int)Math.Max(0, Math.Min(length / 4, fat.Length - first));
            for (var i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(i * 4), fat[first + i]);
            }

            await stream.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None);
            progress?.Report(new FileSystemResizeProgress(stage, position + length, fatBytes));
        }
    }

    /// <summary>
    /// Write allocation bitmap of resized file system with clusters used by allocations and bad clusters kept, which
    /// were allocated. Returns number of clusters allocated.
    /// </summary>
    private static async Task<long> WriteBitmap(Stream stream, long offset, ResizePlan plan, FileSystemState state,
        List<AllocationUpdate> updates)
    {
        var layout = plan.New;
        var clusterSize = layout.BytesPerCluster;
        var bitmap = new byte[(long)plan.BitmapClusters.Length * clusterSize];
        long allocated = 0;

        void Allocate(uint cluster)
        {
            var index = cluster - 2;
            bitmap[index / 8] |= (byte)(1 << (int)(index % 8));
            allocated++;
        }

        foreach (var update in updates)
        {
            foreach (var cluster in update.Clusters)
            {
                Allocate(cluster);
            }
        }

        for (var cluster = 2U; cluster <= MaxCluster(plan.Old); cluster++)
        {
            if (state.Bad[(int)cluster] && plan.IsKept(cluster) && IsAllocated(state.Bitmap, cluster))
            {
                Allocate(cluster - plan.Shift);
            }
        }

        for (var i = 0; i < plan.BitmapClusters.Length; i++)
        {
            stream.Seek(offset + GetClusterOffset(layout, plan.BitmapClusters[i]), SeekOrigin.Begin);
            await stream.WriteAsync(bitmap.AsMemory(i * clusterSize, clusterSize), CancellationToken.None);
        }

        return allocated;
    }

    private static Task UpdateBootRegions(Stream stream, long offset, ExFatLayout layout, uint rootCluster,
        long usedClusters, byte percentInUse)
    {
        var newPercentInUse = percentInUse == 0xff ? (byte)0xff : (byte)(usedClusters * 100 / layout.ClusterCount);
        return ExFatBootSector.UpdateBootRegions(stream, offset, layout.BytesPerSector, bytes =>
        {
            var span = bytes.AsSpan();
            BinaryPrimitives.WriteUInt64LittleEndian(span[72..], layout.VolumeLength);
            BinaryPrimitives.WriteUInt32LittleEndian(span[84..], layout.FatLength);
            BinaryPrimitives.WriteUInt32LittleEndian(span[88..], layout.ClusterHeapOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(span[92..], layout.ClusterCount);
            BinaryPrimitives.WriteUInt32LittleEndian(span[96..], rootCluster);
            span[112] = newPercentInUse;
        });
    }

    private static bool IsPointer(ExFatLayout layout, uint value) => value >= 2 && value <= MaxCluster(layout);

    private static Error CreateFileSystemError(string message) =>
        new($"exFAT file system has errors: {message}. Check and repair file system with chkdsk or fsck.exfat");
}

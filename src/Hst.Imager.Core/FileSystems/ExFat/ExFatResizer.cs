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
public static partial class ExFatResizer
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

    private static bool IsPointer(ExFatLayout layout, uint value) => value >= 2 && value <= MaxCluster(layout);

    private static Error CreateFileSystemError(string message) =>
        new($"exFAT file system has errors: {message}. Check and repair file system with chkdsk or fsck.exfat");
}

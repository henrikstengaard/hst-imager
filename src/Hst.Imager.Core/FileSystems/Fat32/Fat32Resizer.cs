using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;

namespace Hst.Imager.Core.FileSystems.Fat32;

/// <summary>
/// Resizes FAT32 file systems in place. Shrinking relocates clusters at end of file system to free clusters before new
/// end. Expanding a file system, which requires a larger file allocation table, renumbers all clusters to keep data at
/// its position and only relocates clusters used by the larger file allocation tables.
/// </summary>
public static partial class Fat32Resizer
{
    private const uint EntryMask = 0x0FFFFFFF;
    private const uint BadCluster = 0x0FFFFFF7;
    private const uint EndOfChain = 0x0FFFFFF8;
    private const int ChunkSize = 1024 * 1024;

    private record DirectoryReference(uint DirectoryCluster, int Offset, uint Cluster);

    private record FileSystemState(Fat32Layout Layout, uint[] Fat, List<DirectoryReference> References);

    /// <summary>
    /// Plan for resizing file system. Clusters keeping their position get new cluster number cluster - shift.
    /// </summary>
    private record ResizePlan(Fat32Layout Old, Fat32Layout New, uint Shift, Dictionary<uint, uint> Relocations)
    {
        public uint Map(uint cluster) =>
            Relocations.TryGetValue(cluster, out var newCluster) ? newCluster : cluster - Shift;

        /// <summary>
        /// Cluster keeps its position in resized file system.
        /// </summary>
        public bool IsKept(uint cluster) => cluster >= Shift + 2 && cluster - Shift <= New.MaxCluster;
    }

    /// <summary>
    /// Stream at offset starts with a FAT32 file system.
    /// </summary>
    public static async Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token = default) =>
        (await Fat32Layout.Read(stream, offset, token)).IsSuccess;

    /// <summary>
    /// Get min size file system can be shrunk to. File system is checked, which can take a while for large file
    /// systems.
    /// </summary>
    public static async Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, null, token);
        if (stateResult.IsFaulted)
        {
            return new Result<long>(stateResult.Error);
        }

        return new Result<long>(GetMinSize(stateResult.Value));
    }

    /// <summary>
    /// Get max size FAT32 file system at offset in stream can be expanded to, which is limited by 32-bit number of
    /// sectors and max number of clusters for its cluster size.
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
        long low = layout.TotalSectors;
        long high = uint.MaxValue;
        if (CreatePlan(state, high).IsSuccess)
        {
            return new Result<long>(high * layout.BytesPerSector);
        }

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
    /// Get min size, which is the smallest number of clusters with room for all used clusters. Bad clusters in kept
    /// clusters can't be used for relocated clusters, while bad clusters after new end are dropped.
    /// </summary>
    private static long GetMinSize(FileSystemState state)
    {
        var layout = state.Layout;
        long usedClusters = 0;
        for (var cluster = 2U; cluster <= layout.MaxCluster; cluster++)
        {
            if (IsUsed(state.Fat[cluster]))
            {
                usedClusters++;
            }
        }

        long minClusters = 0;
        long goodClusters = 0;
        for (var cluster = 2U; cluster <= layout.MaxCluster && goodClusters < usedClusters; cluster++)
        {
            minClusters++;
            if ((state.Fat[cluster] & EntryMask) != BadCluster)
            {
                goodClusters++;
            }
        }

        minClusters = Math.Max(minClusters, Fat32Layout.MinClusterCount);
        return (layout.DataStartSector + minClusters * layout.SectorsPerCluster) * layout.BytesPerSector;
    }

    /// <summary>
    /// Resize FAT32 file system at offset in stream to new size. Dry run checks file system and plans resize without
    /// writing anything. Cancelling a resize, which isn't a dry run, damages file system.
    /// </summary>
    /// <param name="stream">Stream with file system.</param>
    /// <param name="offset">Offset of file system in stream.</param>
    /// <param name="newSize">New size of file system in bytes.</param>
    /// <param name="dryRun">Check file system and plan resize without writing anything.</param>
    /// <param name="progress">Progress.</param>
    /// <param name="token">Cancellation token.</param>
    public static async Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, progress, token);
        if (stateResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(stateResult.Error);
        }

        var state = stateResult.Value;
        var old = state.Layout;
        var newTotalSectors = newSize / old.BytesPerSector;

        var planResult = CreatePlan(state, newTotalSectors);
        if (planResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(planResult.Error);
        }

        var plan = planResult.Value;
        var messages = new List<string>();
        if (plan.New.FatSize != old.FatSize)
        {
            messages.Add(
                $"File allocation table size is changed from {old.FatSize} to {plan.New.FatSize} sectors, which renumbers all clusters");
        }

        if (plan.Relocations.Count > 0)
        {
            var relocatedSize = plan.Relocations.Count * old.ClusterSize;
            messages.Add(
                $"Relocating {plan.Relocations.Count} clusters ({relocatedSize.FormatBytes()})");
        }

        var result = new FileSystemResizeResult
        {
            OldSize = old.Size,
            NewSize = plan.New.Size,
            ClustersRelocated = plan.Relocations.Count,
            Messages = messages
        };

        if (dryRun || plan.New.TotalSectors == old.TotalSectors)
        {
            return new Result<FileSystemResizeResult>(result);
        }

        token.ThrowIfCancellationRequested();

        await RelocateClusters(stream, offset, plan, progress, token);
        await UpdateDirectories(stream, offset, plan, state.References, progress);
        var newFat = CreateFat(plan, state.Fat);
        await WriteFats(stream, offset, plan.New, newFat, progress);
        await UpdateBootSectors(stream, offset, plan.New);
        await UpdateFsInfo(stream, offset, plan.New, newFat);
        await stream.FlushAsync(CancellationToken.None);

        return new Result<FileSystemResizeResult>(result);
    }

    /// <summary>
    /// Update number of hidden sectors before file system in boot sector and backup boot sector, which is the start
    /// sector of partition.
    /// </summary>
    public static async Task<Result> UpdateHiddenSectors(Stream stream, long offset, uint hiddenSectors,
        CancellationToken token)
    {
        var layoutResult = await Fat32Layout.Read(stream, offset, token);
        if (layoutResult.IsFaulted)
        {
            return new Result(layoutResult.Error);
        }

        var layout = layoutResult.Value;
        foreach (var sector in GetBootSectors(layout))
        {
            await UpdateSector(stream, offset, layout, sector, bytes =>
            {
                if (Fat32Layout.Parse(bytes).IsFaulted)
                {
                    return false;
                }

                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x1c), hiddenSectors);
                return true;
            });
        }

        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }

    /// <summary>
    /// Update free cluster count and next free cluster in file system info sector and its backup from file allocation
    /// table, e.g. after files are written by a file system implementation, which doesn't maintain them. File
    /// allocation table is read in chunks, so it isn't kept in memory.
    /// </summary>
    public static async Task<Result> UpdateFreeClusters(Stream stream, long offset, CancellationToken token)
    {
        var layoutResult = await Fat32Layout.Read(stream, offset, token);
        if (layoutResult.IsFaulted)
        {
            return new Result(layoutResult.Error);
        }

        var layout = layoutResult.Value;
        var (freeClusters, nextFree) = await CountFreeClusters(stream, offset, layout, token);
        await WriteFsInfo(stream, offset, layout, freeClusters, nextFree);
        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }

    /// <summary>
    /// Count free clusters and get first free cluster by reading file allocation table in chunks of whole sectors.
    /// </summary>
    private static async Task<(uint FreeClusters, uint NextFree)> CountFreeClusters(Stream stream, long offset,
        Fat32Layout layout, CancellationToken token)
    {
        var fatNumber = layout.IsMirroringDisabled ? layout.ActiveFat : 0;
        var entries = (long)layout.MaxCluster + 1;
        var size = (entries * 4 + layout.BytesPerSector - 1) / layout.BytesPerSector * layout.BytesPerSector;
        var buffer = new byte[ChunkSize];

        uint freeClusters = 0;
        var nextFree = uint.MaxValue;
        stream.Seek(offset + layout.GetFatOffset(fatNumber), SeekOrigin.Begin);
        for (long position = 0; position < size; position += buffer.Length)
        {
            var length = (int)Math.Min(buffer.Length, size - position);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), token);
            var first = position / 4;
            var count = (int)Math.Min(length / 4, entries - first);
            for (var i = 0; i < count; i++)
            {
                var cluster = (uint)(first + i);
                if (cluster < 2 || (BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(i * 4)) & EntryMask) != 0)
                {
                    continue;
                }

                freeClusters++;
                if (nextFree == uint.MaxValue)
                {
                    nextFree = cluster;
                }
            }
        }

        return (freeClusters, nextFree);
    }

    private static uint GetEntryCluster(ReadOnlySpan<byte> entry) =>
        ((uint)BinaryPrimitives.ReadUInt16LittleEndian(entry[20..]) << 16) |
        BinaryPrimitives.ReadUInt16LittleEndian(entry[26..]);

    private static string FormatName(ReadOnlySpan<byte> entry)
    {
        var name = System.Text.Encoding.ASCII.GetString(entry[..8]).TrimEnd();
        var extension = System.Text.Encoding.ASCII.GetString(entry.Slice(8, 3)).TrimEnd();
        return extension.Length > 0 ? $"{name}.{extension}" : name;
    }

    private static bool IsUsed(uint value)
    {
        var masked = value & EntryMask;
        return masked != 0 && masked != BadCluster;
    }

    private static bool IsPointer(Fat32Layout layout, uint value) => value >= 2 && value <= layout.MaxCluster;

    private static Error CreateFileSystemError(string message) =>
        new($"FAT32 file system has errors: {message}. Check and repair file system with recovery fs repair, chkdsk or fsck.vfat");
}

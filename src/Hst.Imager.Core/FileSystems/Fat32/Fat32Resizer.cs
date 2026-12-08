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

namespace Hst.Imager.Core.FileSystems.Fat32;

/// <summary>
/// Progress of resizing a FAT32 file system. Bytes total is 0 for stages without data processed.
/// </summary>
public record Fat32ResizeProgress(string Stage, long BytesProcessed, long BytesTotal);

/// <summary>
/// Result of resizing a FAT32 file system.
/// </summary>
public class Fat32ResizeResult
{
    public long OldSize { get; init; }
    public long NewSize { get; init; }
    public long ClustersRelocated { get; init; }
    public IReadOnlyList<string> Messages { get; init; } = [];
}

/// <summary>
/// Resizes FAT32 file systems in place. Shrinking relocates clusters at end of file system to free clusters before new
/// end. Expanding a file system, which requires a larger file allocation table, renumbers all clusters to keep data at
/// its position and only relocates clusters used by the larger file allocation tables.
/// </summary>
public static class Fat32Resizer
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
    public static async Task<Result<Fat32ResizeResult>> Resize(Stream stream, long offset, long newSize, bool dryRun,
        IProgress<Fat32ResizeProgress> progress, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, progress, token);
        if (stateResult.IsFaulted)
        {
            return new Result<Fat32ResizeResult>(stateResult.Error);
        }

        var state = stateResult.Value;
        var old = state.Layout;
        var newTotalSectors = newSize / old.BytesPerSector;

        var planResult = CreatePlan(state, newTotalSectors);
        if (planResult.IsFaulted)
        {
            return new Result<Fat32ResizeResult>(planResult.Error);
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

        var result = new Fat32ResizeResult
        {
            OldSize = old.Size,
            NewSize = plan.New.Size,
            ClustersRelocated = plan.Relocations.Count,
            Messages = messages
        };

        if (dryRun || plan.New.TotalSectors == old.TotalSectors)
        {
            return new Result<Fat32ResizeResult>(result);
        }

        token.ThrowIfCancellationRequested();

        await RelocateClusters(stream, offset, plan, progress, token);
        await UpdateDirectories(stream, offset, plan, state.References, progress);
        var newFat = CreateFat(plan, state.Fat);
        await WriteFats(stream, offset, plan.New, newFat, progress);
        await UpdateBootSectors(stream, offset, plan.New);
        await UpdateFsInfo(stream, offset, plan.New, newFat);
        await stream.FlushAsync(CancellationToken.None);

        return new Result<Fat32ResizeResult>(result);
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

    private static async Task<Result<FileSystemState>> ReadState(Stream stream, long offset,
        IProgress<Fat32ResizeProgress> progress, CancellationToken token)
    {
        var layoutResult = await Fat32Layout.Read(stream, offset, token);
        if (layoutResult.IsFaulted)
        {
            return new Result<FileSystemState>(layoutResult.Error);
        }

        var layout = layoutResult.Value;
        progress?.Report(new Fat32ResizeProgress("Checking file system", 0, 0));

        var fat = await ReadFat(stream, offset, layout, token);
        var fatError = ValidateFat(layout, fat);
        if (fatError != null)
        {
            return new Result<FileSystemState>(fatError);
        }

        var referencesResult = await ReadDirectories(stream, offset, layout, fat, token);
        return referencesResult.IsFaulted
            ? new Result<FileSystemState>(referencesResult.Error)
            : new Result<FileSystemState>(new FileSystemState(layout, fat, referencesResult.Value));
    }

    private static async Task<uint[]> ReadFat(Stream stream, long offset, Fat32Layout layout,
        CancellationToken token)
    {
        var entries = new uint[layout.MaxCluster + 1];
        var fatNumber = layout.IsMirroringDisabled ? layout.ActiveFat : 0;
        var buffer = new byte[ChunkSize];

        // read whole sectors, as physical drives only support reading sectors
        var size = ((long)entries.Length * 4 + layout.BytesPerSector - 1) / layout.BytesPerSector *
                   layout.BytesPerSector;

        stream.Seek(offset + layout.GetFatOffset(fatNumber), SeekOrigin.Begin);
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

    private static Error ValidateFat(Fat32Layout layout, uint[] fat)
    {
        for (var cluster = 2U; cluster <= layout.MaxCluster; cluster++)
        {
            var value = fat[cluster] & EntryMask;
            if (value == 0 || value == BadCluster || value >= EndOfChain || IsPointer(layout, value))
            {
                continue;
            }

            return CreateFileSystemError($"Cluster {cluster} points to invalid cluster {value}");
        }

        return null;
    }

    /// <summary>
    /// Read all directories and their references to first cluster of files and directories. Directories are checked
    /// for invalid clusters and loops.
    /// </summary>
    private static async Task<Result<List<DirectoryReference>>> ReadDirectories(Stream stream, long offset,
        Fat32Layout layout, uint[] fat, CancellationToken token)
    {
        var references = new List<DirectoryReference>();
        var visited = new BitArray((int)Math.Min(int.MaxValue, (long)layout.MaxCluster + 1));
        var directories = new Queue<uint>();
        directories.Enqueue(layout.RootCluster);
        var buffer = new byte[layout.ClusterSize];

        while (directories.Count > 0)
        {
            token.ThrowIfCancellationRequested();

            var cluster = directories.Dequeue();
            var isEnd = false;
            while (true)
            {
                if (!IsPointer(layout, cluster) || !IsUsed(fat[cluster]))
                {
                    return new Result<List<DirectoryReference>>(
                        CreateFileSystemError($"Directory uses invalid cluster {cluster}"));
                }

                if (visited[(int)cluster])
                {
                    return new Result<List<DirectoryReference>>(
                        CreateFileSystemError($"Directory cluster {cluster} is used more than once"));
                }

                visited[(int)cluster] = true;

                if (!isEnd)
                {
                    stream.Seek(offset + layout.GetClusterOffset(cluster), SeekOrigin.Begin);
                    await stream.ReadExactlyAsync(buffer, token);
                    var error = ReadEntries(layout, fat, cluster, buffer, references, directories, ref isEnd);
                    if (error != null)
                    {
                        return new Result<List<DirectoryReference>>(error);
                    }
                }

                var next = fat[cluster] & EntryMask;
                if (next >= EndOfChain)
                {
                    break;
                }

                cluster = next;
            }
        }

        return new Result<List<DirectoryReference>>(references);
    }

    private static Error ReadEntries(Fat32Layout layout, uint[] fat, uint directoryCluster, byte[] data,
        List<DirectoryReference> references, Queue<uint> directories, ref bool isEnd)
    {
        for (var entryOffset = 0; entryOffset < data.Length; entryOffset += 32)
        {
            var entry = data.AsSpan(entryOffset, 32);
            if (entry[0] == 0)
            {
                isEnd = true;
                return null;
            }

            var attributes = entry[11];
            if (entry[0] == 0xe5 || (attributes & 0x3f) == 0x0f || (attributes & 0x08) != 0)
            {
                continue;
            }

            var cluster = GetEntryCluster(entry);
            if (cluster == 0)
            {
                continue;
            }

            if (!IsPointer(layout, cluster) || !IsUsed(fat[cluster]))
            {
                return CreateFileSystemError(
                    $"Directory entry '{FormatName(entry)}' uses invalid cluster {cluster}");
            }

            references.Add(new DirectoryReference(directoryCluster, entryOffset, cluster));

            var isDotEntry = entry[0] == '.';
            if ((attributes & 0x10) != 0 && !isDotEntry)
            {
                directories.Enqueue(cluster);
            }
        }

        return null;
    }

    private static Result<ResizePlan> CreatePlan(FileSystemState state, long newTotalSectors)
    {
        var old = state.Layout;
        var fat = state.Fat;

        if (newTotalSectors > uint.MaxValue)
        {
            return new Result<ResizePlan>(new Error(
                $"FAT32 file system can't be larger than {((long)uint.MaxValue * old.BytesPerSector).FormatBytes()}"));
        }

        var minTotalSectors = old.DataStartSector + (long)Fat32Layout.MinClusterCount * old.SectorsPerCluster;
        if (newTotalSectors < minTotalSectors)
        {
            var minSize = minTotalSectors * old.BytesPerSector;
            return new Result<ResizePlan>(new Error(
                $"FAT32 file system with cluster size {old.ClusterSize} bytes requires a min size of '{minSize.FormatBytes()}' ({minSize} bytes)"));
        }

        // file allocation table is kept, if it has room for clusters. otherwise it's expanded by a size, which moves
        // start of data area a whole number of clusters
        var layout = old with { TotalSectors = (uint)newTotalSectors };
        uint shift = 0;
        if (layout.ClusterCount > layout.FatCapacity)
        {
            for (var fatSizeIncrease = GetMinFatSizeIncrease(old, newTotalSectors); ; fatSizeIncrease++)
            {
                if (old.NumberOfFats * fatSizeIncrease % old.SectorsPerCluster != 0)
                {
                    continue;
                }

                var candidate = layout with { FatSize = (uint)(old.FatSize + fatSizeIncrease) };
                if (candidate.DataStartSector + (long)Fat32Layout.MinClusterCount * old.SectorsPerCluster >
                    newTotalSectors)
                {
                    return new Result<ResizePlan>(new Error(
                        "FAT32 file system doesn't have room for a larger file allocation table"));
                }

                if (candidate.ClusterCount <= candidate.FatCapacity)
                {
                    layout = candidate;
                    shift = (uint)(old.NumberOfFats * fatSizeIncrease / old.SectorsPerCluster);
                    break;
                }
            }
        }

        if (layout.ClusterCount > Fat32Layout.MaxClusterCount)
        {
            return new Result<ResizePlan>(new Error(
                $"FAT32 file system with cluster size {old.ClusterSize} bytes can't have more than {Fat32Layout.MaxClusterCount} clusters. Use a smaller size"));
        }

        var plan = new ResizePlan(old, layout, shift, new Dictionary<uint, uint>());

        // used clusters not kept are relocated to clusters, which are free in resized file system
        var relocate = new List<uint>();
        for (var cluster = 2U; cluster <= old.MaxCluster; cluster++)
        {
            if (IsUsed(fat[cluster]) && !plan.IsKept(cluster))
            {
                relocate.Add(cluster);
            }
        }

        var target = 2U;
        foreach (var cluster in relocate)
        {
            while (target <= layout.MaxCluster && IsOccupied(plan, fat, target))
            {
                target++;
            }

            if (target > layout.MaxCluster)
            {
                var size = (long)relocate.Count * old.ClusterSize;
                return new Result<ResizePlan>(new Error(
                    $"FAT32 file system doesn't have enough free space to relocate '{size.FormatBytes()}' ({size} bytes) used at end of it"));
            }

            plan.Relocations[cluster] = target++;
        }

        // root directory is renumbered or relocated like other directories
        return new Result<ResizePlan>(plan with { New = layout with { RootCluster = plan.Map(old.RootCluster) } });
    }

    /// <summary>
    /// Get lower bound for increase of file allocation table size, which gives file allocation table room for
    /// clusters. Increase is solved without rounding clusters down and lowered by a margin, so smallest increase
    /// found by searching from lower bound is the same as searching from 1, as a larger file allocation table always
    /// has room for at least as many clusters.
    /// </summary>
    private static long GetMinFatSizeIncrease(Fat32Layout old, long newTotalSectors)
    {
        var entriesPerSector = old.BytesPerSector / 4.0;
        var dataSectors = newTotalSectors - old.ReservedSectors - (double)old.NumberOfFats * old.FatSize;
        var increase = (dataSectors / old.SectorsPerCluster + 2 - old.FatSize * entriesPerSector) /
                       (entriesPerSector + (double)old.NumberOfFats / old.SectorsPerCluster);
        return Math.Max(1, (long)Math.Floor(increase) - old.SectorsPerCluster - 2);
    }

    /// <summary>
    /// Cluster in resized file system is occupied by a cluster keeping its position, which is used or bad.
    /// </summary>
    private static bool IsOccupied(ResizePlan plan, uint[] fat, uint newCluster)
    {
        var oldCluster = (long)newCluster + plan.Shift;
        return oldCluster <= plan.Old.MaxCluster && (fat[oldCluster] & EntryMask) != 0;
    }

    private static uint[] CreateFat(ResizePlan plan, uint[] fat)
    {
        var newFat = new uint[plan.New.MaxCluster + 1];
        newFat[0] = fat[0];
        newFat[1] = fat[1];

        for (var cluster = 2U; cluster <= plan.Old.MaxCluster; cluster++)
        {
            var value = fat[cluster] & EntryMask;
            if (value == 0)
            {
                continue;
            }

            // upper 4 bits of entries are reserved and must be kept, when entries are changed
            var reserved = fat[cluster] & ~EntryMask;
            if (value == BadCluster)
            {
                if (plan.IsKept(cluster))
                {
                    newFat[cluster - plan.Shift] = reserved | BadCluster;
                }

                continue;
            }

            newFat[plan.Map(cluster)] = reserved | (IsPointer(plan.Old, value) ? plan.Map(value) : value);
        }

        return newFat;
    }

    private static async Task RelocateClusters(Stream stream, long offset, ResizePlan plan,
        IProgress<Fat32ResizeProgress> progress, CancellationToken token)
    {
        if (plan.Relocations.Count == 0)
        {
            return;
        }

        const string stage = "Relocating data";
        var clusterSize = plan.Old.ClusterSize;
        var maxRunClusters = (int)Math.Max(1, ChunkSize / clusterSize);
        var buffer = new byte[maxRunClusters * clusterSize];
        var relocations = plan.Relocations.OrderBy(x => x.Key).ToList();
        var bytesTotal = relocations.Count * clusterSize;
        long bytesProcessed = 0;
        progress?.Report(new Fat32ResizeProgress(stage, 0, bytesTotal));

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

            var length = (int)(run * clusterSize);
            stream.Seek(offset + plan.Old.GetClusterOffset(relocations[i].Key), SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), CancellationToken.None);
            stream.Seek(offset + plan.New.GetClusterOffset(relocations[i].Value), SeekOrigin.Begin);
            await stream.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None);

            i += run;
            bytesProcessed += length;
            progress?.Report(new Fat32ResizeProgress(stage, bytesProcessed, bytesTotal));
        }
    }

    /// <summary>
    /// Update references to first cluster of files and directories, which are renumbered or relocated. Directories
    /// are updated at their new position.
    /// </summary>
    private static async Task UpdateDirectories(Stream stream, long offset, ResizePlan plan,
        List<DirectoryReference> references, IProgress<Fat32ResizeProgress> progress)
    {
        var changed = references.Where(x => plan.Map(x.Cluster) != x.Cluster)
            .GroupBy(x => x.DirectoryCluster)
            .ToList();
        if (changed.Count == 0)
        {
            return;
        }

        progress?.Report(new Fat32ResizeProgress("Updating directories", 0, 0));

        var buffer = new byte[plan.New.ClusterSize];
        foreach (var directory in changed)
        {
            var position = offset + plan.New.GetClusterOffset(plan.Map(directory.Key));
            stream.Seek(position, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer, CancellationToken.None);

            foreach (var reference in directory)
            {
                var cluster = plan.Map(reference.Cluster);
                var entry = buffer.AsSpan(reference.Offset, 32);
                BinaryPrimitives.WriteUInt16LittleEndian(entry[20..], (ushort)(cluster >> 16));
                BinaryPrimitives.WriteUInt16LittleEndian(entry[26..], (ushort)(cluster & 0xffff));
            }

            stream.Seek(position, SeekOrigin.Begin);
            await stream.WriteAsync(buffer, CancellationToken.None);
        }
    }

    private static async Task WriteFats(Stream stream, long offset, Fat32Layout layout, uint[] fat,
        IProgress<Fat32ResizeProgress> progress)
    {
        const string stage = "Writing file allocation tables";
        var fatBytes = (long)layout.FatSize * layout.BytesPerSector;
        var bytesTotal = fatBytes * layout.NumberOfFats;
        var buffer = new byte[ChunkSize];
        progress?.Report(new Fat32ResizeProgress(stage, 0, bytesTotal));

        for (var fatNumber = 0; fatNumber < layout.NumberOfFats; fatNumber++)
        {
            stream.Seek(offset + layout.GetFatOffset(fatNumber), SeekOrigin.Begin);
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
                progress?.Report(new Fat32ResizeProgress(stage, fatNumber * fatBytes + position + length,
                    bytesTotal));
            }
        }
    }

    private static async Task UpdateBootSectors(Stream stream, long offset, Fat32Layout layout)
    {
        foreach (var sector in GetBootSectors(layout))
        {
            await UpdateSector(stream, offset, layout, sector, bytes =>
            {
                if (Fat32Layout.Parse(bytes).IsFaulted && sector != 0)
                {
                    return false;
                }

                var span = bytes.AsSpan();
                BinaryPrimitives.WriteUInt32LittleEndian(span[0x20..], layout.TotalSectors);
                BinaryPrimitives.WriteUInt32LittleEndian(span[0x24..], layout.FatSize);
                BinaryPrimitives.WriteUInt32LittleEndian(span[0x2c..], layout.RootCluster);
                return true;
            });
        }
    }

    private static async Task UpdateFsInfo(Stream stream, long offset, Fat32Layout layout, uint[] fat)
    {
        uint freeClusters = 0;
        var nextFree = uint.MaxValue;
        for (var cluster = 2U; cluster <= layout.MaxCluster; cluster++)
        {
            if ((fat[cluster] & EntryMask) != 0)
            {
                continue;
            }

            freeClusters++;
            if (nextFree == uint.MaxValue)
            {
                nextFree = cluster;
            }
        }

        await WriteFsInfo(stream, offset, layout, freeClusters, nextFree);
    }

    /// <summary>
    /// Write free cluster count and next free cluster in file system info sector and its backup.
    /// </summary>
    private static async Task WriteFsInfo(Stream stream, long offset, Fat32Layout layout, uint freeClusters,
        uint nextFree)
    {
        var sectors = new List<int> { layout.FsInfoSector };
        if (layout.BackupBootSector > 0)
        {
            sectors.Add(layout.BackupBootSector + layout.FsInfoSector);
        }

        foreach (var sector in sectors.Where(x => x > 0 && x < layout.ReservedSectors))
        {
            await UpdateSector(stream, offset, layout, sector, bytes =>
            {
                var span = bytes.AsSpan();
                if (BinaryPrimitives.ReadUInt32LittleEndian(span) != 0x41615252 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(span[0x1e4..]) != 0x61417272)
                {
                    return false;
                }

                BinaryPrimitives.WriteUInt32LittleEndian(span[0x1e8..], freeClusters);
                BinaryPrimitives.WriteUInt32LittleEndian(span[0x1ec..], nextFree);
                return true;
            });
        }
    }

    private static IEnumerable<int> GetBootSectors(Fat32Layout layout) =>
        layout.BackupBootSector > 0 && layout.BackupBootSector < layout.ReservedSectors
            ? [0, layout.BackupBootSector]
            : [0];

    /// <summary>
    /// Read sector, update it and write it, if update returns true.
    /// </summary>
    private static async Task UpdateSector(Stream stream, long offset, Fat32Layout layout, int sector,
        Func<byte[], bool> update)
    {
        var bytes = new byte[layout.BytesPerSector];
        var position = offset + (long)sector * layout.BytesPerSector;
        stream.Seek(position, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bytes, CancellationToken.None);
        if (!update(bytes))
        {
            return;
        }

        stream.Seek(position, SeekOrigin.Begin);
        await stream.WriteAsync(bytes, CancellationToken.None);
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
        new($"FAT32 file system has errors: {message}. Check and repair file system with chkdsk or fsck.vfat");
}

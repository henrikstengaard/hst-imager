using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.ExFat;

/// <summary>
/// Relocating clusters and writing directories, file allocation table, allocation bitmap and boot regions.
/// </summary>
public static partial class ExFatResizer
{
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
}

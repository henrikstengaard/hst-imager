using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Fat32;

/// <summary>
/// Relocating clusters and writing directories, file allocation tables, boot sectors and FS info sector.
/// </summary>
public static partial class Fat32Resizer
{
    private static async Task RelocateClusters(Stream stream, long offset, ResizePlan plan,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token)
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

            var length = (int)(run * clusterSize);
            stream.Seek(offset + plan.Old.GetClusterOffset(relocations[i].Key), SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), CancellationToken.None);
            stream.Seek(offset + plan.New.GetClusterOffset(relocations[i].Value), SeekOrigin.Begin);
            await stream.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None);

            i += run;
            bytesProcessed += length;
            progress?.Report(new FileSystemResizeProgress(stage, bytesProcessed, bytesTotal));
        }
    }

    /// <summary>
    /// Update references to first cluster of files and directories, which are renumbered or relocated. Directories
    /// are updated at their new position.
    /// </summary>
    private static async Task UpdateDirectories(Stream stream, long offset, ResizePlan plan,
        List<DirectoryReference> references, IProgress<FileSystemResizeProgress> progress)
    {
        var changed = references.Where(x => plan.Map(x.Cluster) != x.Cluster)
            .GroupBy(x => x.DirectoryCluster)
            .ToList();
        if (changed.Count == 0)
        {
            return;
        }

        progress?.Report(new FileSystemResizeProgress("Updating directories", 0, 0));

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
        IProgress<FileSystemResizeProgress> progress)
    {
        const string stage = "Writing file allocation tables";
        var fatBytes = (long)layout.FatSize * layout.BytesPerSector;
        var bytesTotal = fatBytes * layout.NumberOfFats;
        var buffer = new byte[ChunkSize];
        progress?.Report(new FileSystemResizeProgress(stage, 0, bytesTotal));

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
                progress?.Report(new FileSystemResizeProgress(stage, fatNumber * fatBytes + position + length,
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
}

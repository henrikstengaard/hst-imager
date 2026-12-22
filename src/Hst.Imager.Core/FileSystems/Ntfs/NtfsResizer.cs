using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Resizes NTFS file systems in place. Expanding extends cluster bitmap and bad clusters file and writes a new backup
/// boot sector at new end. Shrinking relocates clusters after new end to free clusters before new end and updates
/// run lists in MFT records, like ntfsresize. Volumes, which are dirty, hibernated or have an unclean log file, are
/// refused.
/// </summary>
public static partial class NtfsResizer
{
    private const int CopyBufferSize = 1024 * 1024;

    /// <summary>
    /// Max number of clusters supported by Windows.
    /// </summary>
    public const long MaxClusters = uint.MaxValue;

    private const string ShadowCopyGuid = "{3808876b-c176-4e48-b7ae-04046e6cc752}";

    /// <summary>
    /// Non-resident attribute extent in a MFT record.
    /// </summary>
    private record AttributeExtent(long Record, ushort AttributeId, uint Type, string Name, bool IsCompressed,
        IReadOnlyList<NtfsRun> Runs);

    private class State
    {
        public NtfsVolume Volume { get; init; }
        public NtfsClusterBitmap Bitmap { get; init; }
        public NtfsFileRecord BitmapRecord { get; init; }
        public NtfsAttribute BitmapData { get; init; }
        public NtfsFileRecord BadClustersRecord { get; init; }
        public NtfsAttribute BadClusters { get; init; }
        public List<AttributeExtent> Extents { get; init; }
        public bool HasShadowCopies { get; init; }

        /// <summary>
        /// Unused bits after last cluster in cluster bitmap are set.
        /// </summary>
        public bool PaddingSet { get; init; }
    }

    private class Plan
    {
        public long NewClusters { get; init; }
        public long NewTotalSectors { get; init; }
        public byte[] NewBitmap { get; set; }
        public IReadOnlyList<NtfsRun> NewBitmapRuns { get; set; }
        public List<(long Source, long Destination, long Count)> Moves { get; } = [];
        public Dictionary<long, NtfsFileRecord> Records { get; } = new();
        public IReadOnlyList<NtfsRun> NewMftRuns { get; set; }
        public IReadOnlyList<NtfsRun> NewMftMirrorRuns { get; set; }
        public long ClustersRelocated => Moves.Sum(x => x.Count);
    }

    /// <summary>
    /// Stream at offset starts with a NTFS file system.
    /// </summary>
    public static async Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token = default) =>
        (await NtfsBootSector.Read(stream, offset, token)).IsSuccess;

    /// <summary>
    /// Check NTFS file system can be resized: volume isn't dirty or hibernated, log file is clean and clusters used
    /// by attributes are marked in use in cluster bitmap and not used twice.
    /// </summary>
    public static async Task<Result> Check(Stream stream, long offset, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, null, token);
        return stateResult.IsFaulted ? new Result(stateResult.Error) : new Result();
    }

    /// <summary>
    /// Get max size NTFS file system can be expanded to, which is limited by max number of clusters.
    /// </summary>
    public static async Task<Result<long>> GetMaxSize(Stream stream, long offset, CancellationToken token)
    {
        var bootSectorResult = await NtfsBootSector.Read(stream, offset, token);
        if (bootSectorResult.IsFaulted)
        {
            return new Result<long>(bootSectorResult.Error);
        }

        var bootSector = bootSectorResult.Value;
        return new Result<long>((MaxClusters * bootSector.SectorsPerCluster + 1) * bootSector.BytesPerSector);
    }

    /// <summary>
    /// Get min size NTFS file system can be shrunk to including backup boot sector. File system is checked, which
    /// reads all MFT records.
    /// </summary>
    public static async Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, null, token);
        if (stateResult.IsFaulted)
        {
            return new Result<long>(stateResult.Error);
        }

        var state = stateResult.Value;
        var volume = state.Volume;
        var oldClusters = volume.ClusterCount;

        // used clusters is lower bound for min size. clusters, which can't be relocated or run lists, which don't
        // fit in records, can require more clusters, so min size is found with binary search
        var low = Math.Max(1, state.Bitmap.CountUsed(oldClusters));
        var high = oldClusters;
        if (low >= high)
        {
            return new Result<long>(volume.BootSector.Size);
        }

        if ((await CreatePlan(state, low * volume.BootSector.SectorsPerCluster, token)).IsSuccess)
        {
            high = low;
        }
        else
        {
            while (high - low > 1)
            {
                token.ThrowIfCancellationRequested();
                var middle = low + (high - low) / 2;
                if ((await CreatePlan(state, middle * volume.BootSector.SectorsPerCluster, token)).IsSuccess)
                {
                    high = middle;
                }
                else
                {
                    low = middle;
                }
            }
        }

        return new Result<long>((high * volume.BootSector.SectorsPerCluster + 1) * volume.BootSector.BytesPerSector);
    }

    /// <summary>
    /// Resize NTFS file system at offset in stream to new size including backup boot sector. Dry run checks file
    /// system and plans resize without writing anything. Cancelling a resize, which isn't a dry run, damages file
    /// system.
    /// </summary>
    public static async Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize,
        bool dryRun, IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        var stateResult = await ReadState(stream, offset, progress, token);
        if (stateResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(stateResult.Error);
        }

        var state = stateResult.Value;
        var volume = state.Volume;
        var bootSector = volume.BootSector;
        var newTotalSectors = newSize / bootSector.BytesPerSector - 1;

        var planResult = await CreatePlan(state, newTotalSectors, token);
        if (planResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(planResult.Error);
        }

        var plan = planResult.Value;
        var messages = new List<string>();
        if (plan.ClustersRelocated > 0)
        {
            messages.Add(
                $"Relocating {plan.ClustersRelocated} clusters ({(plan.ClustersRelocated * volume.ClusterSize).FormatBytes()})");
        }

        if (plan.ClustersRelocated > 0 && state.HasShadowCopies)
        {
            messages.Add("Volume shadow copies (restore points) become invalid, as clusters are relocated");
        }

        var result = new FileSystemResizeResult
        {
            OldSize = bootSector.Size,
            NewSize = (plan.NewTotalSectors + 1) * bootSector.BytesPerSector,
            ClustersRelocated = plan.ClustersRelocated,
            Messages = messages
        };

        if (dryRun || plan.NewTotalSectors == bootSector.TotalSectors)
        {
            return new Result<FileSystemResizeResult>(result);
        }

        token.ThrowIfCancellationRequested();

        await Execute(volume, plan, progress);

        return new Result<FileSystemResizeResult>(result);
    }

    /// <summary>
    /// Update number of hidden sectors before file system in boot sector and backup boot sector, which is the start
    /// sector of partition.
    /// </summary>
    public static async Task<Result> UpdateHiddenSectors(Stream stream, long offset, uint hiddenSectors,
        CancellationToken token)
    {
        var bootSectorResult = await NtfsBootSector.Read(stream, offset, token);
        if (bootSectorResult.IsFaulted)
        {
            return new Result(bootSectorResult.Error);
        }

        var bootSector = bootSectorResult.Value;
        foreach (var sectorOffset in new[] { 0, bootSector.BackupBootSectorOffset })
        {
            if (offset + sectorOffset + bootSector.BytesPerSector > stream.Length)
            {
                continue;
            }

            var bytes = new byte[bootSector.BytesPerSector];
            stream.Seek(offset + sectorOffset, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(bytes, token);

            // backup boot sector is only updated, if it exists
            if (NtfsBootSector.Parse(bytes).IsFaulted)
            {
                continue;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(NtfsBootSector.HiddenSectorsOffset), hiddenSectors);
            stream.Seek(offset + sectorOffset, SeekOrigin.Begin);
            await stream.WriteAsync(bytes, CancellationToken.None);
        }

        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }

    /// <summary>
    /// Execute plan. Relocated clusters are copied first, as their source isn't changed, then MFT records, cluster
    /// bitmap and backup boot sector are written. Boot sector is written last.
    /// </summary>
    private static async Task Execute(NtfsVolume volume, Plan plan, IProgress<FileSystemResizeProgress> progress)
    {
        var clusterSize = volume.ClusterSize;
        var buffer = new byte[Math.Max(CopyBufferSize, clusterSize)];

        if (plan.Moves.Count > 0)
        {
            const string stage = "Relocating clusters";
            var bytesTotal = plan.ClustersRelocated * clusterSize;
            long bytesProcessed = 0;
            progress?.Report(new FileSystemResizeProgress(stage, 0, bytesTotal));
            foreach (var move in plan.Moves.OrderBy(x => x.Source))
            {
                await volume.CopyClusters(move.Source, move.Destination, move.Count, buffer);
                bytesProcessed += move.Count * clusterSize;
                progress?.Report(new FileSystemResizeProgress(stage, bytesProcessed, bytesTotal));
            }

            await volume.Stream.FlushAsync(CancellationToken.None);
        }

        progress?.Report(new FileSystemResizeProgress("Updating MFT records", 0, 0));

        // cluster bitmap is written before records, so a larger bitmap is written to its new clusters first
        await volume.WriteData(plan.NewBitmapRuns, 0, plan.NewBitmap, 0, plan.NewBitmap.Length);

        volume.SetMftRuns(plan.NewMftRuns, plan.NewMftMirrorRuns);
        foreach (var record in plan.Records.Values.OrderBy(x => x.Number))
        {
            await volume.WriteRecord(record);
        }

        await volume.Stream.FlushAsync(CancellationToken.None);

        progress?.Report(new FileSystemResizeProgress("Updating boot sectors", 0, 0));

        var bootSector = volume.BootSector;
        var bytes = new byte[bootSector.BytesPerSector];
        volume.Stream.Seek(volume.Offset, SeekOrigin.Begin);
        await volume.Stream.ReadExactlyAsync(bytes, CancellationToken.None);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(NtfsBootSector.TotalSectorsOffset),
            plan.NewTotalSectors);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(NtfsBootSector.MftLcnOffset),
            plan.NewMftRuns[0].Lcn ?? bootSector.MftLcn);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(NtfsBootSector.MftMirrorLcnOffset),
            plan.NewMftMirrorRuns[0].Lcn ?? bootSector.MftMirrorLcn);

        // backup boot sector is written at new end before boot sector
        volume.Stream.Seek(volume.Offset + plan.NewTotalSectors * bootSector.BytesPerSector, SeekOrigin.Begin);
        await volume.Stream.WriteAsync(bytes, CancellationToken.None);
        await volume.Stream.FlushAsync(CancellationToken.None);

        volume.Stream.Seek(volume.Offset, SeekOrigin.Begin);
        await volume.Stream.WriteAsync(bytes, CancellationToken.None);
        await volume.Stream.FlushAsync(CancellationToken.None);
    }
}

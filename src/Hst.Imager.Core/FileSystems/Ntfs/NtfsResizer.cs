using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
public static class NtfsResizer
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
    /// Read state of file system: cluster bitmap and non-resident attribute extents of all MFT records. Volume is
    /// checked for being dirty, hibernated or having an unclean log file, and clusters used by attributes are
    /// checked against cluster bitmap.
    /// </summary>
    private static async Task<Result<State>> ReadState(Stream stream, long offset,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        const string stage = "Checking file system";
        progress?.Report(new FileSystemResizeProgress(stage, 0, 0));

        var volumeResult = await NtfsVolume.Open(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            return new Result<State>(volumeResult.Error);
        }

        var volume = volumeResult.Value;
        var safetyResult = await NtfsSafety.CheckVolume(volume, token);
        if (safetyResult.IsFaulted)
        {
            return new Result<State>(safetyResult.Error);
        }

        var bitmapResult = await volume.ReadBitmap(token);
        if (bitmapResult.IsFaulted)
        {
            return new Result<State>(bitmapResult.Error);
        }

        var (bitmapRecord, bitmap) = bitmapResult.Value;
        var clusterCount = volume.ClusterCount;
        var extents = new List<AttributeExtent>();
        var used = new NtfsClusterBitmap(clusterCount);
        var hasShadowCopies = false;
        NtfsFileRecord badClustersRecord = null;

        var mftBytes = volume.MftRecordCount * volume.RecordSize;
        var recordProgress = progress == null
            ? null
            : new Progress<long>(bytes => progress.Report(new FileSystemResizeProgress(stage, bytes, mftBytes)));
        await foreach (var recordResult in volume.EnumerateRecords(recordProgress, token))
        {
            if (recordResult.IsFaulted)
            {
                return new Result<State>(new Error(
                    $"{recordResult.Error.Message}. Run chkdsk /f on Windows to repair file system and try again"));
            }

            var record = recordResult.Value;
            var hibernationResult = await NtfsSafety.CheckHibernationFile(volume, record, token);
            if (hibernationResult.IsFaulted)
            {
                return new Result<State>(hibernationResult.Error);
            }

            hasShadowCopies |= HasFileName(record, ShadowCopyGuid);
            if (record.Number == NtfsSystemFile.BadClusters)
            {
                badClustersRecord = record;
            }

            foreach (var attribute in record.Attributes.Where(x => x.IsNonResident))
            {
                foreach (var run in attribute.Runs.Where(x => !x.IsSparse))
                {
                    var lcn = run.Lcn.Value;
                    if (lcn + run.Length > clusterCount)
                    {
                        return new Result<State>(new Error(
                            $"MFT record {record.Number} uses clusters {lcn}-{lcn + run.Length - 1} outside of file system with {clusterCount} clusters. Run chkdsk /f on Windows to repair file system and try again"));
                    }

                    for (var cluster = lcn; cluster < lcn + run.Length; cluster++)
                    {
                        if (used.IsUsed(cluster))
                        {
                            return new Result<State>(new Error(
                                $"Cluster {cluster} is used more than once, last by MFT record {record.Number}. Run chkdsk /f on Windows to repair file system and try again"));
                        }

                        if (!bitmap.IsUsed(cluster))
                        {
                            return new Result<State>(new Error(
                                $"Cluster {cluster} used by MFT record {record.Number} is marked free in cluster bitmap. Run chkdsk /f on Windows to repair file system and try again"));
                        }

                        used.Set(cluster, true);
                    }
                }

                extents.Add(new AttributeExtent(record.Number, attribute.Id, attribute.Type, attribute.Name,
                    attribute.IsCompressed, attribute.Runs));
            }
        }

        var badClusters = badClustersRecord?.GetAttribute(NtfsAttributeType.Data, "$Bad");
        // windows uses non-resident sparse $bad data covering all clusters, while some formatters like discutils
        // use empty resident $bad data, which is kept as is
        if (badClusters == null || (badClusters.IsNonResident && badClusters.StartVcn != 0) ||
            (!badClusters.IsNonResident && badClusters.ValueLength != 0) ||
            badClustersRecord.GetAttribute(NtfsAttributeType.AttributeList) != null)
        {
            return new Result<State>(new Error(
                "$BadClus has unsupported layout, only $Bad data in one record is supported"));
        }

        // padding bits after last cluster in cluster bitmap are kept as set or cleared
        var paddingBits = bitmap.Length - clusterCount;
        var paddingSet = paddingBits > 0 && Enumerable.Range(0, (int)Math.Min(paddingBits, 64))
            .All(i => bitmap.IsUsed(clusterCount + i));

        return new Result<State>(new State
        {
            Volume = volume,
            Bitmap = bitmap,
            BitmapRecord = bitmapRecord,
            BitmapData = bitmapRecord.GetAttribute(NtfsAttributeType.Data),
            BadClustersRecord = badClustersRecord,
            BadClusters = badClusters,
            Extents = extents,
            HasShadowCopies = hasShadowCopies,
            PaddingSet = paddingSet
        });
    }

    private static bool HasFileName(NtfsFileRecord record, string text)
    {
        foreach (var attribute in record.Attributes.Where(x =>
                     x.Type == NtfsAttributeType.FileName && !x.IsNonResident && x.ValueLength >= 0x42))
        {
            var value = record.GetResidentValue(attribute);
            var nameLength = value[0x40];
            if (0x42 + nameLength * 2 <= value.Length &&
                Encoding.Unicode.GetString(value.Slice(0x42, nameLength * 2))
                    .Contains(text, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Create plan for resizing file system to new total sectors excluding backup boot sector.
    /// </summary>
    private static async Task<Result<Plan>> CreatePlan(State state, long newTotalSectors, CancellationToken token)
    {
        var volume = state.Volume;
        var bootSector = volume.BootSector;
        var newClusters = newTotalSectors / bootSector.SectorsPerCluster;
        if (newClusters < 1 || newClusters > MaxClusters)
        {
            return new Result<Plan>(new Error(
                $"Invalid number of clusters {newClusters}, NTFS supports max {MaxClusters} clusters"));
        }

        var plan = new Plan
        {
            NewClusters = newClusters,
            NewTotalSectors = newTotalSectors,
            NewMftRuns = volume.MftRuns,
            NewMftMirrorRuns = volume.MftMirrorRuns
        };

        var oldClusters = volume.ClusterCount;
        var clusterSize = volume.ClusterSize;
        var bitmapBytes = ((newClusters + 7) / 8 + 7) & ~7L;
        var bitmapClusters = (bitmapBytes + clusterSize - 1) / clusterSize;
        var oldBitmapRuns = state.BitmapData.Runs;
        var oldBitmapClusters = oldBitmapRuns.Count == 0 ? 0 : oldBitmapRuns[^1].NextVcn;

        // allocation bitmap for new size, which is updated with clusters allocated and freed by resize
        var allocation = new NtfsClusterBitmap(state.Bitmap.Bytes.ToArray());
        allocation.Resize(bitmapBytes);
        for (var cluster = Math.Min(oldClusters, newClusters); cluster < allocation.Length; cluster++)
        {
            allocation.Set(cluster, false);
        }

        // resize cluster bitmap data
        List<NtfsRun> bitmapRuns;
        if (bitmapClusters <= oldBitmapClusters)
        {
            // clusters freed after new end of bitmap data
            foreach (var run in NtfsRunList.Slice(oldBitmapRuns, bitmapClusters, oldBitmapClusters - bitmapClusters)
                         .Where(x => !x.IsSparse))
            {
                ClearClusters(allocation, run.Lcn.Value, run.Length, newClusters);
            }

            bitmapRuns = NtfsRunList.Slice(oldBitmapRuns, 0, bitmapClusters);
        }
        else
        {
            var allocateResult = AllocateBitmapClusters(allocation, oldBitmapRuns, bitmapClusters - oldBitmapClusters,
                oldClusters, newClusters);
            if (allocateResult.IsFaulted)
            {
                return new Result<Plan>(allocateResult.Error);
            }

            bitmapRuns = allocateResult.Value;
        }

        if (state.BadClusters.Runs.Any(x => !x.IsSparse && x.NextVcn > newClusters))
        {
            return new Result<Plan>(new Error("File system has bad clusters after new end and can't be shrunk"));
        }

        // relocate clusters after new end to free clusters before new end
        var newRuns = new Dictionary<(long Record, ushort AttributeId), IReadOnlyList<NtfsRun>>
        {
            [(NtfsSystemFile.Bitmap, state.BitmapData.Id)] = bitmapRuns
        };
        if (newClusters < oldClusters)
        {
            var relocateResult = Relocate(state, allocation, newRuns, plan);
            if (relocateResult.IsFaulted)
            {
                return new Result<Plan>(relocateResult.Error);
            }
        }

        plan.NewBitmapRuns = newRuns[(NtfsSystemFile.Bitmap, state.BitmapData.Id)];

        // update run lists in records and check they fit
        foreach (var ((recordNumber, attributeId), runs) in newRuns)
        {
            var recordResult = await GetPlanRecord(volume, plan, recordNumber, token);
            if (recordResult.IsFaulted)
            {
                return new Result<Plan>(recordResult.Error);
            }

            var replaceResult = recordResult.Value.ReplaceRuns(attributeId, runs);
            if (replaceResult.IsFaulted)
            {
                return new Result<Plan>(new Error(
                    $"{replaceResult.Error.Message}. File system is too fragmented to resize to this size, defragment it or choose a larger size"));
            }
        }

        var bitmapRecord = (await GetPlanRecord(volume, plan, NtfsSystemFile.Bitmap, token)).Value;
        var bitmapSizeResult = bitmapRecord.SetSizes(state.BitmapData.Id, bitmapClusters * clusterSize,
            bitmapBytes, bitmapBytes);
        if (bitmapSizeResult.IsFaulted)
        {
            return new Result<Plan>(bitmapSizeResult.Error);
        }

        if (state.BadClusters.IsNonResident)
        {
            var badResult = await ResizeBadClusters(state, plan, token);
            if (badResult.IsFaulted)
            {
                return new Result<Plan>(badResult.Error);
            }
        }

        // padding bits after last cluster
        for (var cluster = newClusters; cluster < allocation.Length; cluster++)
        {
            allocation.Set(cluster, state.PaddingSet);
        }

        plan.NewBitmap = allocation.Bytes;
        return new Result<Plan>(plan);
    }

    /// <summary>
    /// Truncate or extend sparse $Bad data in $BadClus to new number of clusters.
    /// </summary>
    private static async Task<Result> ResizeBadClusters(State state, Plan plan, CancellationToken token)
    {
        var newClusters = plan.NewClusters;
        var badRuns = NtfsRunList.Slice(state.BadClusters.Runs, 0, newClusters);
        var badEnd = badRuns.Count == 0 ? 0 : badRuns[^1].NextVcn;
        if (badEnd < newClusters)
        {
            badRuns.Add(new NtfsRun(badEnd, newClusters - badEnd, null));
        }

        var recordResult = await GetPlanRecord(state.Volume, plan, NtfsSystemFile.BadClusters, token);
        if (recordResult.IsFaulted)
        {
            return new Result(recordResult.Error);
        }

        var record = recordResult.Value;
        var replaceResult = record.ReplaceRuns(state.BadClusters.Id, badRuns);
        if (replaceResult.IsFaulted)
        {
            return replaceResult;
        }

        var size = newClusters * state.Volume.ClusterSize;
        return record.SetSizes(state.BadClusters.Id, size, size, Math.Min(state.BadClusters.InitializedSize, size));
    }

    private static async Task<Result<NtfsFileRecord>> GetPlanRecord(NtfsVolume volume, Plan plan, long number,
        CancellationToken token)
    {
        if (plan.Records.TryGetValue(number, out var record))
        {
            return new Result<NtfsFileRecord>(record);
        }

        var recordResult = await volume.ReadRecord(number, token);
        if (recordResult.IsFaulted)
        {
            return recordResult;
        }

        plan.Records[number] = recordResult.Value;
        return recordResult;
    }

    private static void ClearClusters(NtfsClusterBitmap allocation, long lcn, long count, long newClusters)
    {
        var end = Math.Min(lcn + count, newClusters);
        for (var cluster = lcn; cluster < end; cluster++)
        {
            allocation.Set(cluster, false);
        }
    }

    /// <summary>
    /// Allocate clusters for larger cluster bitmap, preferably after last run of bitmap data, otherwise in clusters
    /// added by expanding file system or any free clusters.
    /// </summary>
    private static Result<List<NtfsRun>> AllocateBitmapClusters(NtfsClusterBitmap allocation,
        IReadOnlyList<NtfsRun> runs, long count, long oldClusters, long newClusters)
    {
        var newRuns = runs.ToList();
        var vcn = runs.Count == 0 ? 0 : runs[^1].NextVcn;
        var last = runs.LastOrDefault(x => !x.IsSparse);

        // extend last run, if clusters after it are free
        if (last.Length > 0)
        {
            var start = last.Lcn.Value + last.Length;
            long free = 0;
            while (free < count && start + free < newClusters && !allocation.IsUsed(start + free))
            {
                free++;
            }

            if (free > 0)
            {
                allocation.Set(start, free, true);
                newRuns.Add(new NtfsRun(vcn, free, start));
                vcn += free;
                count -= free;
            }
        }

        // allocate free clusters starting with clusters added by expanding file system
        foreach (var searchStart in new[] { Math.Min(oldClusters, newClusters), 0 })
        {
            for (var cluster = searchStart; cluster < newClusters && count > 0; cluster++)
            {
                if (allocation.IsUsed(cluster))
                {
                    continue;
                }

                allocation.Set(cluster, true);
                newRuns.Add(new NtfsRun(vcn, 1, cluster));
                vcn++;
                count--;
            }
        }

        return count > 0
            ? new Result<List<NtfsRun>>(new Error("Not enough free clusters for cluster bitmap"))
            : new Result<List<NtfsRun>>(NtfsRunList.Merge(newRuns));
    }

    /// <summary>
    /// Relocate clusters at and after new number of clusters to free clusters before it. Largest pieces are
    /// relocated first to best fitting free extents to limit fragmentation.
    /// </summary>
    private static Result Relocate(State state, NtfsClusterBitmap allocation,
        Dictionary<(long Record, ushort AttributeId), IReadOnlyList<NtfsRun>> newRuns, Plan plan)
    {
        var volume = state.Volume;
        var newClusters = plan.NewClusters;

        // pieces of runs after new end
        var pieces = new List<(AttributeExtent Extent, long Vcn, long Lcn, long Length)>();
        foreach (var extent in state.Extents)
        {
            if (extent.Record == NtfsSystemFile.BadClusters && extent.Type == NtfsAttributeType.Data &&
                extent.Name == "$Bad")
            {
                continue;
            }

            var runs = newRuns.TryGetValue((extent.Record, extent.AttributeId), out var replaced)
                ? replaced
                : extent.Runs;
            foreach (var run in runs.Where(x => !x.IsSparse && x.Lcn.Value + x.Length > newClusters))
            {
                if (extent.Record == NtfsSystemFile.Boot)
                {
                    return new Result(new Error("$Boot clusters can't be relocated"));
                }

                if (extent.IsCompressed)
                {
                    return new Result(new Error(
                        $"Compressed attribute in MFT record {extent.Record} uses clusters after new end, relocating compressed data isn't supported"));
                }

                var skip = Math.Max(0, newClusters - run.Lcn.Value);
                pieces.Add((extent, run.Vcn + skip, run.Lcn.Value + skip, run.Length - skip));
            }
        }

        if (pieces.Count == 0)
        {
            return new Result();
        }

        // free extents before new end ordered by length and start
        var free = new SortedSet<(long Length, long Start)>();
        foreach (var (start, length) in allocation.EnumerateFreeExtents(newClusters))
        {
            free.Add((length, start));
        }

        var mappings = new Dictionary<(long Record, ushort AttributeId), List<NtfsRun>>();
        foreach (var piece in pieces.OrderByDescending(x => x.Length))
        {
            var vcn = piece.Vcn;
            var lcn = piece.Lcn;
            var remaining = piece.Length;
            while (remaining > 0)
            {
                if (free.Count == 0)
                {
                    return new Result(new Error("Not enough free clusters to relocate clusters after new end"));
                }

                var fits = free.GetViewBetween((remaining, long.MinValue), (long.MaxValue, long.MaxValue));
                var extent = fits.Count > 0 ? fits.Min : free.Max;
                free.Remove(extent);
                var length = Math.Min(remaining, extent.Length);
                if (extent.Length > length)
                {
                    free.Add((extent.Length - length, extent.Start + length));
                }

                plan.Moves.Add((lcn, extent.Start, length));
                allocation.Set(extent.Start, length, true);

                var key = (piece.Extent.Record, piece.Extent.AttributeId);
                if (!mappings.TryGetValue(key, out var mapping))
                {
                    mappings[key] = mapping = [];
                }

                mapping.Add(new NtfsRun(vcn, length, extent.Start));
                vcn += length;
                lcn += length;
                remaining -= length;
            }
        }

        // apply relocations to run lists
        var extents = pieces.Select(x => x.Extent).Distinct()
            .ToDictionary(x => (x.Record, x.AttributeId));
        foreach (var (key, mapping) in mappings)
        {
            var runs = newRuns.TryGetValue(key, out var replaced) ? replaced : extents[key].Runs;
            newRuns[key] = ApplyMapping(runs, mapping);
        }

        // $mft and $mftmirr runs used to write records after relocation
        plan.NewMftRuns = MapRuns(volume.MftRuns, plan.Moves);
        plan.NewMftMirrorRuns = MapRuns(volume.MftMirrorRuns, plan.Moves);
        return new Result();
    }

    /// <summary>
    /// Replace vcn ranges in runs with relocated runs.
    /// </summary>
    private static List<NtfsRun> ApplyMapping(IReadOnlyList<NtfsRun> runs, List<NtfsRun> mapping)
    {
        var result = new List<NtfsRun>();
        var sortedMapping = mapping.OrderBy(x => x.Vcn).ToList();
        foreach (var run in runs)
        {
            var vcn = run.Vcn;
            foreach (var relocated in sortedMapping.Where(x => x.Vcn < run.NextVcn && x.NextVcn > run.Vcn))
            {
                if (relocated.Vcn > vcn)
                {
                    result.Add(new NtfsRun(vcn, relocated.Vcn - vcn, run.Lcn + (vcn - run.Vcn)));
                }

                result.Add(relocated);
                vcn = relocated.NextVcn;
            }

            if (vcn < run.NextVcn)
            {
                result.Add(new NtfsRun(vcn, run.NextVcn - vcn, run.Lcn + (vcn - run.Vcn)));
            }
        }

        return NtfsRunList.Merge(result);
    }

    /// <summary>
    /// Map runs through cluster moves, e.g. $MFT runs used for writing records after relocation.
    /// </summary>
    private static IReadOnlyList<NtfsRun> MapRuns(IReadOnlyList<NtfsRun> runs,
        List<(long Source, long Destination, long Count)> moves)
    {
        var mapping = new List<NtfsRun>();
        foreach (var run in runs.Where(x => !x.IsSparse))
        {
            foreach (var move in moves.Where(x =>
                         x.Source < run.Lcn.Value + run.Length && x.Source + x.Count > run.Lcn.Value))
            {
                var start = Math.Max(move.Source, run.Lcn.Value);
                var end = Math.Min(move.Source + move.Count, run.Lcn.Value + run.Length);
                mapping.Add(new NtfsRun(run.Vcn + (start - run.Lcn.Value), end - start,
                    move.Destination + (start - move.Source)));
            }
        }

        return mapping.Count == 0 ? runs : ApplyMapping(runs, mapping);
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

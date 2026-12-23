using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Planning resize: bad clusters file, cluster bitmap and backup boot sector.
/// </summary>
public static partial class NtfsResizer
{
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
}

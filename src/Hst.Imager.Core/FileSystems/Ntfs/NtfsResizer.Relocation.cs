using System;
using System.Collections.Generic;
using System.Linq;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Relocating clusters after new end and mapping run lists to relocated clusters.
/// </summary>
public static partial class NtfsResizer
{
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
}

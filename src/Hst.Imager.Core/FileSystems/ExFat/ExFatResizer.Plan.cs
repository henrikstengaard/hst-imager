using System;
using System.Collections.Generic;
using System.Linq;
using Hst.Core;
using Hst.Imager.Core.Extensions;

namespace Hst.Imager.Core.FileSystems.ExFat;

/// <summary>
/// Planning new layout, cluster relocations and allocation updates.
/// </summary>
public static partial class ExFatResizer
{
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
}

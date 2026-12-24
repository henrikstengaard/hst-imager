using System;
using System.Collections.Generic;
using Hst.Core;
using Hst.Imager.Core.Extensions;

namespace Hst.Imager.Core.FileSystems.Fat32;

/// <summary>
/// Planning new layout, cluster relocations and new file allocation table.
/// </summary>
public static partial class Fat32Resizer
{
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
}

using System.Linq;
using Hst.Imager.AvaloniaApp.Models;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// Build partition plan with changes of a partition layout to apply.
/// </summary>
public static class PartitionPlanBuilder
{
    /// <summary>
    /// Create plan with changes to apply. Formatting master boot record partition requiring a type change deletes
    /// and adds partition again at same position, as partition type can't be changed.
    /// </summary>
    public static PartitionPlan Create(PartitionLayout layout, string path) => new()
    {
        Path = path,
        TableType = layout.TableType,
        Initialize = layout.IsInitialize,
        KeepMasterBootRecord = layout.KeepMasterBootRecord,
        RdbBlockLo = layout.RdbBlockLo,
        RdbSize = layout.RdbSize,
        ResizeRdbSize = layout.IsRdbResized ? layout.UsableEnd : null,
        IsRdbShrunk = layout.IsRdbShrunk,
        DiskSize = layout.DiskSize,
        CylinderSize = layout.IsRdb ? layout.Alignment : layout.SectorSize,
        DeletePartitionNumbers = layout.DeletedPartitions
            .Concat(layout.Partitions.Where(x => x.RequiresTypeChange))
            .Where(x => x.Number.HasValue)
            .Select(x => x.Number!.Value)
            .ToList(),
        AddPartitions = layout.Partitions.Where(x => x.IsNew || x.RequiresTypeChange).Select(ToPlannedPartition)
            .ToList(),
        FormatPartitions = layout.Partitions.Where(x => x.IsExisting && x.FormatRequested && !x.RequiresTypeChange)
            .Select(ToPlannedPartition).ToList(),
        MovePartitions = (layout.PlanMoves().Value ?? [])
            .Select(x => new PlannedPartitionMove { Number = x.Number, StartOffset = x.StartOffset })
            .ToList(),
        ResizePartitions = layout.Partitions.Where(x => x is { IsResized: true, Number: not null })
            .Select(x => new PlannedPartitionResize
            {
                Number = x.Number!.Value,
                Size = x.Size,
                IsExpanded = x.IsExpanded
            }).ToList(),
        RenameVolumes = layout.Partitions.Where(x => x is { IsVolumeRenamed: true, Number: not null })
            .Select(x => new PlannedVolumeRename { Number = x.Number!.Value, Name = x.NewVolumeName })
            .ToList(),
        UpdatePartitions = layout.Partitions.Select(x => x.GetRdbUpdate()).OfType<PlannedPartitionUpdate>().ToList(),
        UpdateFileSystems = layout.FileSystems.Where(x => x.IsUpdated).Select(x => new PlannedFileSystemUpdate
        {
            Number = x.Number!.Value,
            DosType = x.IsDosTypeChanged ? x.DosType : null,
            Name = x.IsNameChanged ? x.Name : null,
            Path = x.IsDataReplaced ? x.Path : null,
            Version = x.IsVersionChanged ? (int?)x.VersionNumber : null,
            Revision = x.IsVersionChanged ? (int?)x.RevisionNumber : null
        }).ToList(),
        DeleteFileSystemNumbers = layout.FileSystems.GetToDelete().Select(x => x.Number!.Value).ToList(),
        AddFileSystems = layout.FileSystems.Where(x => x.IsNew).Select(x => new PlannedFileSystem
        {
            Path = x.Path,
            DosType = x.DosType,
            Name = x.Name,
            IsImport = x.IsFromMedia,
            CloneNumber = x.IsClone ? x.CloneNumber : null,
            Version = (int?)x.VersionNumber,
            Revision = (int?)x.RevisionNumber
        }).ToList()
    };

    private static PlannedPartition ToPlannedPartition(PartitionEntryViewModel partition) => new()
    {
        StartOffset = partition.Start,
        Size = partition.Size,
        FileSystem = partition.FileSystem,
        Label = partition.Label,
        DeviceName = partition.DeviceName,
        Bootable = partition.Bootable,
        IsPiStorm = partition.IsPiStorm,
        PartitionType = partition.IsNew && !partition.IsRdb ? partition.PartitionType : string.Empty,
        Format = partition.IsNew ? partition.IsFormattable : partition.FormatRequested,
        ClusterSize = partition.ShowClusterSize ? partition.ClusterSize : ClusterSizeOptions.Auto,
        RdbProperties = partition.RdbProperties ?? RdbPartitionProperties.Default
    };
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia.Media;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Imager.AvaloniaApp.Models;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.FileSystems;
using ReactiveUI;
using ReactiveUI.Reactive;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// Partition table of disk being partitioned. Disks can have multiple partition tables, which are edited as one,
/// like hybrid disks with a rigid disk block and a master boot record or PiStorm disks with rigid disk blocks in
/// master boot record or guid partition table partitions.
/// </summary>
public record DiskPartitionTable(PartitionLayout Layout, string Path)
{
    /// <summary>
    /// Master boot record or guid partition table partition partition table is in, e.g. PiStorm rigid disk block.
    /// Null for disk.
    /// </summary>
    public PartitionEntryViewModel? Container { get; init; }

    /// <summary>
    /// Layout of master boot record or guid partition table container partition is in.
    /// </summary>
    public PartitionLayout? ContainerLayout { get; init; }

    /// <summary>
    /// Rigid disk block read from container partition. Null for disk.
    /// </summary>
    public RigidDiskBlock? ContainerRigidDiskBlock { get; init; }

    /// <summary>
    /// Partition table is for the whole disk, not a part of it like a PiStorm disk.
    /// </summary>
    public bool IsDiskPath => Container == null;

    /// <summary>
    /// Start of partition table on disk.
    /// </summary>
    public long Offset => Container?.Start ?? 0;

    /// <summary>
    /// Partition table in a partition is edited, unless partition is deleted or formatted.
    /// </summary>
    public bool IsActive => Container == null ||
                            (ContainerLayout!.Partitions.Contains(Container) && !Container.FormatRequested &&
                             (Container.IsExisting || Container.IsPiStorm));

    /// <summary>
    /// Partition table is in a new PiStorm partition, which is added before partition table is applied.
    /// </summary>
    public bool IsInNewPartition => Container is { IsNew: true };

    /// <summary>
    /// Partition table type of container partition is in, e.g. master boot record. None for disk.
    /// </summary>
    public PartitionTableType ContainerTableType => ContainerLayout?.TableType ?? PartitionTableType.None;

    /// <summary>
    /// Name of partition partition table is in, e.g. Master Boot Record partition #2.
    /// </summary>
    public string ContainerName => Container == null
        ? string.Empty
        : Container.IsNew
            ? $"new {PartitionLayout.FormatTableTypeName(ContainerTableType)} PiStorm partition"
            : $"{PartitionLayout.FormatTableTypeName(ContainerTableType)} partition #{Container.Number}";
}

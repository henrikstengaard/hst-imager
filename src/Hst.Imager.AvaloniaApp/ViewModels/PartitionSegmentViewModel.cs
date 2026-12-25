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
/// Segment of partition layout, either a partition, unallocated space, area used by the partition table itself or area
/// reserved by another partition table, shown in visual and list view. Start and size are relative to partition
/// layout, disk start is offset by start of partition table on disk, e.g. master boot record partition with a PiStorm
/// rigid disk block.
/// </summary>
public class PartitionSegmentViewModel
{
    private readonly string? _shortName;

    public PartitionSegmentViewModel(PartitionLayout layout, long start, long size, PartitionEntryViewModel? partition,
        ReservedArea? reserved = null, string? unallocatedName = null, long offset = 0, int depth = 0,
        bool isPartitionTable = false)
    {
        Layout = layout;
        Start = start;
        Size = size;
        DiskStart = offset + start;
        Depth = depth;
        Partition = partition;
        IsReserved = partition == null && reserved != null;
        IsPartitionTable = partition == null && reserved == null && isPartitionTable;

        // reserved areas belong to another partition table
        var tableType = IsReserved ? reserved!.TableType : layout.TableType;
        TableType = PartitionTableNames.GetAbbreviation(tableType);
        TableColor = PartitionTableNames.GetColor(tableType);

        // start and end in sectors from start of disk, so partition tables in partitions like PiStorm rigid disk
        // blocks use same sectors as partition table of disk. rigid disk block segments also show start and end in
        // cylinders of rigid disk block
        StartText = (DiskStart / 512).ToString();
        EndText = ((DiskStart + size) / 512 - 1).ToString();
        if (layout.IsRdb && !IsReserved)
        {
            StartCylinderText = (start / layout.Alignment).ToString();
            EndCylinderText = ((start + size) / layout.Alignment - 1).ToString();
        }
        SizeText = MediaOptions.FormatBytes(size);

        // area used by partition table is shown in color of partition table with abbreviation used, when name
        // doesn't fit
        if (IsPartitionTable)
        {
            Name = unallocatedName ?? layout.TableTypeName;
            _shortName = TableType;
            Color = TableColor;
            return;
        }

        if (partition == null)
        {
            Name = reserved?.Name ?? unallocatedName ?? "Unallocated";
            Color = IsReserved ? "#6060FF" : "#8A8A8A";
            Status = IsReserved ? "Reserved" : string.Empty;
            StatusIcon = IsReserved ? "fa-lock" : string.Empty;
            return;
        }

        Number = partition.Number?.ToString() ?? string.Empty;
        Name = layout.IsRdb
            ? string.IsNullOrWhiteSpace(partition.Label) || !partition.CanEditLabel
                ? partition.DeviceName
                : $"{partition.DeviceName}: {partition.Label}"
            : partition.CanEditLabel && !(partition.CanRenameVolume && string.IsNullOrWhiteSpace(partition.Label))
                ? partition.Label
                : partition.IsPiStorm
                    ? "PiStorm"
                    : partition.IsNew
                        ? "New partition"
                        : $"Partition #{partition.Number}";
        FileSystem = partition.FileSystemDisplay;
        Color = PartitionFileSystems.GetColor(partition.IsNew || (partition.FormatRequested && !partition.IsRdb)
            ? partition.FileSystem
            : partition.ExistingFileSystem);
        UsedText = partition.UsedSize.HasValue && !partition.FormatRequested
            ? MediaOptions.FormatBytes(partition.UsedSize.Value)
            : string.Empty;
        Flags = partition.Bootable ? layout.IsRdb ? "bootable" : "active" : string.Empty;
        (Status, StatusIcon) = partition switch
        {
            { IsCut: true } => ("Cut", "fa-scissors"),
            { IsNew: true } => ("New", "fa-circle-plus"),
            { FormatRequested: true } => ("Format", "fa-broom"),
            { IsMoved: true } => (partition.IsResized
                ? partition.IsExpanded ? "Move, expand" : "Move, shrink"
                : "Move", "fa-right-left"),
            { IsResized: true } => (partition.IsExpanded ? "Expand" : "Shrink", "fa-arrows-left-right-to-line"),
            { IsVolumeRenamed: true } => ("Rename", "fa-tag"),
            _ => (string.Empty, string.Empty)
        };
    }

    /// <summary>
    /// Partition layout segment belongs to.
    /// </summary>
    public PartitionLayout Layout { get; }

    public PartitionEntryViewModel? Partition { get; }
    public bool IsReserved { get; }

    /// <summary>
    /// Area used by partition table itself before usable area, e.g. sectors of master boot record, guid partition
    /// table or cylinders of rigid disk block, and backup guid partition table at end of disk.
    /// </summary>
    public bool IsPartitionTable { get; }

    /// <summary>
    /// Layout of partition table nested in partition, e.g. master boot record partition with a PiStorm rigid disk
    /// block.
    /// </summary>
    public PartitionLayout? NestedLayout { get; set; }

    /// <summary>
    /// Partition contains another partition table shown nested in it.
    /// </summary>
    public bool IsContainer => NestedLayout != null;

    /// <summary>
    /// Nesting depth, 1 for segments of a partition table in a partition.
    /// </summary>
    public int Depth { get; }

    public bool IsNested => Depth > 0;

    public long DiskStart { get; }
    public long DiskEnd => DiskStart + Size;

    /// <summary>
    /// Partition table segment belongs to: MBR, GPT or RDB.
    /// </summary>
    public string TableType { get; }

    /// <summary>
    /// Color of partition table segment belongs to.
    /// </summary>
    public string TableColor { get; }
    public IBrush TableColorBrush => new SolidColorBrush(Avalonia.Media.Color.Parse(TableColor));
    /// <summary>
    /// Partition table is shown for partitions, unallocated space, reserved areas and partition tables, when segment
    /// belongs to a partition table.
    /// </summary>
    public bool HasTableType => !string.IsNullOrEmpty(TableType);
    public bool IsUnallocated => Partition == null && !IsReserved && !IsPartitionTable;
    public long Start { get; }
    public long Size { get; }
    public long End => Start + Size;
    public string Number { get; } = string.Empty;
    public string Name { get; }

    /// <summary>
    /// Name shown in visual view, when name doesn't fit.
    /// </summary>
    public string ShortName => string.IsNullOrEmpty(_shortName) ? Name : _shortName;

    public string FileSystem { get; } = string.Empty;
    public string Color { get; }
    public IBrush ColorBrush => new SolidColorBrush(Avalonia.Media.Color.Parse(Color));
    public string SizeText { get; }
    public string UsedText { get; } = string.Empty;
    public string StartText { get; }
    public string EndText { get; }
    public string StartCylinderText { get; } = string.Empty;
    public string EndCylinderText { get; } = string.Empty;
    public string Flags { get; } = string.Empty;
    public string Status { get; } = string.Empty;

    /// <summary>
    /// Icon shown next to name for status, e.g. new or formatted partition.
    /// </summary>
    public string StatusIcon { get; } = string.Empty;

    public bool HasStatus => !string.IsNullOrEmpty(StatusIcon);

    /// <summary>
    /// Tooltip for pasting cut partition in unallocated space, which shows why it can't be pasted.
    /// </summary>
    public static string GetPasteHint(PartitionEntryViewModel partition, PartitionSegmentViewModel segment) =>
        segment.Layout.CanMoveTo(partition, segment)
            ? "Paste cut partition, which moves it to this unallocated space"
            : !segment.Layout.Partitions.Contains(partition)
                ? "Partition can only be moved within its own partition table"
                : $"Unallocated space of {MediaOptions.FormatBytes(partition.Size)} is required to move cut partition";
}

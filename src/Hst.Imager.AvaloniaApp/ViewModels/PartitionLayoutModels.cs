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
/// Placement of partition added to unallocated space.
/// </summary>
public enum AddPartitionPlacement
{
    /// <summary>
    /// First third of unallocated space.
    /// </summary>
    Start,

    /// <summary>
    /// All of unallocated space.
    /// </summary>
    All,

    /// <summary>
    /// Last third of unallocated space.
    /// </summary>
    End
}

/// <summary>
/// Request to add partition to unallocated space segment with placement.
/// </summary>
public record AddPartitionRequest(PartitionSegmentViewModel Segment, AddPartitionPlacement Placement);

/// <summary>
/// Editable state of partition.
/// </summary>
public record PartitionEntryState(long Start, long Size, string FileSystem, string PartitionType,
    bool IsCustomPartitionType, string Label, string DeviceName, bool Bootable, bool FormatRequested,
    RdbPropertiesText Rdb, int ClusterSize);

/// <summary>
/// Rigid disk block partition properties as entered in partition dialog, which are parsed and validated.
/// Max transfer and mask are hex, e.g. 0x1FE00, or integer values.
/// </summary>
public record RdbPropertiesText(string Buffers, string MaxTransfer, string Mask, string BootPriority, bool NoMount,
    string Reserved, string PreAlloc, int FileSystemBlockSize)
{
    public static RdbPropertiesText From(RdbPartitionProperties properties) => new(
        properties.Buffers.ToString(), $"0x{properties.MaxTransfer:X}", $"0x{properties.Mask:X}",
        properties.BootPriority.ToString(), properties.NoMount, properties.Reserved.ToString(),
        properties.PreAlloc.ToString(), properties.FileSystemBlockSize);

    public RdbPartitionProperties? Parse() => Validate() == null
        ? new RdbPartitionProperties(ParseUInt(Buffers)!.Value, ParseUInt(MaxTransfer)!.Value, ParseUInt(Mask)!.Value,
            int.Parse(BootPriority.Trim()), NoMount, ParseUInt(Reserved)!.Value, ParseUInt(PreAlloc)!.Value,
            FileSystemBlockSize)
        : null;

    /// <summary>
    /// Validate properties and return error for first invalid property or null, if they are valid.
    /// </summary>
    public string? Validate()
    {
        if (ParseUInt(Buffers) is not > 0)
            return "Buffers must be a number larger than 0";
        if (ParseUInt(MaxTransfer) is not > 0)
            return "Max transfer must be a hex value, e.g. 0x1FE00, or a number larger than 0";
        if (ParseUInt(Mask) is not > 0)
            return "Mask must be a hex value, e.g. 0x7FFFFFFE, or a number larger than 0";
        if (!int.TryParse(BootPriority.Trim(), out var bootPriority) || bootPriority is < -128 or > 127)
            return "Boot priority must be a number between -128 and 127";
        if (ParseUInt(Reserved) == null)
            return "Reserved blocks must be a number";
        if (ParseUInt(PreAlloc) == null)
            return "Pre alloc blocks must be a number";
        if (FileSystemBlockSize < 512 || FileSystemBlockSize % 512 != 0)
            return "File system block size must be dividable by 512";
        return null;
    }

    /// <summary>
    /// Parse hex value prefixed with 0x or $ or integer value.
    /// </summary>
    private static uint? ParseUInt(string value)
    {
        value = value.Trim();
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) || value.StartsWith('$'))
            return uint.TryParse(value[(value[0] == '$' ? 1 : 2)..], NumberStyles.HexNumber,
                null, out var hex)
                ? hex
                : null;
        return uint.TryParse(value, out var integer) ? integer : null;
    }
}

/// <summary>
/// Area reserved by another partition table, e.g. master boot record partitions in a hybrid disk.
/// </summary>
public record ReservedArea(long Start, long Size, string Name, PartitionTableType TableType);

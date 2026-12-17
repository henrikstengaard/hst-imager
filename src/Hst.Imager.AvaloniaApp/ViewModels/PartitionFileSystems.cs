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
/// File systems available for partitions in partition tables.
/// </summary>
public static class PartitionFileSystems
{
    /// <summary>
    /// File system value for new master boot record and guid partitions, which are added without being formatted.
    /// </summary>
    public const string None = "none";

    public static readonly List<SelectOption> BasicOptions =
    [
        new() { Title = "FAT32", Value = "fat32" },
        new() { Title = "exFAT", Value = "exfat" },
        new() { Title = "NTFS", Value = "ntfs" }
    ];

    /// <summary>
    /// File systems for new master boot record and guid partitions, which can also be added without formatting.
    /// </summary>
    public static readonly List<SelectOption> NewBasicOptions =
        [..BasicOptions, new() { Title = "None (not formatted)", Value = None }];

    public static readonly List<SelectOption> RdbOptions =
    [
        new() { Title = "PDS\\3 (direct scsi)", Value = "pds3" },
        new() { Title = "PFS\\3", Value = "pfs3" },
        new() { Title = "DOS\\3", Value = "dos3" },
        new() { Title = "DOS\\7 (long filename)", Value = "dos7" },
        new() { Title = "SFS\\0 (Smart File System)", Value = "sfs0" }
    ];

    public static List<SelectOption> GetOptions(PartitionTableType tableType, bool isNew) =>
        tableType == PartitionTableType.RigidDiskBlock ? RdbOptions : isNew ? NewBasicOptions : BasicOptions;

    public static string GetTitle(string fileSystem) => fileSystem switch
    {
        "fat32" => "FAT32",
        "exfat" => "exFAT",
        "ntfs" => "NTFS",
        None => "Not formatted",
        _ => FormatDosType(fileSystem)
    };

    /// <summary>
    /// Format dos type with backslash before its number, e.g. PFS\3 for pfs3. Other values are returned as is.
    /// </summary>
    public static string FormatDosType(string dosType) =>
        dosType.Length == 4 && char.IsDigit(dosType[3])
            ? $"{dosType[..3].ToUpperInvariant()}\\{dosType[3]}"
            : dosType;

    public static bool IsPfs3(string fileSystem) => fileSystem is "pfs3" or "pds3";

    /// <summary>
    /// Bios type of master boot record partition added with file system, FAT32 LBA (0xc) or NTFS/exFAT (0x7).
    /// </summary>
    public static int GetMbrBiosType(string fileSystem) => fileSystem == "fat32" ? 0xc : 0x7;

    /// <summary>
    /// Fast file system is used by dos types DOS\0 to DOS\7.
    /// </summary>
    public static bool IsFastFileSystem(string fileSystem) =>
        fileSystem.Length == 4 && fileSystem.StartsWith("dos", StringComparison.OrdinalIgnoreCase) &&
        fileSystem[3] is >= '0' and <= '7';

    /// <summary>
    /// Smart file system is used by dos type SFS\0. SFS\2 with large file support is not supported.
    /// </summary>
    public static bool IsSmartFileSystem(string fileSystem) =>
        string.Equals(fileSystem, "sfs0", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Rigid disk block partitions can be formatted with fast file system, pfs3 and smart file system.
    /// </summary>
    public static bool IsRdbFormattable(string fileSystem) =>
        IsPfs3(fileSystem.ToLowerInvariant()) || IsFastFileSystem(fileSystem) || IsSmartFileSystem(fileSystem);

    /// <summary>
    /// Get color for file system similar to colors used by gparted.
    /// </summary>
    public static string GetColor(string fileSystem)
    {
        var normalized = fileSystem.Replace("\\", string.Empty).ToLowerInvariant();
        if (normalized.Contains("fat32") || normalized.Contains("fat16") || normalized.Contains("fat12"))
            return "#18D918";
        if (normalized.Contains("exfat"))
            return "#2E8B57";
        if (normalized.Contains("ntfs"))
            return "#42E5AC";
        if (normalized.Contains("pds3"))
            return "#D98C1A";
        if (normalized.Contains("pfs3"))
            return "#F0A830";
        if (normalized.Contains("dos7"))
            return "#9B6BD6";
        if (normalized.Contains("dos"))
            return "#C77DD9";
        if (normalized.Contains("sfs"))
            return "#D9C21A";
        return "#7A8FA6";
    }
}

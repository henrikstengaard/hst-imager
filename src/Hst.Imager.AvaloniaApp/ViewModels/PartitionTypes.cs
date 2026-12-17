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
/// Common partition types of new partitions, which can be selected or entered manually.
/// </summary>
public static class PartitionTypes
{
    public const int PiStormBiosType = 0x76;

    /// <summary>
    /// Partition type guid of PiStorm guid partition containing a rigid disk block.
    /// </summary>
    public static readonly string PiStormGuidType = Core.Constants.GuidPartitionTypes.PiStormRdb.ToString("D");

    private static readonly string[] Fat32 = ["fat32"];
    private static readonly string[] BasicData = ["fat32", "exfat", "ntfs"];

    public static readonly List<PartitionTypeOption> MbrOptions =
    [
        new() { Title = "FAT32 LBA (0x0C)", Value = "0x0c", FileSystems = Fat32 },
        new() { Title = "FAT32 CHS (0x0B)", Value = "0x0b", FileSystems = Fat32 },
        new() { Title = "NTFS / exFAT (0x07)", Value = "0x07", FileSystems = ["ntfs", "exfat"] },
        new() { Title = "FAT16 LBA (0x0E)", Value = "0x0e" },
        new() { Title = "FAT16 (0x06)", Value = "0x06" },
        new() { Title = "EFI System (0xEF)", Value = "0xef", FileSystems = Fat32 },
        new() { Title = "Linux (0x83)", Value = "0x83" },
        new() { Title = "Linux swap (0x82)", Value = "0x82" },
        new() { Title = "Linux LVM (0x8E)", Value = "0x8e" },
        new() { Title = "PiStorm Rigid Disk Block (0x76)", Value = "0x76" },
        new() { Title = "Non-file system data (0xDA)", Value = "0xda" },
        new() { Title = "Enter bios type manually", Value = PartitionTypeOption.CustomValue }
    ];

    public static readonly List<PartitionTypeOption> GptOptions =
    [
        new() { Title = "Microsoft basic data", Value = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7", FileSystems = BasicData },
        new() { Title = "EFI System", Value = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b", FileSystems = Fat32 },
        new() { Title = "Microsoft reserved", Value = "e3c9e316-0b5c-4db8-817d-f92df00215ae" },
        new() { Title = "Windows recovery", Value = "de94bba4-06d1-4d40-a16a-bfd50179d6ac", FileSystems = ["ntfs"] },
        new() { Title = "Linux file system", Value = "0fc63daf-8483-4772-8e79-3d69d8477de4" },
        new() { Title = "Linux root (x86-64)", Value = "4f68bce3-e8cd-4db1-96e7-fbcaf984b709" },
        new() { Title = "Linux swap", Value = "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f" },
        new() { Title = "Linux LVM", Value = "e6d6d379-f507-44c2-a23c-238f2a3df928" },
        new() { Title = "Apple HFS+", Value = "48465300-0000-11aa-aa11-00306543ecac" },
        new() { Title = "Apple APFS", Value = "7c3457ef-0000-11aa-aa11-00306543ecac" },
        new() { Title = "PiStorm Rigid Disk Block", Value = PiStormGuidType },
        new() { Title = "Enter partition type guid manually", Value = PartitionTypeOption.CustomValue }
    ];

    public static readonly List<PartitionTypeOption> RdbOptions =
    [
        new() { Title = "PDS\\3 (pfs3aio direct scsi)", Value = "PDS3" },
        new() { Title = "PFS\\3 (pfs3aio)", Value = "PFS3" },
        new() { Title = "DOS\\3 (FFS international)", Value = "DOS3" },
        new() { Title = "DOS\\7 (FFS long filenames)", Value = "DOS7" },
        new() { Title = "DOS\\0 (OFS)", Value = "DOS0" },
        new() { Title = "DOS\\1 (FFS)", Value = "DOS1" },
        new() { Title = "DOS\\2 (OFS international)", Value = "DOS2" },
        new() { Title = "DOS\\4 (OFS dircache)", Value = "DOS4" },
        new() { Title = "DOS\\5 (FFS dircache)", Value = "DOS5" },
        new() { Title = "DOS\\6 (OFS long filenames)", Value = "DOS6" },
        new() { Title = "SFS\\0 (SmartFileSystem)", Value = "SFS0" },
        new() { Title = "SFS\\2 (SmartFileSystem large files, not formatted)", Value = "SFS2" },
        new() { Title = "Enter DOS type manually", Value = PartitionTypeOption.CustomValue }
    ];

    public static List<PartitionTypeOption> GetOptions(PartitionTableType tableType) => tableType switch
    {
        PartitionTableType.MasterBootRecord => MbrOptions,
        PartitionTableType.GuidPartitionTable => GptOptions,
        PartitionTableType.RigidDiskBlock => RdbOptions,
        _ => []
    };

    /// <summary>
    /// Default partition type of new partition with file system, e.g. FAT32 LBA (0x0C) for FAT32 in master boot
    /// record.
    /// </summary>
    public static string GetDefault(PartitionTableType tableType, string fileSystem) => tableType switch
    {
        PartitionTableType.MasterBootRecord => $"0x{PartitionFileSystems.GetMbrBiosType(fileSystem):x2}",
        PartitionTableType.GuidPartitionTable => GptOptions[0].Value,
        _ => fileSystem.ToUpperInvariant()
    };

    /// <summary>
    /// Partition type is a PiStorm partition containing a rigid disk block, which is bios type 0x76 in master boot
    /// record and partition type guid 3F82EEBC-87C9-4097-8165-89D6540557C0 in guid partition table.
    /// </summary>
    public static bool IsPiStorm(PartitionTableType tableType, string? value) => tableType switch
    {
        PartitionTableType.MasterBootRecord => TryParseBiosType(value ?? string.Empty, out var biosType) &&
                                               biosType == PiStormBiosType,
        PartitionTableType.GuidPartitionTable => Guid.TryParse(value, out var guid) &&
                                                 guid == Core.Constants.GuidPartitionTypes.PiStormRdb,
        _ => false
    };

    /// <summary>
    /// Part of master boot record or guid partition table is a PiStorm partition containing a rigid disk block.
    /// Bios type of master boot record parts is decimal, e.g. 118 for 0x76.
    /// </summary>
    public static bool IsPiStorm(PartitionTableType tableType, PartInfo part) =>
        part.PartType == PartType.Partition && tableType switch
        {
            PartitionTableType.MasterBootRecord => part.BiosType == PiStormBiosType.ToString(CultureInfo.InvariantCulture),
            PartitionTableType.GuidPartitionTable => IsPiStorm(tableType, part.GuidType),
            _ => false
        };

    /// <summary>
    /// Parse bios type in hex with or without 0x prefix, e.g. 0x0c, 0c or c.
    /// </summary>
    public static bool TryParseBiosType(string value, out int biosType)
    {
        biosType = 0;
        var hex = value.Trim();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            hex = hex[2..];
        return hex.Length is > 0 and <= 2 && int.TryParse(hex, NumberStyles.HexNumber,
            CultureInfo.InvariantCulture, out biosType);
    }

    /// <summary>
    /// Normalize partition type to format used by partition commands, e.g. 0x0c for bios type, guid in lowercase
    /// and dos type in uppercase without backslash.
    /// </summary>
    public static string Normalize(PartitionTableType tableType, string value) => tableType switch
    {
        PartitionTableType.MasterBootRecord when TryParseBiosType(value, out var biosType) => $"0x{biosType:x2}",
        PartitionTableType.GuidPartitionTable when Guid.TryParse(value, out var guid) => guid.ToString("D"),
        PartitionTableType.RigidDiskBlock => RdbFileSystemEntry.NormalizeDosType(value),
        _ => value.Trim()
    };

    /// <summary>
    /// Validate partition type of new partition. Returns error or null, if partition type is valid.
    /// </summary>
    public static string? Validate(PartitionTableType tableType, string value) => tableType switch
    {
        PartitionTableType.MasterBootRecord when string.IsNullOrWhiteSpace(value) =>
            "Bios type is required, e.g. 0x0C",
        PartitionTableType.GuidPartitionTable when string.IsNullOrWhiteSpace(value) =>
            "Partition type guid is required, e.g. ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
        PartitionTableType.RigidDiskBlock when string.IsNullOrWhiteSpace(value) =>
            "DOS type is required, e.g. PDS3 or DOS3",
        PartitionTableType.MasterBootRecord => !TryParseBiosType(value, out var biosType) || biosType == 0
            ? $"Bios type '{value}' must be a hex value between 0x01 and 0xFF, e.g. 0x0C"
            : biosType is 0x05 or 0x0f
                ? $"Bios type '{value}' is an extended partition, which isn't supported"
                : null,
        PartitionTableType.GuidPartitionTable => Guid.TryParse(value, out var guid) && guid != Guid.Empty
            ? null
            : $"Partition type '{value}' must be a guid, e.g. ebd0a0a2-b9e5-4433-87c0-68b6b72699c7",
        PartitionTableType.RigidDiskBlock => RdbFileSystemEntry.NormalizeDosType(value).Length == 4
            ? null
            : $"DOS type '{value}' must be 4 characters, e.g. PDS3 or DOS3",
        _ => null
    };

    /// <summary>
    /// Format partition type for pending operations, e.g. FAT32 LBA (0x0C), Microsoft basic data (guid) or the
    /// partition type itself, if it's not a common partition type.
    /// </summary>
    public static string GetTitle(PartitionTableType tableType, string value)
    {
        var option = GetOptions(tableType).FirstOrDefault(x =>
            !x.IsCustom && string.Equals(x.Value, value, StringComparison.OrdinalIgnoreCase));
        return tableType switch
        {
            PartitionTableType.GuidPartitionTable => option == null ? value : $"{option.Title} ({value})",
            PartitionTableType.RigidDiskBlock => PartitionFileSystems.FormatDosType(value),
            _ => option?.Title ?? value
        };
    }
}

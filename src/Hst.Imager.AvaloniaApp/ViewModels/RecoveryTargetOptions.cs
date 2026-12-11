using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RecoveryCommands;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// Targets for recovery operations with path to disk, partition table or partition as value.
/// </summary>
public static class RecoveryTargetOptions
{
    private static readonly long[] AdfSizes = [901120, 1802240];

    /// <summary>
    /// Master boot record partition types for FAT32, NTFS, exFAT and ext2/3/4, which are listed even if file system
    /// can't be detected, e.g. when boot sector or superblock is damaged.
    /// </summary>
    private static readonly Dictionary<string, string> BiosTypeFileSystems = new()
    {
        { "7", "NTFS or exFAT" },
        { "11", "FAT32" },
        { "12", "FAT32" },
        { "131", "ext2/3/4" }
    };

    /// <summary>
    /// Get partition tables, which can be scanned and repaired: disk with auto detected partition tables, partition
    /// tables present and PiStorm Rigid Disk Blocks in partitions. Rigid Disk Block is always included, so a damaged
    /// Rigid Disk Block, which isn't detected, can be scanned and repaired.
    /// </summary>
    public static List<SelectOption> GetPartitionTableOptions(MediaInfo media)
    {
        if (IsAdf(media))
        {
            return [];
        }

        var separator = GetSeparator(media.Path);
        var diskInfo = media.DiskInfo;
        var options = new List<SelectOption>
        {
            new() { Title = $"All partition tables, detect ({MediaOptions.FormatBytes(media.DiskSize)})", Value = media.Path }
        };

        if (diskInfo?.GptPartitionTablePart != null)
        {
            options.Add(new SelectOption
            {
                Title = $"Guid Partition Table ({diskInfo.GptPartitionTablePart.Parts?.Count(x => x.PartType == PartType.Partition) ?? 0} partitions)",
                Value = string.Concat(media.Path, separator, "gpt")
            });
        }

        if (diskInfo?.MbrPartitionTablePart != null)
        {
            options.Add(new SelectOption
            {
                Title = $"Master Boot Record ({diskInfo.MbrPartitionTablePart.Parts?.Count(x => x.PartType == PartType.Partition) ?? 0} partitions)",
                Value = string.Concat(media.Path, separator, "mbr")
            });
        }

        options.Add(new SelectOption
        {
            Title = diskInfo?.RdbPartitionTablePart != null
                ? $"Rigid Disk Block ({diskInfo.RigidDiskBlock?.PartitionBlocks.Count() ?? 0} partitions)"
                : "Rigid Disk Block (not detected)",
            Value = string.Concat(media.Path, separator, "rdb")
        });

        AddPiStormRdbOptions(options, media.Path, separator, "gpt", "Guid Partition Table",
            diskInfo?.GptPartitionTablePart);
        AddPiStormRdbOptions(options, media.Path, separator, "mbr", "Master Boot Record",
            diskInfo?.MbrPartitionTablePart);

        return options;
    }

    /// <summary>
    /// Get partitions with Amiga file systems FFS, PFS3 and SFS in Rigid Disk Block and PiStorm Rigid Disk Blocks
    /// and partitions with FAT32, NTFS, exFAT and ext2/3/4 file systems in Guid Partition Table and Master Boot Record,
    /// which can be scanned, repaired and salvaged, or adf image file.
    /// </summary>
    public static List<SelectOption> GetFileSystemOptions(MediaInfo media, IEnumerable<DiskPartitionTable> tables)
    {
        if (IsAdf(media))
        {
            return
            [
                new SelectOption { Title = "Adf image file (Fast File System)", Value = media.Path }
            ];
        }

        var separator = GetSeparator(media.Path);
        return GetPartitionOptions(media.DiskInfo?.RigidDiskBlock, media.Path, separator, "Partition")
            .Concat(tables.Where(x => !x.IsDiskPath).SelectMany(x => GetPartitionOptions(x.ContainerRigidDiskBlock,
                x.Path, separator, $"PiStorm in {x.ContainerName}, partition")))
            .Concat(GetPartitionFileSystemOptions(media.DiskInfo?.GptPartitionTablePart, media.Path, separator,
                "gpt", "Guid Partition Table"))
            .Concat(media.DiskInfo?.GptPartitionTablePart == null
                ? GetPartitionFileSystemOptions(media.DiskInfo?.MbrPartitionTablePart, media.Path, separator, "mbr",
                    "Master Boot Record")
                : [])
            .ToList();
    }

    /// <summary>
    /// Get partitions with FAT32, NTFS, exFAT and ext2/3/4 file systems in Guid Partition Table or Master Boot Record.
    /// Master Boot Record partitions with a FAT32, NTFS, exFAT or Linux partition type are also listed, if file system
    /// isn't detected. Path uses partition number, e.g. "disk.img\mbr\1".
    /// </summary>
    private static IEnumerable<SelectOption> GetPartitionFileSystemOptions(PartitionTablePart? partitionTablePart,
        string path, string separator, string name, string title) =>
        (partitionTablePart?.Parts ?? [])
            .Where(x => x.PartType == PartType.Partition && x.PartitionNumber.HasValue && !IsPiStormRdb(x))
            .Select(x => (Part: x, FileSystem: GetPartitionFileSystem(x, name)))
            .Where(x => x.FileSystem != null)
            .Select(x => new SelectOption
            {
                Title = $"{title} partition #{x.Part.PartitionNumber}: {x.FileSystem} ({MediaOptions.FormatBytes(x.Part.Size)})",
                Value = string.Concat(path, separator, name, separator, x.Part.PartitionNumber)
            });

    /// <summary>
    /// Get supported file system of partition, e.g. "FAT32", "NTFS", "exFAT" or "ext4". File system is taken from Master Boot
    /// Record partition type, if file system isn't detected. Returns null, if file system isn't supported.
    /// </summary>
    private static string? GetPartitionFileSystem(PartInfo part, string name)
    {
        if (RecoveryFileSystems.IsSupportedPartitionFileSystem(part.FileSystem))
        {
            return part.FileSystem.ToUpperInvariant() switch
            {
                "EXFAT" => "exFAT",
                "EXT2" or "EXT3" or "EXT4" => part.FileSystem.ToLowerInvariant(),
                _ => part.FileSystem.ToUpperInvariant()
            };
        }

        return name == "mbr" && string.IsNullOrEmpty(part.FileSystem) && part.BiosType != null &&
               BiosTypeFileSystems.TryGetValue(part.BiosType, out var fileSystem)
            ? fileSystem
            : null;
    }

    /// <summary>
    /// Target path is a FAT32, NTFS, exFAT or ext2/3/4 partition in Guid Partition Table or Master Boot Record, which is
    /// salvaged without UAE metadata.
    /// </summary>
    public static bool IsPartitionFileSystemPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var components = path.Split('\\', '/');
        return components.Length >= 2 && int.TryParse(components[^1], out _) &&
               components[^2].ToLowerInvariant() is "mbr" or "gpt";
    }

    private static IEnumerable<SelectOption> GetPartitionOptions(RigidDiskBlock? rigidDiskBlock, string path,
        string separator, string title) =>
        (rigidDiskBlock?.PartitionBlocks ?? [])
            .Select((partitionBlock, index) => (PartitionBlock: partitionBlock, Number: index + 1))
            .Where(x => RecoveryFileSystems.IsSupported(x.PartitionBlock.DosTypeFormatted))
            .Select(x => new SelectOption
            {
                Title = $"{title} #{x.Number}: {x.PartitionBlock.DriveName}, {x.PartitionBlock.DosTypeFormatted} ({MediaOptions.FormatBytes(GetPartitionSize(x.PartitionBlock))})",
                Value = string.Concat(path, separator, "rdb", separator, x.Number)
            });

    private static void AddPiStormRdbOptions(List<SelectOption> options, string path, string separator,
        string name, string title, PartitionTablePart? partitionTablePart)
    {
        foreach (var part in (partitionTablePart?.Parts ?? []).Where(IsPiStormRdb))
        {
            options.Add(new SelectOption
            {
                Title = $"PiStorm Rigid Disk Block in {title} partition #{part.PartitionNumber} ({MediaOptions.FormatBytes(part.Size)})",
                Value = string.Concat(path, separator, name, separator, part.PartitionNumber, separator, "rdb")
            });
        }
    }

    private static bool IsPiStormRdb(PartInfo part) =>
        part.PartType == PartType.Partition &&
        (string.Equals(part.PartitionType, Core.Constants.FileSystemNames.PiStormRdb, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(part.GuidType, Core.Constants.GuidPartitionTypes.PiStormRdb.ToString(),
             StringComparison.OrdinalIgnoreCase));

    private static long GetPartitionSize(PartitionBlock partitionBlock) =>
        (long)(partitionBlock.HighCyl - partitionBlock.LowCyl + 1) * partitionBlock.Surfaces *
        partitionBlock.BlocksPerTrack * 512;

    public static bool IsAdf(MediaInfo media) =>
        Path.GetExtension(media.Path).Equals(".adf", StringComparison.OrdinalIgnoreCase) ||
        (AdfSizes.Contains(media.DiskSize) && media.DiskInfo?.RdbPartitionTablePart == null &&
         media.DiskInfo?.MbrPartitionTablePart == null && media.DiskInfo?.GptPartitionTablePart == null);

    private static string GetSeparator(string path) => path.StartsWith('/') ? "/" : "\\";
}

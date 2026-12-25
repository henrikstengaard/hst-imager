using System;
using System.Collections.Generic;
using System.Linq;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Imager.AvaloniaApp.Models;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.FileSystems.VolumeNames;
using ReactiveUI;
using ReactiveUI.Reactive;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// Create partition layouts for new partition tables and from partition tables read from disk.
/// </summary>
public partial class PartitionLayout
{
    public static PartitionLayout CreateEmpty(long diskSize, bool isBlank = false) =>
        new(PartitionTableType.None, diskSize, 0, diskSize, MiB, 0, false) { IsBlank = isBlank };

    /// <summary>
    /// Create layout for a new initialized partition table without partitions.
    /// </summary>
    public static PartitionLayout CreateNew(PartitionTableType tableType, long diskSize) =>
        tableType == PartitionTableType.RigidDiskBlock
            ? CreateNewRdb(diskSize, 0, 0, null)
            : CreateBasicLayout(tableType, diskSize, true);

    /// <summary>
    /// Create layout for a new initialized rigid disk block written to sector rdb block lo with size.
    /// Partitions of master boot record kept for a hybrid disk are reserved areas.
    /// </summary>
    public static PartitionLayout CreateNewRdb(long diskSize, long rdbSize, int rdbBlockLo,
        IEnumerable<ReservedArea>? keptMasterBootRecordPartitions)
    {
        var size = rdbSize > 0 ? Math.Min(rdbSize, diskSize) : diskSize;
        var keepMasterBootRecord = keptMasterBootRecordPartitions != null;
        var layout = CreateRdbLayout(RigidDiskBlock.Create(size / 512 * 512), diskSize, true,
            keepMasterBootRecord, rdbBlockLo, rdbSize, keepMasterBootRecord ? rdbBlockLo * 512L : 0);
        layout._reservedAreas.AddRange(keptMasterBootRecordPartitions ?? []);
        return layout;
    }

    /// <summary>
    /// Get partition tables present in disk info, which can be partitioned. Master boot record is excluded,
    /// when guid partition table is present, as it's a protective master boot record.
    /// Hybrid disks have both a rigid disk block and a master boot record.
    /// </summary>
    public static IReadOnlyList<PartitionTableType> GetPartitionTableTypes(DiskInfo? diskInfo)
    {
        var tableTypes = new List<PartitionTableType>();
        if (diskInfo?.GptPartitionTablePart != null)
            tableTypes.Add(PartitionTableType.GuidPartitionTable);
        if (diskInfo?.RigidDiskBlock != null && diskInfo.RdbPartitionTablePart != null)
            tableTypes.Add(PartitionTableType.RigidDiskBlock);
        if (diskInfo?.MbrPartitionTablePart != null && diskInfo.GptPartitionTablePart == null)
            tableTypes.Add(PartitionTableType.MasterBootRecord);
        return tableTypes;
    }

    /// <summary>
    /// Create layout from partition table read from disk. First partition table present is used,
    /// if partition table type is not set.
    /// </summary>
    public static PartitionLayout FromMediaInfo(MediaInfo media, PartitionTableType? tableType = null,
        bool isBlank = false)
    {
        var diskInfo = media.DiskInfo;
        tableType ??= GetPartitionTableTypes(diskInfo).FirstOrDefault(PartitionTableType.None);

        return tableType switch
        {
            PartitionTableType.GuidPartitionTable when diskInfo?.GptPartitionTablePart != null =>
                FromBasicPartitionTable(PartitionTableType.GuidPartitionTable, media.DiskSize,
                    diskInfo.GptPartitionTablePart, diskInfo),
            PartitionTableType.RigidDiskBlock when diskInfo?.RigidDiskBlock != null &&
                                                   diskInfo.RdbPartitionTablePart != null =>
                FromRigidDiskBlock(diskInfo.RigidDiskBlock, media.DiskSize, diskInfo.RdbPartitionTablePart, diskInfo),
            PartitionTableType.MasterBootRecord when diskInfo?.MbrPartitionTablePart != null =>
                FromBasicPartitionTable(PartitionTableType.MasterBootRecord, media.DiskSize,
                    diskInfo.MbrPartitionTablePart, diskInfo),
            _ => CreateEmpty(media.DiskSize, isBlank)
        };
    }

    private static PartitionLayout CreateBasicLayout(PartitionTableType tableType, long diskSize, bool isInitialize,
        long usableStart = MiB)
    {
        var usableEnd = AlignDown((diskSize / 512 - LastSectorsReserved) * 512, MiB);
        if (tableType == PartitionTableType.MasterBootRecord)
            usableEnd = Math.Min(usableEnd, AlignDown(MaxMbrSize, MiB));

        return new PartitionLayout(tableType, diskSize, usableStart, Math.Max(usableStart, usableEnd), MiB,
            tableType == PartitionTableType.MasterBootRecord ? 4 : 128, isInitialize);
    }

    private static PartitionLayout CreateRdbLayout(RigidDiskBlock rigidDiskBlock, long diskSize, bool isInitialize,
        bool keepMasterBootRecord = false, int rdbBlockLo = 0, long rdbSize = 0, long tableStart = 0)
    {
        var cylinderSize = (long)rigidDiskBlock.Heads * rigidDiskBlock.Sectors * rigidDiskBlock.BlockSize;
        return new PartitionLayout(PartitionTableType.RigidDiskBlock, diskSize,
            rigidDiskBlock.LoCylinder * cylinderSize, ((long)rigidDiskBlock.HiCylinder + 1) * cylinderSize,
            cylinderSize, 128, isInitialize)
        {
            KeepMasterBootRecord = keepMasterBootRecord,
            RdbBlockLo = rdbBlockLo,
            RdbSize = rdbSize,
            TableStart = tableStart
        };
    }

    private static PartitionLayout FromBasicPartitionTable(PartitionTableType tableType, long diskSize,
        PartitionTablePart partitionTablePart, DiskInfo diskInfo)
    {
        // master boot record partitions in hybrid disk are placed after rigid disk block
        var rdbSize = tableType == PartitionTableType.MasterBootRecord && diskInfo.RigidDiskBlock != null
            ? diskInfo.RdbPartitionTablePart?.Size ?? 0
            : 0;
        var layout = CreateBasicLayout(tableType, diskSize, false,
            rdbSize > 0 ? AlignUp(rdbSize + RdbMbrGap, MiB) : MiB);
        if (partitionTablePart.DiskGeometry?.BytesPerSector > 0)
            layout.SectorSize = partitionTablePart.DiskGeometry.BytesPerSector;
        if (rdbSize > 0)
        {
            var rdbStart = Math.Min(diskInfo.RigidDiskBlock!.RdbBlockLo * 512L, rdbSize);
            layout._reservedAreas.Add(new ReservedArea(rdbStart, rdbSize - rdbStart, "Rigid Disk Block",
                PartitionTableType.RigidDiskBlock));
        }
        foreach (var part in (partitionTablePart.Parts ?? []).Where(x => x.PartType == PartType.Partition))
        {
            var existingBiosType = int.TryParse(part.BiosType, out var biosType) ? biosType : (int?)null;
            var isResizable = IsFileSystemResizable(tableType, part);
            var entry = new PartitionEntryViewModel(tableType, false)
            {
                Number = part.PartitionNumber,
                ResizableSize = isResizable ? part.EndOffset - part.StartOffset + 1 : null,
                MovableStart = isResizable ? part.StartOffset : null,
                ExistingFileSystem = FormatExistingFileSystem(part),
                ExistingVolumeName = VolumeNames.IsSupported(part.FileSystem) ? part.VolumeName : null,
                UsedSize = GetUsedSize(part),
                ExistingBiosType = existingBiosType,
                ExistingPartitionType = tableType == PartitionTableType.MasterBootRecord
                    ? existingBiosType.HasValue ? $"0x{existingBiosType.Value:x2}" : string.Empty
                    : PartitionTypes.Normalize(tableType, part.GuidType ?? string.Empty)
            };
            entry.SetRange(part.StartOffset, part.EndOffset - part.StartOffset + 1);
            entry.FileSystem = GuessFileSystem(part);
            entry.Bootable = part.IsActive;
            entry.Label = entry.ExistingVolumeName ?? string.Empty;
            layout.AddEntry(entry);
        }

        if (tableType == PartitionTableType.MasterBootRecord)
            layout._extendedPartitions.AddRange((diskInfo.PartitionTables?
                    .FirstOrDefault(x => x.Type == PartitionTableType.MasterBootRecord)?.ExtendedPartitions ?? [])
                .Select(x => (x.StartOffset, x.EndOffset + 1)));

        return layout;
    }

    private static PartitionLayout FromRigidDiskBlock(RigidDiskBlock rigidDiskBlock, long diskSize,
        PartitionTablePart partitionTablePart, DiskInfo diskInfo)
    {
        // rigid disk block in hybrid disk starts after master boot record in sector 0
        var layout = CreateRdbLayout(rigidDiskBlock, diskSize, false,
            tableStart: diskInfo.MbrPartitionTablePart != null ? rigidDiskBlock.RdbBlockLo * 512L : 0);
        layout.FileSystems.Load((rigidDiskBlock.FileSystemHeaderBlocks ?? [])
            .Select((x, i) => RdbFileSystemEntry.FromHeaderBlock(x, i + 1)));

        // master boot record partitions after rigid disk block in hybrid disk
        foreach (var part in (diskInfo.MbrPartitionTablePart?.Parts ?? [])
                     .Where(x => x.PartType == PartType.Partition && x.StartOffset >= layout.UsableEnd))
            layout._reservedAreas.Add(new ReservedArea(part.StartOffset, part.Size,
                $"Master Boot Record partition #{part.PartitionNumber}", PartitionTableType.MasterBootRecord));
        var partitionBlocks = (rigidDiskBlock.PartitionBlocks ?? []).ToList();
        foreach (var part in (partitionTablePart.Parts ?? []).Where(x => x.PartType == PartType.Partition))
        {
            var partitionBlock = part.PartitionNumber is > 0 && part.PartitionNumber <= partitionBlocks.Count
                ? partitionBlocks[part.PartitionNumber.Value - 1]
                : null;
            var dosType = RdbFileSystemEntry.NormalizeDosType(partitionBlock?.DosTypeFormatted ?? string.Empty);
            var entry = new PartitionEntryViewModel(PartitionTableType.RigidDiskBlock, false)
            {
                Number = part.PartitionNumber,
                ExistingFileSystem = part.FileSystem ?? part.PartitionType ?? string.Empty,
                ExistingDosType = dosType,
                ExistingVolumeName = part.VolumeName,
                ExistingPartitionType = dosType,
                ExistingDeviceName = partitionBlock?.DriveName ?? string.Empty,
                ExistingBootable = partitionBlock?.Bootable ?? false,
                ExistingRdbProperties = partitionBlock == null ? null : GetRdbProperties(partitionBlock),
                UsedSize = GetUsedSize(part),
                ResizableSize = partitionBlock != null && IsResizable(partitionBlock, layout.Alignment)
                    ? part.EndOffset - part.StartOffset + 1
                    : null,
                MovableStart = partitionBlock != null && IsAlignedToCylinders(partitionBlock, layout.Alignment)
                    ? part.StartOffset
                    : null
            };
            entry.SetRange(part.StartOffset, part.EndOffset - part.StartOffset + 1);
            entry.FileSystem = dosType.ToLowerInvariant();
            entry.DeviceName = entry.ExistingDeviceName;
            entry.Bootable = entry.ExistingBootable;
            if (entry.ExistingRdbProperties != null)
                entry.SetRdbProperties(entry.ExistingRdbProperties);
            entry.Label = entry.ExistingVolumeName ??
                          (entry.DeviceName.StartsWith("DH0", StringComparison.OrdinalIgnoreCase) ? "Workbench" : "Work");
            layout.AddEntry(entry);
        }

        return layout;
    }

    /// <summary>
    /// Partitions using another geometry than rigid disk block aren't aligned to its cylinders and can't be moved or
    /// resized.
    /// </summary>
    private static bool IsAlignedToCylinders(PartitionBlock partitionBlock, long cylinderSize) =>
        PartitionGeometry.GetCylinderSize(partitionBlock) == cylinderSize;

    private static bool IsResizable(PartitionBlock partitionBlock, long cylinderSize) =>
        RdbPartitionFileSystemHelper.IsSupported(partitionBlock.DosType) &&
        IsAlignedToCylinders(partitionBlock, cylinderSize);

    /// <summary>
    /// Partitions with FAT32, NTFS, exFAT or ext2/3/4 file system can be moved and resized including their file system. Logical
    /// master boot record partitions can't.
    /// </summary>
    private static bool IsFileSystemResizable(PartitionTableType tableType, PartInfo part) =>
        part.FileSystem != null && FileSystemResizers.SupportedFileSystemTypes.Contains(part.FileSystem) &&
        (tableType == PartitionTableType.GuidPartitionTable || part.IsPrimary);

    private static RdbPartitionProperties GetRdbProperties(PartitionBlock partitionBlock) => new(
        partitionBlock.NumBuffer, partitionBlock.MaxTransfer, partitionBlock.Mask, partitionBlock.BootPriority,
        partitionBlock.NoMount, partitionBlock.Reserved, partitionBlock.PreAlloc,
        (int)partitionBlock.FileSystemBlockSize);

    private static string FormatExistingFileSystem(PartInfo part) =>
        string.IsNullOrWhiteSpace(part.FileSystem) || part.FileSystem == part.PartitionType
            ? part.PartitionType ?? string.Empty
            : part.FileSystem;

    private static string GuessFileSystem(PartInfo part)
    {
        var fileSystem = $"{part.FileSystem} {part.PartitionType}".ToLowerInvariant();
        if (fileSystem.Contains("exfat")) return "exfat";
        if (fileSystem.Contains("ntfs")) return "ntfs";
        return "fat32";
    }

    private static long? GetUsedSize(PartInfo part) =>
        part.VolumeSize.HasValue && part.VolumeFree.HasValue
            ? Math.Max(0, part.VolumeSize.Value - part.VolumeFree.Value)
            : null;
}

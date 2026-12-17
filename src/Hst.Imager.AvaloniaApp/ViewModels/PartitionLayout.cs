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
/// Editable layout of partitions in a partition table. New partitions are aligned to 1MB for master boot record
/// and guid partition table and to cylinders for rigid disk block. Existing partitions can be deleted or formatted
/// and existing rigid disk block partitions can be moved. End of existing rigid disk block partitions can be changed, if
/// their file system can be resized.
/// </summary>
public class PartitionLayout
{
    public const long MiB = 1024 * 1024;

    // master boot record and guid partition table add commands limits last sector to 100 sectors before end of disk
    private const long LastSectorsReserved = 100;

    // master boot record partitions are added with a gap after rigid disk block in hybrid disks
    private const long RdbMbrGap = 512 * 1024;

    // master boot record uses 32-bit sector addresses
    private const long MaxMbrSize = 512L * uint.MaxValue;

    private readonly List<PartitionEntryViewModel> _partitions = [];
    private readonly List<PartitionEntryViewModel> _deletedPartitions = [];
    private readonly List<ReservedArea> _reservedAreas = [];

    // extended master boot record partitions with start and end offset (exclusive)
    private readonly List<(long Start, long End)> _extendedPartitions = [];
    private readonly List<RdbFileSystemEntry> _fileSystems = [];
    private readonly List<RdbFileSystemEntry> _deletedFileSystems = [];

    private PartitionLayout(PartitionTableType tableType, long diskSize, long usableStart, long usableEnd,
        long alignment, int maxPartitions, bool isInitialize)
    {
        TableType = tableType;
        DiskSize = diskSize;
        UsableStart = usableStart;
        UsableEnd = usableEnd;
        Alignment = alignment;
        MaxPartitions = maxPartitions;
        IsInitialize = isInitialize;
        OriginalUsableEnd = usableEnd;
    }

    public event EventHandler? Changed;

    public PartitionTableType TableType { get; }
    public bool IsRdb => TableType == PartitionTableType.RigidDiskBlock;

    /// <summary>
    /// Sector size of disk, which master boot record and guid partition table partitions are moved in.
    /// </summary>
    public int SectorSize { get; private set; } = 512;
    public bool HasPartitionTable => TableType != PartitionTableType.None;

    /// <summary>
    /// Disk without partition table is blank with zeroes in first sectors, which is uninitialized.
    /// </summary>
    public bool IsBlank { get; private init; }

    /// <summary>
    /// New partition table is initialized, which erases existing partition tables.
    /// </summary>
    public bool IsInitialize { get; }

    /// <summary>
    /// Existing master boot record is kept, when initializing rigid disk block for a hybrid disk.
    /// </summary>
    public bool KeepMasterBootRecord { get; private init; }

    /// <summary>
    /// Sector rigid disk block is written to, when initializing rigid disk block.
    /// </summary>
    public int RdbBlockLo { get; private init; }

    /// <summary>
    /// Size of rigid disk block, when initializing rigid disk block. 0 uses whole disk.
    /// </summary>
    public long RdbSize { get; private init; }

    /// <summary>
    /// Start of area used by partition table itself. Rigid disk block in a hybrid disk starts at its rdb block lo
    /// sector after master boot record in sector 0. Otherwise 0.
    /// </summary>
    public long TableStart { get; private init; }

    /// <summary>
    /// Layout has changes to apply.
    /// </summary>
    public bool HasChanges => IsInitialize || IsRdbResized || _deletedPartitions.Count > 0 ||
                              _partitions.Any(x => x.IsNew || x.FormatRequested || x.IsMoved || x.IsResized ||
                                                   x.HasRdbChanges) ||
                              HasFileSystemChanges;

    /// <summary>
    /// Rigid disk block has file systems to add, import, update or delete.
    /// </summary>
    public bool HasFileSystemChanges => _deletedFileSystems.Count > 0 || _fileSystems.Any(x => x.IsNew || x.IsUpdated);

    public long DiskSize { get; }

    /// <summary>
    /// Start of usable area for partitions. Master boot record of a hybrid disk uses area after rigid disk block
    /// reserved, so it can change when rigid disk block is resized.
    /// </summary>
    public long UsableStart { get; private set; }

    /// <summary>
    /// End of usable area for partitions, which is end of rigid disk block for rigid disk block.
    /// </summary>
    public long UsableEnd { get; private set; }

    /// <summary>
    /// End of usable area read from disk, which is size of rigid disk block before it's resized.
    /// </summary>
    public long OriginalUsableEnd { get; }

    /// <summary>
    /// Existing rigid disk block can be resized, e.g. when an image file is written to a larger disk.
    /// </summary>
    public bool CanResizeRdb => IsRdb && !IsInitialize;

    /// <summary>
    /// Existing rigid disk block is resized to usable end.
    /// </summary>
    public bool IsRdbResized => CanResizeRdb && UsableEnd != OriginalUsableEnd;

    /// <summary>
    /// Existing rigid disk block is shrunk, which frees space after it for other partition tables.
    /// </summary>
    public bool IsRdbShrunk => IsRdbResized && UsableEnd < OriginalUsableEnd;

    /// <summary>
    /// Alignment of new partitions in bytes, 1MB or cylinder size for rigid disk block.
    /// </summary>
    public long Alignment { get; }

    public int MaxPartitions { get; }

    public long MinPartitionSize => Math.Max(Alignment, AlignUp(MiB));

    /// <summary>
    /// Pfs3 max partition size aligned to cylinders.
    /// </summary>
    public long Pfs3MaxPartitionSize => AlignDown(FileSystemHelper.Pfs3MaxPartitionSize);

    /// <summary>
    /// Dos types of file systems in rigid disk block after pending file system changes, e.g. PFS3.
    /// </summary>
    public IReadOnlySet<string> FileSystemDosTypes =>
        _fileSystems.Select(x => x.DosType).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<PartitionEntryViewModel> Partitions => _partitions;
    public IReadOnlyList<PartitionEntryViewModel> DeletedPartitions => _deletedPartitions;

    /// <summary>
    /// File systems in rigid disk block, existing file systems not deleted and new file systems to add or import.
    /// </summary>
    public IReadOnlyList<RdbFileSystemEntry> FileSystems => _fileSystems;

    /// <summary>
    /// Existing file systems to delete from rigid disk block.
    /// </summary>
    public IReadOnlyList<RdbFileSystemEntry> DeletedFileSystems => _deletedFileSystems;

    public bool CanAddPartition => HasPartitionTable && _partitions.Count < MaxPartitions;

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
    /// Reserve area used by rigid disk block initialized at sector rdb block lo keeping master boot record for a hybrid
    /// disk, so master boot record partitions are added after rigid disk block. Replaces rigid disk block area reserved
    /// before. Usable area starts after master boot record, as area used by rigid disk block is reserved.
    /// </summary>
    public void ReserveRigidDiskBlock(long rdbSize, int rdbBlockLo, bool raiseChanged = true)
    {
        var rdbStart = rdbBlockLo * 512L;
        _reservedAreas.RemoveAll(x => x.TableType == PartitionTableType.RigidDiskBlock);
        _reservedAreas.Add(new ReservedArea(rdbStart, AlignUp(rdbSize + RdbMbrGap, MiB) - rdbStart,
            "Rigid Disk Block", PartitionTableType.RigidDiskBlock));
        UsableStart = Math.Min(UsableStart, MiB);
        if (raiseChanged)
            OnChanged();
    }

    /// <summary>
    /// Reserve areas of master boot record partitions after existing rigid disk block in a hybrid disk, including
    /// new partitions and excluding deleted partitions, which limit how much rigid disk block can be expanded.
    /// Replaces master boot record partition areas reserved before. Partitions starting before end of rigid disk block
    /// are ignored.
    /// </summary>
    public void ReserveMasterBootRecordPartitions(IEnumerable<ReservedArea> partitionAreas)
    {
        var rdbEnd = Math.Min(UsableEnd, OriginalUsableEnd);
        _reservedAreas.RemoveAll(x => x.TableType == PartitionTableType.MasterBootRecord);
        _reservedAreas.AddRange(partitionAreas.Where(x => x.Start >= rdbEnd));
    }

    /// <summary>
    /// Min size existing rigid disk block can be resized to, which is end of last partition. Shrinking requires
    /// free space at end of rigid disk block, so partitions at end must be shrunk or deleted to shrink it further.
    /// </summary>
    public long MinRdbSize => AlignUp(_partitions.Select(x => x.End).Append(UsableStart + Alignment).Max());

    /// <summary>
    /// Area limiting how much existing rigid disk block can be expanded, which is first master boot record partition
    /// after rigid disk block in a hybrid disk. Null, if rigid disk block can be expanded to end of disk.
    /// </summary>
    public ReservedArea? RdbSizeLimit => _reservedAreas
        .Where(x => x.Start >= Math.Min(UsableEnd, OriginalUsableEnd))
        .MinBy(x => x.Start);

    /// <summary>
    /// Max size existing rigid disk block can be resized to, which is free space after rigid disk block up to first
    /// master boot record partition in a hybrid disk or end of disk.
    /// </summary>
    public long MaxRdbSize => AlignDown(Math.Min(DiskSize, RdbSizeLimit?.Start ?? DiskSize));

    /// <summary>
    /// Resize existing rigid disk block to size aligned to cylinders, limited by min and max size. Size read from disk
    /// is restored as is.
    /// </summary>
    public void ResizeRdb(long size)
    {
        if (!CanResizeRdb)
            return;

        var usableEnd = size == OriginalUsableEnd
            ? OriginalUsableEnd
            : Math.Clamp(AlignDown(size), MinRdbSize, Math.Max(MinRdbSize, MaxRdbSize));
        if (usableEnd == UsableEnd)
            return;

        UsableEnd = usableEnd;
        OnChanged();
    }

    /// <summary>
    /// Move new partitions and file systems from another layout of same partition table, e.g. rigid disk block in a
    /// new PiStorm partition, which is resized. Partitions are kept, if they start in usable area and cylinders are
    /// same size. Last partition is shrunk to fit, if usable area is smaller.
    /// </summary>
    public void AdoptPartitions(PartitionLayout other)
    {
        _fileSystems.AddRange(other._fileSystems.Where(x => x.IsNew));
        other._fileSystems.Clear();

        foreach (var partition in other._partitions.ToList())
        {
            other._partitions.Remove(partition);
            partition.PropertyChanged -= other.OnPartitionPropertyChanged;

            if (!partition.IsNew || other.Alignment != Alignment || partition.Start < UsableStart ||
                partition.Start + MinPartitionSize > UsableEnd)
                continue;

            partition.SetRange(partition.Start, Math.Min(partition.End, UsableEnd) - partition.Start);
            AddEntry(partition);
        }
    }

    /// <summary>
    /// Areas of partitions in layout, including new partitions, used to reserve them in another layout.
    /// </summary>
    public IEnumerable<ReservedArea> GetPartitionAreas() =>
        _partitions.Select(x => new ReservedArea(x.Start, x.Size, x.IsNew
            ? $"{FormatTableTypeName(TableType)} partition (new)"
            : $"{FormatTableTypeName(TableType)} partition #{x.Number}", TableType));

    /// <summary>
    /// Abbreviation of partition table, e.g. RDB for rigid disk block.
    /// </summary>
    public static string GetTableTypeAbbreviation(PartitionTableType tableType) => tableType switch
    {
        PartitionTableType.MasterBootRecord => "MBR",
        PartitionTableType.GuidPartitionTable => "GPT",
        PartitionTableType.RigidDiskBlock => "RDB",
        _ => string.Empty
    };

    /// <summary>
    /// Color of partition table used to show partitions belonging to it, which differs from file system colors.
    /// </summary>
    public static string GetTableTypeColor(PartitionTableType tableType) => tableType switch
    {
        PartitionTableType.MasterBootRecord => "#2F7FD0",
        PartitionTableType.GuidPartitionTable => "#0F8F9E",
        PartitionTableType.RigidDiskBlock => "#C2456E",
        _ => "#8A8A8A"
    };

    /// <summary>
    /// Name of partition table, e.g. Rigid Disk Block.
    /// </summary>
    public string TableTypeName => FormatTableTypeName(TableType);

    /// <summary>
    /// Size of partition table. Size of rigid disk block is the cylinders it uses, other partition tables use the
    /// whole disk.
    /// </summary>
    public long TableSize => IsRdb ? Math.Min(UsableEnd, DiskSize) : DiskSize;

    public static string FormatTableTypeName(PartitionTableType tableType) => tableType switch
    {
        PartitionTableType.MasterBootRecord => "Master Boot Record",
        PartitionTableType.GuidPartitionTable => "Guid Partition Table",
        PartitionTableType.RigidDiskBlock => "Rigid Disk Block",
        _ => string.Empty
    };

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
                UsedSize = GetUsedSize(part),
                ExistingBiosType = existingBiosType,
                ExistingPartitionType = tableType == PartitionTableType.MasterBootRecord
                    ? existingBiosType.HasValue ? $"0x{existingBiosType.Value:x2}" : string.Empty
                    : PartitionTypes.Normalize(tableType, part.GuidType ?? string.Empty)
            };
            entry.SetRange(part.StartOffset, part.EndOffset - part.StartOffset + 1);
            entry.FileSystem = GuessFileSystem(part);
            entry.Bootable = part.IsActive;
            layout.AddEntry(entry);
        }

        if (tableType == PartitionTableType.MasterBootRecord)
            layout._extendedPartitions.AddRange((diskInfo.PartitionTables?
                    .FirstOrDefault(x => x.Type == PartitionTableType.MasterBootRecord)?.ExtendedPartitions ?? [])
                .Select(x => (x.StartOffset, x.EndOffset + 1)));

        return layout;
    }

    /// <summary>
    /// Areas reserved by other partition tables and areas in extended master boot record partitions, which can't be
    /// used by partitions.
    /// </summary>
    private IEnumerable<ReservedArea> ReservedAreas => _reservedAreas.Concat(GetExtendedPartitionAreas());

    /// <summary>
    /// Get areas in extended master boot record partitions, which aren't used by existing logical partitions, e.g.
    /// extended boot records before logical partitions. Space of deleted logical partitions stays in extended
    /// partition, so primary partitions can't be moved or resized into extended partitions.
    /// </summary>
    private IEnumerable<ReservedArea> GetExtendedPartitionAreas()
    {
        foreach (var (start, end) in _extendedPartitions)
        {
            var position = start;
            foreach (var logical in _partitions
                         .Where(x => x.IsExisting && x.Start >= start && x.Start < end)
                         .OrderBy(x => x.Start))
            {
                if (logical.Start > position)
                    yield return new ReservedArea(position, logical.Start - position, "Extended partition",
                        PartitionTableType.MasterBootRecord);
                position = Math.Max(position, logical.End);
            }

            if (end > position)
                yield return new ReservedArea(position, end - position, "Extended partition",
                    PartitionTableType.MasterBootRecord);
        }
    }

    private static PartitionLayout FromRigidDiskBlock(RigidDiskBlock rigidDiskBlock, long diskSize,
        PartitionTablePart partitionTablePart, DiskInfo diskInfo)
    {
        // rigid disk block in hybrid disk starts after master boot record in sector 0
        var layout = CreateRdbLayout(rigidDiskBlock, diskSize, false,
            tableStart: diskInfo.MbrPartitionTablePart != null ? rigidDiskBlock.RdbBlockLo * 512L : 0);
        layout._fileSystems.AddRange((rigidDiskBlock.FileSystemHeaderBlocks ?? [])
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
            entry.DeviceName = entry.ExistingDeviceName;
            entry.Bootable = entry.ExistingBootable;
            if (entry.ExistingRdbProperties != null)
                entry.SetRdbProperties(entry.ExistingRdbProperties);
            entry.Label = entry.DeviceName.StartsWith("DH0", StringComparison.OrdinalIgnoreCase) ? "Workbench" : "Work";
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

    // ─── Alignment ────────────────────────────────────────────────────────────

    public long AlignDown(long value) => AlignDown(value, Alignment);

    public long AlignUp(long value) => AlignUp(value, Alignment);

    private long AlignNearest(long value) => AlignDown(value + Alignment / 2, Alignment);

    private static long AlignDown(long value, long alignment) => value / alignment * alignment;

    private static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;

    // ─── Segments and free space ──────────────────────────────────────────────

    /// <summary>
    /// Build segments of partitions and unallocated space in usable area of partition table. Segments are offset by
    /// start of partition table on disk and nested with depth, when partition table is in a partition.
    /// </summary>
     /// <param name="offset">Start of partition table on disk.</param>
    /// <param name="depth">Nesting depth of partition table.</param>
    public List<PartitionSegmentViewModel> BuildSegments(long offset = 0, int depth = 0)
    {
        PartitionSegmentViewModel Segment(long start, long size, PartitionEntryViewModel? partition,
            ReservedArea? reserved = null) =>
            new(this, start, size, partition, reserved, null, offset, depth);

        var segments = new List<PartitionSegmentViewModel>();
        if (!HasPartitionTable)
        {
            segments.Add(new PartitionSegmentViewModel(this, 0, DiskSize, null, null,
                IsBlank ? "Uninitialized" : "No partition table", offset, depth));
            return segments;
        }

        // area used by partition table before usable area. master boot record in a hybrid disk only uses sectors before
        // rigid disk block, which shows its own area. existing partitions can start before usable area
        var tableEnd = _partitions.Select(x => x.Start)
            .Concat(ReservedAreas.Select(x => x.Start).Where(x => x < UsableStart))
            .Append(UsableStart)
            .Min();
        if (tableEnd > TableStart)
            segments.Add(new PartitionSegmentViewModel(this, TableStart, tableEnd - TableStart, null, null, null,
                offset, depth, true));

        // partitions and areas reserved by other partition tables, which can be outside usable area
        var occupied = _partitions
            .Select(x => Segment(x.Start, x.Size, x))
            .Concat(ReservedAreas.Select(x => Segment(x.Start, x.Size, null, x)))
            .OrderBy(x => x.Start);

        var position = UsableStart;
        foreach (var segment in occupied)
        {
            var gapEnd = Math.Min(segment.Start, UsableEnd);
            if (gapEnd - position >= MinPartitionSize)
                segments.Add(Segment(position, gapEnd - position, null));
            segments.Add(segment);
            position = Math.Max(position, segment.End);
        }

        if (UsableEnd - position >= MinPartitionSize)
            segments.Add(Segment(position, UsableEnd - position, null));

        // backup guid partition table at end of disk after usable area
        var backupStart = Math.Max(position, UsableEnd);
        if (TableType == PartitionTableType.GuidPartitionTable && DiskSize > backupStart)
            segments.Add(new PartitionSegmentViewModel(this, backupStart, DiskSize - backupStart, null, null,
                $"{TableTypeName} (backup)", offset, depth, true));

        return segments;
    }

    /// <summary>
    /// Unallocated space available for partitions in usable area of partition table.
    /// </summary>
    public long FreeSpace => GetFreeSpace(_partitions.Select(x => (x.Start, x.End))
        .Concat(ReservedAreas.Select(x => (x.Start, End: x.Start + x.Size))));

    /// <summary>
    /// Unallocated space available for partitions in master boot record, when rigid disk block of size is
    /// initialized keeping master boot record for a hybrid disk. Replaces rigid disk block area reserved before.
    /// </summary>
    public long GetFreeSpaceWithRigidDiskBlock(long rdbSize) => GetFreeSpace(_partitions
        .Select(x => (x.Start, x.End))
        .Concat(ReservedAreas.Where(x => x.TableType != PartitionTableType.RigidDiskBlock)
            .Select(x => (x.Start, End: x.Start + x.Size)))
        .Append((0, AlignUp(rdbSize + RdbMbrGap, MiB))));

    /// <summary>
    /// Sum of unallocated space between occupied areas in usable area, which has room for a partition. Same as
    /// unallocated segments.
    /// </summary>
    private long GetFreeSpace(IEnumerable<(long Start, long End)> occupied)
    {
        if (!HasPartitionTable)
            return 0;

        var free = 0L;
        var position = UsableStart;
        foreach (var (start, end) in occupied.OrderBy(x => x.Start))
        {
            var gapEnd = Math.Min(start, UsableEnd);
            if (gapEnd - position >= MinPartitionSize)
                free += gapEnd - position;
            position = Math.Max(position, end);
        }

        if (UsableEnd - position >= MinPartitionSize)
            free += UsableEnd - position;
        return free;
    }

    /// <summary>
    /// Get gaps between other partitions and areas reserved by other partition tables with room for partition. Space
    /// used by partition itself is part of a gap. Start is the range of aligned starts partition fits at.
    /// </summary>
    private List<(long Start, long End, long MinStart, long MaxStart)> GetGaps(PartitionEntryViewModel partition)
    {
        var gaps = new List<(long Start, long End, long MinStart, long MaxStart)>();

        void AddGap(long start, long end)
        {
            var minStart = AlignUp(start);
            var maxStart = AlignDown(end - partition.Size);
            if (end - partition.Size >= minStart)
                gaps.Add((start, end, minStart, maxStart));
        }

        var position = UsableStart;
        foreach (var (start, end) in _partitions.Where(x => !ReferenceEquals(x, partition))
                     .Select(x => (x.Start, x.End))
                     .Concat(ReservedAreas.Select(x => (x.Start, End: x.Start + x.Size)))
                     .OrderBy(x => x.Start))
        {
            AddGap(position, Math.Min(start, UsableEnd));
            position = Math.Max(position, end);
        }

        AddGap(position, UsableEnd);
        return gaps;
    }

    /// <summary>
    /// Get bounds a partition can be resized within, which is the space between previous and next partition
    /// or area reserved by another partition table.
    /// </summary>
    public (long Lower, long Upper) GetBounds(PartitionEntryViewModel partition)
    {
        var lower = UsableStart;
        var upper = UsableEnd;
        foreach (var other in _partitions.Where(x => !ReferenceEquals(x, partition))
                     .Select(x => (x.Start, x.End))
                     .Concat(ReservedAreas.Select(x => (x.Start, End: x.Start + x.Size))))
        {
            if (other.End <= partition.Start)
                lower = Math.Max(lower, other.End);
            else if (other.Start >= partition.End)
                upper = Math.Min(upper, other.Start);
        }

        return (lower, upper);
    }

    /// <summary>
    /// Max size of partition with file system. Pfs3 partitions are limited to 101.6GB unless experimental sizes are used.
    /// </summary>
    public long GetMaxPartitionSize(string fileSystem, bool useExperimental) =>
        IsRdb && PartitionFileSystems.IsPfs3(fileSystem) && !useExperimental
            ? Pfs3MaxPartitionSize
            : long.MaxValue;

    // ─── Changes ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Add new partition in unallocated space with default file system, name and size filling unallocated space.
    /// </summary>
    public PartitionEntryViewModel? AddPartition(long freeStart, long freeEnd, bool useExperimental,
        bool downloadPfs3Aio, bool downloadSmartFileSystem, AddPartitionPlacement placement = AddPartitionPlacement.All)
    {
        if (!CanAddPartition || GetAddRange(freeStart, freeEnd, placement) is not { } range)
            return null;

        var (start, end) = range;

        var entry = new PartitionEntryViewModel(TableType, true);
        if (IsRdb)
        {
            // dos type of first file system available or none, if no file systems are available
            entry.PartitionTypeOptions = GetDosTypeOptions(downloadPfs3Aio, downloadSmartFileSystem);
            var isFirst = _partitions.Count == 0;
            entry.PartitionType = entry.PartitionTypeOptions.FirstOrDefault()?.Value ?? string.Empty;
            entry.DeviceName = GetNextDeviceName();
            entry.Label = isFirst ? "Workbench" : GetNextWorkLabel();
            entry.Bootable = isFirst;
        }
        else
        {
            entry.FileSystem = PartitionFileSystems.BasicOptions[0].Value;
            entry.PartitionType = PartitionTypes.GetDefault(TableType, entry.FileSystem);
            entry.Label = "Empty";
            entry.Bootable = TableType == PartitionTableType.MasterBootRecord && !_partitions.Any(x => x.Bootable);
        }

        // partition placed at end of unallocated space keeps its end, when limited by max partition size
        var size = Math.Min(end - start, GetMaxPartitionSize(entry.FileSystem, useExperimental));
        if (placement == AddPartitionPlacement.End && size < end - start)
        {
            start = AlignUp(end - size);
            size = end - start;
        }
        entry.SetRange(start, size);
        AddEntry(entry);
        OnChanged();
        return entry;
    }

    /// <summary>
    /// Add new partition with partition type, file system, size and flags of a partition in first unallocated space
    /// with room for it, preferring unallocated space after partition. Only layout details are cloned, not data, so
    /// new partition is added and formatted like other new partitions.
    /// </summary>
    public PartitionEntryViewModel? ClonePartition(PartitionEntryViewModel source, bool downloadPfs3Aio,
        bool downloadSmartFileSystem)
    {
        if (!CanClonePartition(source) || FindCloneStart(source) is not { } start)
            return null;

        var partitionType = source.IsNew ? source.PartitionType : source.ExistingPartitionType;
        if (string.IsNullOrWhiteSpace(partitionType))
            partitionType = PartitionTypes.GetDefault(TableType, source.FileSystem);

        var entry = new PartitionEntryViewModel(TableType, true);
        if (IsRdb)
        {
            entry.PartitionTypeOptions = GetDosTypeOptions(downloadPfs3Aio, downloadSmartFileSystem);
            entry.FileSystem = partitionType.ToLowerInvariant();
            entry.DeviceName = GetNextDeviceName();
            entry.Label = GetNextWorkLabel();
            entry.Bootable = source.Bootable;
            if (source.RdbProperties is { } properties)
                entry.SetRdbProperties(properties);
        }
        else
        {
            entry.FileSystem = source.FileSystem;
            entry.PartitionType = partitionType;

            // file system of existing partition is guessed, so partition types without a supported file system, e.g.
            // a linux partition, aren't formatted
            var option = entry.PartitionTypeOptions.FirstOrDefault(x => !x.IsCustom && string.Equals(x.Value,
                partitionType, StringComparison.OrdinalIgnoreCase));
            if (source.IsExisting && (option == null || !option.FileSystems.Contains(entry.FileSystem)))
                entry.FileSystem = option?.FileSystems.FirstOrDefault() ?? PartitionFileSystems.None;
            entry.Label = string.IsNullOrWhiteSpace(source.Label) ? "Empty" : source.Label;
            if (entry.FileSystem == source.FileSystem)
                entry.ClusterSize = source.ClusterSize;
        }

        entry.SetRange(start, source.Size);
        AddEntry(entry);
        OnChanged();
        return entry;
    }

    /// <summary>
    /// Partition can be cloned, if unallocated space has room for a partition of same size.
    /// </summary>
    public bool CanClonePartition(PartitionEntryViewModel? source) =>
        CanAddPartition && source != null && _partitions.Contains(source) && FindCloneStart(source) != null;

    private long? FindCloneStart(PartitionEntryViewModel source) => BuildSegments()
        .Where(x => x.IsUnallocated)
        .OrderBy(x => x.Start >= source.End ? 0 : 1)
        .Select(x => GetAddRange(x.Start, x.End, AddPartitionPlacement.All))
        .FirstOrDefault(x => x is { } range && range.End - range.Start >= source.Size)?.Start;

    /// <summary>
    /// Partition can be added to segment, if it's unallocated space with room for a partition aligned in it.
    /// </summary>
    public bool CanAddPartitionTo(PartitionSegmentViewModel? segment,
        AddPartitionPlacement placement = AddPartitionPlacement.All) =>
        CanAddPartition && HasRoomFor(segment, placement);

    /// <summary>
    /// Unallocated space has room for a partition aligned in it with placement, regardless of max partitions.
    /// </summary>
    public bool HasRoomFor(PartitionSegmentViewModel? segment,
        AddPartitionPlacement placement = AddPartitionPlacement.All) =>
        segment is { IsUnallocated: true } && HasPartitionTable &&
        GetAddRange(segment.Start, segment.End, placement) != null;

    /// <summary>
    /// Get aligned range for adding a partition in unallocated space with placement. End of usable space is used as
    /// is. Returns null, if there's no room for a partition.
    /// </summary>
    private (long Start, long End)? GetAddRange(long freeStart, long freeEnd, AddPartitionPlacement placement)
    {
        var start = AlignUp(Math.Max(freeStart, UsableStart));
        var end = Math.Min(freeEnd, UsableEnd);
        if (end < UsableEnd)
            end = AlignDown(end);

        var third = AlignUp((end - start) / 3);
        switch (placement)
        {
            case AddPartitionPlacement.Start:
                end = Math.Min(end, start + third);
                break;
            case AddPartitionPlacement.End:
                start = Math.Max(start, AlignUp(end - third));
                break;
        }

        return end - start >= MinPartitionSize ? (start, end) : null;
    }

    public void DeletePartition(PartitionEntryViewModel partition)
    {
        if (!_partitions.Remove(partition))
            return;

        partition.PropertyChanged -= OnPartitionPropertyChanged;
        partition.IsCut = false;
        partition.SetRange(partition.MovableStart ?? partition.Start, partition.ResizableSize ?? partition.Size);
        if (partition.IsExisting)
            _deletedPartitions.Add(partition);
        OnChanged();
    }

    /// <summary>
    /// Resize start of new partition keeping its end.
    /// </summary>
    public void ResizeStart(PartitionEntryViewModel partition, long start)
    {
        if (!partition.IsNew) return;
        var (lower, _) = GetBounds(partition);
        var minStart = AlignUp(lower);
        var maxStart = partition.End - MinPartitionSize;
        if (maxStart < minStart) return;
        var newStart = Math.Clamp(AlignNearest(start), minStart, maxStart);
        SetRange(partition, newStart, partition.End - newStart);
    }

    /// <summary>
    /// Min size partition can be resized to. Min size of existing partitions is calculated in background and is
    /// checked, before changes are applied, if it isn't known.
    /// </summary>
    public long GetMinSize(PartitionEntryViewModel partition) =>
        Math.Min(partition.MinSize ?? MinPartitionSize, partition.ResizableSize ?? MinPartitionSize);

    /// <summary>
    /// Max size partition can be resized to, limited by free space around new partition or following existing partition
    /// and by its file system. Existing partitions already larger than max size of file system can be shrunk.
    /// </summary>
    public long GetMaxSize(PartitionEntryViewModel partition, bool useExperimental)
    {
        var (lower, upper) = GetBounds(partition);
        return partition.ResizableSize is { } size
            ? Math.Min(AlignDown(upper) - partition.Start,
                Math.Max(size, GetMaxPartitionSize(partition.ExistingDosType.ToLowerInvariant(), useExperimental)))
            : Math.Min(upper - AlignUp(lower), GetMaxPartitionSize(partition.FileSystem, useExperimental));
    }

    /// <summary>
    /// Set size of partition to max size. New partition is moved to start of free space, if max size doesn't fit after
    /// its start.
    /// </summary>
    public void SetMaxSize(PartitionEntryViewModel partition, bool useExperimental)
    {
        var upper = GetUpperBound(partition);
        var maxSize = GetMaxSize(partition, useExperimental);
        if (partition.Start + maxSize > upper)
            SetFreeSpacePreceding(partition, 0);

        // size is aligned up, when set, so max size of file system is aligned down to not exceed it
        SetSize(partition, partition.Start + maxSize >= upper ? maxSize : AlignDown(maxSize));
    }

    /// <summary>
    /// Existing partition is resized and its size on disk still fits in free space following it.
    /// </summary>
    public bool CanRestoreSize(PartitionEntryViewModel partition) =>
        partition is { CanResize: true, IsResized: true } &&
        partition.Start + partition.ResizableSize!.Value <= GetUpperBound(partition);

    /// <summary>
    /// Resize end of new partition or existing partition, which can be resized, keeping its start.
    /// </summary>
    public void ResizeEnd(PartitionEntryViewModel partition, long end)
    {
        if (!partition.IsNew && !partition.CanResize) return;
        var upper = GetUpperBound(partition);
        var minEnd = partition.Start + GetMinSize(partition);
        if (upper < minEnd) return;
        var newEnd = upper - end < Alignment / 2 ? upper : AlignNearest(end);
        newEnd = Math.Clamp(newEnd, minEnd, upper);
        SetRange(partition, partition.Start, newEnd - partition.Start);
    }

    /// <summary>
    /// Move partition keeping its size to position nearest to start with room for it. Partition is moved over other
    /// partitions, when there's room for it on the other side of them.
    /// </summary>
    public void Move(PartitionEntryViewModel partition, long start)
    {
        if (!partition.CanMove) return;
        var starts = GetGaps(partition)
            .Select(x => Math.Clamp(AlignNearest(start), x.MinStart, x.MaxStart))
            .OrderBy(x => Math.Abs(x - start))
            .ThenBy(x => Math.Abs(x - partition.Start))
            .ToList();
        if (starts.Count > 0)
            SetRange(partition, starts[0], partition.Size);
    }

    /// <summary>
    /// Partition can be moved to unallocated space, if it has room for partition. Space used by partition itself is
    /// included, when unallocated space is next to it.
    /// </summary>
    public bool CanMoveTo(PartitionEntryViewModel partition, PartitionSegmentViewModel? segment) =>
        GetMoveStart(partition, segment) != null;

    /// <summary>
    /// Move partition to start of unallocated space keeping its size.
    /// </summary>
    public void MoveTo(PartitionEntryViewModel partition, PartitionSegmentViewModel segment)
    {
        if (GetMoveStart(partition, segment) is { } start)
            SetRange(partition, start, partition.Size);
    }

    private long? GetMoveStart(PartitionEntryViewModel partition, PartitionSegmentViewModel? segment)
    {
        if (segment is not { IsUnallocated: true } || !ReferenceEquals(segment.Layout, this) ||
            !partition.CanMove || !_partitions.Contains(partition))
            return null;

        return GetGaps(partition)
            .Where(x => segment.Start >= x.Start && segment.End <= x.End)
            .Select(x => (long?)Math.Clamp(AlignUp(segment.Start), x.MinStart, x.MaxStart))
            .FirstOrDefault(x => x != partition.Start);
    }

    /// <summary>
    /// Plan moves of existing partitions in order they can be executed, which is after partitions are deleted and
    /// shrunk and before they are expanded. Rigid disk block is expanded before and shrunk after moving partitions.
    /// </summary>
    public Result<IReadOnlyList<RdbPartitionMove>> PlanMoves() => RdbPartitionMovePlanner.Plan(
        _partitions.Where(x => x.IsExisting).Select(x => new RdbPartitionPosition(x.Number ?? 0,
            x.MovableStart ?? x.Start, x.Start, Math.Min(x.Size, x.ResizableSize ?? x.Size))),
        UsableStart, Math.Min(DiskSize, Math.Max(UsableEnd, OriginalUsableEnd)), Alignment);

    /// <summary>
    /// Set size of new partition or existing partition, which can be resized, keeping its start, limited by free space
    /// following partition.
    /// </summary>
    public void SetSize(PartitionEntryViewModel partition, long size)
    {
        if (!partition.IsNew && !partition.CanResize) return;
        var upper = GetUpperBound(partition);
        var newEnd = partition.Start + Math.Max(AlignUp(size), GetMinSize(partition));
        SetRange(partition, partition.Start, Math.Min(newEnd, upper) - partition.Start);
    }

    /// <summary>
    /// Set free space preceding partition moving it. Size of new partitions is kept if possible and size of existing
    /// partitions is always kept.
    /// </summary>
    public void SetFreeSpacePreceding(PartitionEntryViewModel partition, long freeSpace)
    {
        if (!partition.CanMove) return;
        var (lower, upper) = GetBounds(partition);
        var minStart = AlignUp(lower);
        var maxStart = AlignDown(upper - (partition.IsNew ? MinPartitionSize : partition.Size));
        if (maxStart < minStart) return;
        var newStart = Math.Clamp(AlignNearest(lower + Math.Max(0, freeSpace)), minStart, maxStart);
        var newEnd = Math.Min(newStart + partition.Size, upper);
        SetRange(partition, newStart, newEnd - newStart);
    }

    /// <summary>
    /// Set free space following new partition or existing partition, which can be resized, changing its size.
    /// </summary>
    public void SetFreeSpaceFollowing(PartitionEntryViewModel partition, long freeSpace)
    {
        if (!partition.IsNew && !partition.CanResize) return;
        var upper = GetUpperBound(partition);
        var minEnd = partition.Start + GetMinSize(partition);
        if (upper < minEnd) return;
        var newEnd = freeSpace <= 0 ? upper : AlignNearest(upper - freeSpace);
        newEnd = Math.Clamp(newEnd, minEnd, upper);
        SetRange(partition, partition.Start, newEnd - partition.Start);
    }

    /// <summary>
    /// Get upper bound for end of partition. Existing partitions can only be resized to whole cylinders.
    /// </summary>
    private long GetUpperBound(PartitionEntryViewModel partition)
    {
        var (_, upper) = GetBounds(partition);
        return partition.IsExisting ? AlignDown(upper) : upper;
    }

    /// <summary>
    /// Restore state of partition, e.g. when editing partition is cancelled.
    /// </summary>
    public void RestorePartition(PartitionEntryViewModel partition, PartitionEntryState state)
    {
        if (!_partitions.Contains(partition)) return;
        partition.RestoreState(state);
        SetRange(partition, state.Start, state.Size);
    }

    /// <summary>
    /// Create plan with changes to apply. Formatting master boot record partition requiring a type change deletes
    /// and adds partition again at same position, as partition type can't be changed.
    /// </summary>
    public PartitionPlan CreatePlan(string path) => new()
    {
        Path = path,
        TableType = TableType,
        Initialize = IsInitialize,
        KeepMasterBootRecord = KeepMasterBootRecord,
        RdbBlockLo = RdbBlockLo,
        RdbSize = RdbSize,
        ResizeRdbSize = IsRdbResized ? UsableEnd : null,
        IsRdbShrunk = IsRdbShrunk,
        DiskSize = DiskSize,
        CylinderSize = IsRdb ? Alignment : SectorSize,
        DeletePartitionNumbers = _deletedPartitions
            .Concat(_partitions.Where(x => x.RequiresTypeChange))
            .Where(x => x.Number.HasValue)
            .Select(x => x.Number!.Value)
            .ToList(),
        AddPartitions = _partitions.Where(x => x.IsNew || x.RequiresTypeChange).Select(ToPlannedPartition).ToList(),
        FormatPartitions = _partitions.Where(x => x.IsExisting && x.FormatRequested && !x.RequiresTypeChange)
            .Select(ToPlannedPartition).ToList(),
        MovePartitions = (PlanMoves().Value ?? [])
            .Select(x => new PlannedPartitionMove { Number = x.Number, StartOffset = x.StartOffset })
            .ToList(),
        ResizePartitions = _partitions.Where(x => x is { IsResized: true, Number: not null })
            .Select(x => new PlannedPartitionResize
            {
                Number = x.Number!.Value,
                Size = x.Size,
                IsExpanded = x.IsExpanded
            }).ToList(),
        UpdatePartitions = _partitions.Select(x => x.GetRdbUpdate()).OfType<PlannedPartitionUpdate>().ToList(),
        UpdateFileSystems = _fileSystems.Where(x => x.IsUpdated).Select(x => new PlannedFileSystemUpdate
        {
            Number = x.Number!.Value,
            DosType = x.IsDosTypeChanged ? x.DosType : null,
            Name = x.IsNameChanged ? x.Name : null,
            Path = x.IsDataReplaced ? x.Path : null,
            Version = x.IsVersionChanged ? (int?)x.VersionNumber : null,
            Revision = x.IsVersionChanged ? (int?)x.RevisionNumber : null
        }).ToList(),
        DeleteFileSystemNumbers = GetFileSystemsToDelete(_deletedFileSystems).Select(x => x.Number!.Value).ToList(),
        AddFileSystems = _fileSystems.Where(x => x.IsNew).Select(x => new PlannedFileSystem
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

    // ─── File systems ─────────────────────────────────────────────────────────

    /// <summary>
    /// Set file systems of rigid disk block edited in file systems dialog.
    /// </summary>
    public void SetFileSystems(IEnumerable<RdbFileSystemEntry> fileSystems,
        IEnumerable<RdbFileSystemEntry> deletedFileSystems)
    {
        var updatedFileSystems = fileSystems.ToList();
        var updatedDeletedFileSystems = deletedFileSystems.Where(x => x.IsExisting).ToList();
        _fileSystems.Clear();
        _fileSystems.AddRange(updatedFileSystems);
        _deletedFileSystems.Clear();
        _deletedFileSystems.AddRange(updatedDeletedFileSystems);
        OnChanged();
    }

    /// <summary>
    /// Get file system in rigid disk block with dos type, e.g. PDS3. Returns null, if rigid disk block doesn't have a
    /// file system with dos type.
    /// </summary>
    public RdbFileSystemEntry? FindFileSystem(string dosType) => _fileSystems.FirstOrDefault(x =>
        string.Equals(x.DosType, dosType, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Add new file system to rigid disk block, e.g. imported for a new partition in partition dialog.
    /// </summary>
    public void AddFileSystem(RdbFileSystemEntry fileSystem)
    {
        _fileSystems.Add(fileSystem);
        OnChanged();
    }

    /// <summary>
    /// Remove new file system from rigid disk block, which hasn't been added yet.
    /// </summary>
    public void RemoveFileSystem(RdbFileSystemEntry fileSystem)
    {
        if (fileSystem.IsNew && _fileSystems.Remove(fileSystem))
            OnChanged();
    }

    /// <summary>
    /// Dos types for new rigid disk block partitions, which are dos types of file systems in rigid disk block showing
    /// their names. PFS3 and PDS3 are also available without a file system in rigid disk block, if pfs3aio is
    /// downloaded from aminet.net, and SFS0 is available, if SmartFilesystem is downloaded from aminet.net.
    /// </summary>
    public List<PartitionTypeOption> GetDosTypeOptions(bool downloadPfs3Aio, bool downloadSmartFileSystem)
    {
        var common = PartitionTypes.RdbOptions.Where(x => !x.IsCustom)
            .Select(x => (Option: x, FileSystem: FindFileSystem(x.Value)))
            .Where(x => x.FileSystem != null ||
                        (downloadPfs3Aio && PartitionFileSystems.IsPfs3(x.Option.Value.ToLowerInvariant())) ||
                        (downloadSmartFileSystem && PartitionFileSystems.IsSmartFileSystem(x.Option.Value)))
            .Select(x => new PartitionTypeOption
            {
                Title = x.FileSystem == null
                    ? $"{x.Option.Title}, download from aminet.net"
                    : $"{x.Option.Title}, {FormatFileSystemName(x.FileSystem)}",
                Value = x.Option.Value
            });
        var other = _fileSystems
            .Where(x => x.DosType.Length == 4 &&
                        PartitionTypes.RdbOptions.All(o => !string.Equals(o.Value, x.DosType,
                            StringComparison.OrdinalIgnoreCase)))
            .GroupBy(x => x.DosType.ToUpperInvariant())
            .Select(x => new PartitionTypeOption
            {
                Title = $"{PartitionFileSystems.FormatDosType(x.Key)}, {FormatFileSystemName(x.First())}",
                Value = x.Key
            });
        return common.Concat(other).ToList();
    }

    /// <summary>
    /// Format name of file system with version and whether it's new, e.g. pfs3aio 19.2 in Rigid Disk Block.
    /// </summary>
    public static string FormatFileSystemName(RdbFileSystemEntry fileSystem)
    {
        var name = string.IsNullOrWhiteSpace(fileSystem.Name) ? "file system" : fileSystem.Name;
        var version = string.IsNullOrWhiteSpace(fileSystem.Version) ? string.Empty : $" {fileSystem.Version}";
        return fileSystem.IsExisting
            ? $"{name}{version} in Rigid Disk Block"
            : $"{name}{version} (new)";
    }

    /// <summary>
    /// Existing file systems deleted, which are not replaced by a new file system with same dos type. Adding a file
    /// system replaces existing file system with same dos type, so file systems used by partitions can be replaced.
    /// </summary>
    private IEnumerable<RdbFileSystemEntry> GetFileSystemsToDelete(IEnumerable<RdbFileSystemEntry> deletedFileSystems,
        IEnumerable<RdbFileSystemEntry>? fileSystems = null)
    {
        var newDosTypes = (fileSystems ?? _fileSystems).Where(x => x.IsNew).Select(x => x.DosType)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return deletedFileSystems.Where(x => x.IsExisting && !newDosTypes.Contains(x.OriginalDosType));
    }

    /// <summary>
    /// Validate file systems of rigid disk block. File systems edited in file systems dialog are validated, if set.
    /// </summary>
    public List<string> ValidateFileSystems(IReadOnlyList<RdbFileSystemEntry>? fileSystems = null,
        IReadOnlyList<RdbFileSystemEntry>? deletedFileSystems = null)
    {
        fileSystems ??= _fileSystems;
        deletedFileSystems ??= _deletedFileSystems;
        var errors = new List<string>();

        foreach (var fileSystem in fileSystems.Where(x => x.IsNew || x.IsUpdated))
        {
            var title = FormatFileSystemTitle(fileSystem);
            if (fileSystem.DosType.Length != 4)
                errors.Add($"DOS type '{fileSystem.DosType}' of {title} must be 4 characters, e.g. PDS3 or DOS3");

            if (fileSystem.IsFromMedia && string.IsNullOrWhiteSpace(fileSystem.Name))
                errors.Add($"Name of {title} is required to find it in media");

            if (fileSystem.IsNew && !fileSystem.IsClone && string.IsNullOrWhiteSpace(fileSystem.Path))
                errors.Add(fileSystem.IsFromMedia
                    ? $"Path to media is required for {title}"
                    : $"Path to file system file is required for {title}");

            if (fileSystem.HasSourceError)
                errors.Add($"{title}: {fileSystem.SourceError}");

            if (fileSystem.IsFromFile && fileSystem.Size > RdbFileSystemEntry.MaxFileSystemSize)
                errors.Add(
                    $"File system file of {title} is larger than max size {MediaOptions.FormatBytes(RdbFileSystemEntry.MaxFileSystemSize)}");

            if (fileSystem.RequiresManualVersion &&
                (!fileSystem.VersionNumber.HasValue || !fileSystem.RevisionNumber.HasValue))
                errors.Add($"Version and revision are required for {title}, as file system file has no version string");
            else if (fileSystem.VersionNumber.HasValue != fileSystem.RevisionNumber.HasValue ||
                     (fileSystem.IsVersionChanged && !fileSystem.VersionNumber.HasValue))
                errors.Add($"Version and revision are both required for {title}");
        }

        foreach (var dosType in fileSystems
                     .Where(x => x.DosType.Length > 0)
                     .GroupBy(x => x.DosType, StringComparer.OrdinalIgnoreCase)
                     .Where(x => x.Count() > 1)
                     .Select(x => x.Key))
            errors.Add(
                $"DOS type '{dosType}' is used by more than one file system. Change DOS type of a file system or delete the existing file system to replace it");

        // existing partitions use updated dos type of file system, when dos type of existing file system is updated
        var updatedDosTypes = fileSystems.Where(x => x.IsDosTypeChanged)
            .GroupBy(x => x.OriginalDosType, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().DosType, StringComparer.OrdinalIgnoreCase);
        var partitions = _partitions.Where(x => x.IsExisting && !string.IsNullOrEmpty(x.ExistingDosType)).ToList();
        foreach (var fileSystem in GetFileSystemsToDelete(deletedFileSystems, fileSystems))
        {
            var partition = partitions.FirstOrDefault(x => string.Equals(
                updatedDosTypes.GetValueOrDefault(x.ExistingDosType, x.ExistingDosType), fileSystem.OriginalDosType,
                StringComparison.OrdinalIgnoreCase));
            if (partition != null)
                errors.Add(
                    $"File system #{fileSystem.Number} ({fileSystem.OriginalDosType}) can't be deleted, as it's used by partition #{partition.Number} {partition.DeviceName}. Delete the partition or add a file system with DOS type {fileSystem.OriginalDosType} to replace it");
        }

        return errors.Select(x => $"{char.ToUpperInvariant(x[0])}{x[1..]}").ToList();
    }

    /// <summary>
    /// Format file system for messages, e.g. file system #1 (PDS3) or new file system (PDS3).
    /// </summary>
    public static string FormatFileSystemTitle(RdbFileSystemEntry fileSystem) => fileSystem.IsExisting
        ? $"file system #{fileSystem.Number} ({fileSystem.DosType})"
        : $"new file system ({fileSystem.DosType})";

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

    private void SetRange(PartitionEntryViewModel partition, long start, long size)
    {
        if (partition.Start == start && partition.Size == size) return;
        partition.SetRange(start, size);
        _partitions.Sort((a, b) => a.Start.CompareTo(b.Start));
        OnChanged();
    }

    private void AddEntry(PartitionEntryViewModel entry)
    {
        _partitions.Add(entry);
        _partitions.Sort((a, b) => a.Start.CompareTo(b.Start));
        entry.PropertyChanged += OnPartitionPropertyChanged;
    }

    private string GetNextDeviceName()
    {
        var names = _partitions.Select(x => x.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var number = 0;
        while (names.Contains($"DH{number}"))
            number++;
        return $"DH{number}";
    }

    private string GetNextWorkLabel()
    {
        var labels = _partitions.Select(x => x.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!labels.Contains("Work"))
            return "Work";
        var number = 2;
        while (labels.Contains($"Work{number}"))
            number++;
        return $"Work{number}";
    }

    // range changes are raised by layout, so a resize raises changed once. min size doesn't change layout
    private void OnPartitionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PartitionEntryViewModel.Start) or nameof(PartitionEntryViewModel.Size)
            or nameof(PartitionEntryViewModel.End) or nameof(PartitionEntryViewModel.MinSize))
            return;

        // partitions to format keep their size, unless space after a shrunk partition is used by another partition.
        // partition is then shrunk before it's formatted
        if (e.PropertyName == nameof(PartitionEntryViewModel.FormatRequested) &&
            sender is PartitionEntryViewModel { FormatRequested: true, ResizableSize: { } size } partition &&
            partition.Start + size <= GetBounds(partition).Upper)
            partition.SetRange(partition.Start, size);

        OnChanged();
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}

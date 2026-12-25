using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Hst.Core;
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
public partial class PartitionLayout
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
        FileSystems.Changed += (_, _) => OnChanged();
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
                                                   x.IsVolumeRenamed || x.HasRdbChanges) ||
                              FileSystems.HasChanges;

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


    public IReadOnlyList<PartitionEntryViewModel> Partitions => _partitions;
    public IReadOnlyList<PartitionEntryViewModel> DeletedPartitions => _deletedPartitions;

    /// <summary>
    /// File systems in rigid disk block, existing file systems not deleted and new file systems to add or import,
    /// and existing file systems to delete.
    /// </summary>
    public RdbFileSystems FileSystems { get; } = new();


    public bool CanAddPartition => HasPartitionTable && _partitions.Count < MaxPartitions;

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
        FileSystems.Adopt(other.FileSystems);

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
            ? $"{PartitionTableNames.GetName(TableType)} partition (new)"
            : $"{PartitionTableNames.GetName(TableType)} partition #{x.Number}", TableType));


    /// <summary>
    /// Name of partition table, e.g. Rigid Disk Block.
    /// </summary>
    public string TableTypeName => PartitionTableNames.GetName(TableType);

    /// <summary>
    /// Size of partition table. Size of rigid disk block is the cylinders it uses, other partition tables use the
    /// whole disk.
    /// </summary>
    public long TableSize => IsRdb ? Math.Min(UsableEnd, DiskSize) : DiskSize;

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
            entry.PartitionTypeOptions = FileSystems.GetDosTypeOptions(downloadPfs3Aio, downloadSmartFileSystem);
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
            entry.PartitionTypeOptions = FileSystems.GetDosTypeOptions(downloadPfs3Aio, downloadSmartFileSystem);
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

            // volume name of existing partition can be longer than file system clone is formatted with supports
            var maxLabelLength = entry.FileSystem == "ntfs" ? 32 : 11;
            entry.Label = string.IsNullOrWhiteSpace(source.Label) || source.Label.Length > maxLabelLength
                ? "Empty"
                : source.Label;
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
    /// Validate file systems of rigid disk block, including file systems to delete used by existing partitions.
    /// File systems edited in file systems dialog are validated, if set.
    /// </summary>
    public List<string> ValidateFileSystems(IReadOnlyList<RdbFileSystemEntry>? fileSystems = null,
        IReadOnlyList<RdbFileSystemEntry>? deletedFileSystems = null) =>
        FileSystems.Validate(_partitions, fileSystems, deletedFileSystems);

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

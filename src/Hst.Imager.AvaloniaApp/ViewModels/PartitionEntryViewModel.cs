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
using Hst.Imager.Core.FileSystems.VolumeNames;
using ReactiveUI;
using ReactiveUI.Reactive;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// Partition in partition layout, either an existing partition read from disk or a new partition to add.
/// </summary>
public class PartitionEntryViewModel : ReactiveObject
{
    private long _start;
    private long _size;
    private string _fileSystem = string.Empty;
    private string _partitionType = string.Empty;
    private bool _isCustomPartitionType;
    private string _customPartitionTypeText = string.Empty;
    private string _label = string.Empty;
    private string _deviceName = string.Empty;
    private bool _bootable;
    private bool _formatRequested;
    private bool _isCut;
    private int _clusterSize = ClusterSizeOptions.Auto;
    private List<PartitionTypeOption> _partitionTypeOptions;
    private RdbPropertiesText _rdb = RdbPropertiesText.From(RdbPartitionProperties.Default);

    public PartitionEntryViewModel(PartitionTableType tableType, bool isNew)
    {
        TableType = tableType;
        IsNew = isNew;
        FileSystemOptions = PartitionFileSystems.GetOptions(tableType, isNew);
        _partitionTypeOptions = PartitionTypes.GetOptions(tableType);
    }

    public PartitionTableType TableType { get; }
    public bool IsNew { get; }
    public bool IsExisting => !IsNew;
    public bool IsRdb => TableType == PartitionTableType.RigidDiskBlock;
    public bool IsMbr => TableType == PartitionTableType.MasterBootRecord;

    /// <summary>
    /// Partition number of existing partition.
    /// </summary>
    public int? Number { get; init; }

    /// <summary>
    /// File system or type of existing partition read from disk.
    /// </summary>
    public string ExistingFileSystem { get; init; } = string.Empty;

    public long? UsedSize { get; init; }

    /// <summary>
    /// Size of existing partition, which can be resized including its file system. Null, if partition can't be resized.
    /// </summary>
    public long? ResizableSize { get; init; }

    /// <summary>
    /// End of existing partition can be changed. Formatting a partition erases its file system, so it isn't resized.
    /// </summary>
    public bool CanResize => ResizableSize.HasValue && !_formatRequested;

    public bool IsResized => ResizableSize.HasValue && _size != ResizableSize;
    public bool IsExpanded => IsResized && _size > ResizableSize;
    public bool IsShrunk => IsResized && _size < ResizableSize;

    /// <summary>
    /// Start on disk of existing partition, which can be moved including its data. Null, if partition can't be moved.
    /// </summary>
    public long? MovableStart { get; init; }

    /// <summary>
    /// New partitions and existing partitions, which aren't formatted, can be moved.
    /// </summary>
    public bool CanMove => IsNew || (MovableStart.HasValue && !_formatRequested);

    /// <summary>
    /// Existing partition is moved from its start on disk.
    /// </summary>
    public bool IsMoved => MovableStart.HasValue && _start != MovableStart;

    /// <summary>
    /// Partition is cut and is moved, when it's pasted in unallocated space.
    /// </summary>
    public bool IsCut
    {
        get => _isCut;
        set => this.RaiseAndSetIfChanged(ref _isCut, value);
    }

    /// <summary>
    /// Min size existing partition can be resized to, which depends on files in it. Null, until it's calculated.
    /// </summary>
    public long? MinSize { get; private set; }

    /// <summary>
    /// Error from calculating min size, e.g. when file system has errors.
    /// </summary>
    public string? MinSizeError { get; private set; }

    /// <summary>
    /// Existing partition can be resized and its min size isn't calculated.
    /// </summary>
    public bool IsMinSizeUnknown => CanResize && MinSize == null && MinSizeError == null;

    public void SetMinSize(long? minSize, string? error)
    {
        MinSize = minSize;
        MinSizeError = error;
        this.RaisePropertyChanged(nameof(MinSize));
    }

    /// <summary>
    /// Bios type of existing master boot record partition.
    /// </summary>
    public int? ExistingBiosType { get; init; }

    /// <summary>
    /// Dos type of existing rigid disk block partition without backslash, e.g. PFS3.
    /// </summary>
    public string ExistingDosType { get; init; } = string.Empty;

    /// <summary>
    /// Partition type of existing partition in format used for new partitions, e.g. 0x0c for master boot record,
    /// guid for guid partition table and dos type for rigid disk block.
    /// </summary>
    public string ExistingPartitionType { get; init; } = string.Empty;

    /// <summary>
    /// Device name of existing rigid disk block partition read from disk.
    /// </summary>
    public string ExistingDeviceName { get; init; } = string.Empty;

    /// <summary>
    /// Bootable of existing rigid disk block partition read from disk.
    /// </summary>
    public bool ExistingBootable { get; init; }

    /// <summary>
    /// Volume name of existing partition read from disk. Null, if volume name can't be changed without formatting
    /// partition, e.g. partition isn't formatted or its file system isn't supported.
    /// </summary>
    public string? ExistingVolumeName { get; init; }

    /// <summary>
    /// Volume name of existing partition can be changed without formatting it.
    /// </summary>
    public bool CanRenameVolume => IsExisting && ExistingVolumeName != null && !_formatRequested;

    /// <summary>
    /// Volume name of existing partition is changed without formatting it.
    /// </summary>
    public bool IsVolumeRenamed => CanRenameVolume && _label != ExistingVolumeName &&
                                   NewVolumeName != ExistingVolumeName;

    /// <summary>
    /// Volume name as it's stored in file system, e.g. uppercase for FAT file systems.
    /// </summary>
    public string NewVolumeName => !IsRdb && VolumeNames.Normalize(ExistingFileSystem, _label) is { IsSuccess: true } result
        ? result.Value
        : _label;

    /// <summary>
    /// Error for changed volume name of existing partition or null, if it's valid.
    /// </summary>
    public string? VolumeNameError => !IsVolumeRenamed
        ? null
        : IsRdb
            ? AmigaVolumeNames.Validate(_label).Error?.Message
            : VolumeNames.Normalize(ExistingFileSystem, _label).Error?.Message;

    /// <summary>
    /// Properties of existing rigid disk block partition read from disk.
    /// </summary>
    public RdbPartitionProperties? ExistingRdbProperties { get; init; }

    /// <summary>
    /// Formatting existing master boot record partition with file system requires changing its bios type,
    /// e.g. from NTFS to FAT32.
    /// </summary>
    public bool RequiresTypeChange => IsExisting && IsMbr && _formatRequested &&
                                      ExistingBiosType != PartitionFileSystems.GetMbrBiosType(_fileSystem);

    /// <summary>
    /// Formatting existing rigid disk block partition changes its dos type, e.g. from DOS3 to PDS3.
    /// </summary>
    public bool IsRdbDosTypeChanged => IsRdb && IsExisting && _formatRequested &&
                                       !string.Equals(PartitionType, ExistingDosType,
                                           StringComparison.OrdinalIgnoreCase);

    public List<SelectOption> FileSystemOptions { get; }

    public long Start => _start;
    public long Size => _size;
    public long End => _start + _size;

    /// <summary>
    /// File system partition is formatted with. Dos type in lowercase for rigid disk block partitions, e.g. pds3.
    /// </summary>
    public string FileSystem
    {
        get => _fileSystem;
        set
        {
            var fileSystemChanged = _fileSystem != value;
            this.RaiseAndSetIfChanged(ref _fileSystem, value);
            this.RaisePropertyChanged(nameof(FileSystemOption));

            // cluster sizes depends on file system, so cluster size is reset to auto when file system is changed
            if (fileSystemChanged)
                ClusterSize = ClusterSizeOptions.Auto;
            if (IsRdb)
            {
                this.RaisePropertyChanged(nameof(PartitionType));
                this.RaisePropertyChanged(nameof(PartitionTypeOption));
                this.RaisePropertyChanged(nameof(CustomPartitionType));
            }
            RaiseTypeChanged();
        }
    }

    /// <summary>
    /// File system selected in partition dialog. Partition type of new master boot record and guid partition is
    /// changed to default partition type of file system, if selected partition type doesn't support file system.
    /// </summary>
    public SelectOption? FileSystemOption
    {
        get => FileSystemOptions.FirstOrDefault(x => x.Value == _fileSystem);
        set
        {
            if (value == null || value.Value == _fileSystem)
                return;
            FileSystem = value.Value;
            if (!IsNew || IsRdb || _isCustomPartitionType || value.Value == PartitionFileSystems.None)
                return;
            var option = _partitionTypeOptions.FirstOrDefault(x => !x.IsCustom && x.Value == _partitionType);
            if (option == null || !option.FileSystems.Contains(value.Value))
                PartitionType = PartitionTypes.GetDefault(TableType, value.Value);
        }
    }

    /// <summary>
    /// Partition type of new partition, which is bios type for master boot record, e.g. 0x0c, guid for guid partition
    /// table and dos type for rigid disk block, e.g. PDS3. Dos type is file system of rigid disk block partitions.
    /// </summary>
    public string PartitionType
    {
        get => IsRdb ? _fileSystem.ToUpperInvariant() : _partitionType;
        set
        {
            if (IsRdb)
            {
                FileSystem = value.ToLowerInvariant();
                return;
            }

            this.RaiseAndSetIfChanged(ref _partitionType, value);
            this.RaisePropertyChanged(nameof(PartitionTypeOption));
            this.RaisePropertyChanged(nameof(CustomPartitionType));
            RaiseTypeChanged();
        }
    }

    /// <summary>
    /// Common partition types to select. Rigid disk block partitions also list dos types of file systems in rigid
    /// disk block.
    /// </summary>
    public List<PartitionTypeOption> PartitionTypeOptions
    {
        get => _partitionTypeOptions;
        set
        {
            this.RaiseAndSetIfChanged(ref _partitionTypeOptions, value);
            this.RaisePropertyChanged(nameof(PartitionTypeOption));
            this.RaisePropertyChanged(nameof(DialogError));
            this.RaisePropertyChanged(nameof(HasDialogError));
            this.RaisePropertyChanged(nameof(HasError));
        }
    }

    /// <summary>
    /// Partition type selected in partition dialog. File system of new master boot record and guid partition is
    /// changed to first file system supported by partition type or none, if partition type isn't formatted.
    /// </summary>
    public PartitionTypeOption? PartitionTypeOption
    {
        get => _isCustomPartitionType
            ? _partitionTypeOptions.FirstOrDefault(x => x.IsCustom)
            : _partitionTypeOptions.FirstOrDefault(x => !x.IsCustom && string.Equals(x.Value, PartitionType,
                  StringComparison.OrdinalIgnoreCase))
              ?? _partitionTypeOptions.FirstOrDefault(x => x.IsCustom);
        set
        {
            if (value == null)
                return;

            // partition type is kept, when switching to enter it manually
            if (value.IsCustom && !_isCustomPartitionType)
                _customPartitionTypeText = PartitionType;
            IsCustomPartitionType = value.IsCustom;
            if (value.IsCustom)
            {
                this.RaisePropertyChanged();
                this.RaisePropertyChanged(nameof(CustomPartitionType));
                return;
            }

            PartitionType = value.Value;
            if (!IsRdb && !value.FileSystems.Contains(_fileSystem))
                FileSystem = value.FileSystems.FirstOrDefault() ?? PartitionFileSystems.None;
        }
    }

    /// <summary>
    /// Partition type is entered manually instead of selected from common partition types.
    /// </summary>
    public bool IsCustomPartitionType
    {
        get => _isCustomPartitionType;
        private set => this.RaiseAndSetIfChanged(ref _isCustomPartitionType, value);
    }

    /// <summary>
    /// Partition type entered manually. Text is kept as entered, so it isn't changed while typing, and partition
    /// type is set to normalized value, when it's valid.
    /// </summary>
    public string CustomPartitionType
    {
        get => _isCustomPartitionType ? _customPartitionTypeText : PartitionType;
        set
        {
            _customPartitionTypeText = value;
            PartitionType = PartitionTypes.Validate(TableType, value) == null
                ? PartitionTypes.Normalize(TableType, value)
                : value.Trim();
        }
    }

    public string PartitionTypeLabel => IsRdb ? "DOS type" : "Partition type";

    public string CustomPartitionTypeLabel => TableType switch
    {
        PartitionTableType.MasterBootRecord => "Bios type (hex)",
        PartitionTableType.GuidPartitionTable => "Partition type guid",
        _ => "DOS type (4 characters)"
    };

    /// <summary>
    /// Error for invalid partition type of new partition or null, if it's valid.
    /// </summary>
    public string? PartitionTypeError => IsNew ? PartitionTypes.Validate(TableType, PartitionType) : null;

    public bool HasPartitionTypeError => PartitionTypeError != null;

    /// <summary>
    /// Error for partition type shown in partition dialog or null, if it's valid. Dos type of new rigid disk block
    /// partition and changed dos type of formatted rigid disk block partition must be one of the dos types available,
    /// which are dos types of file systems in rigid disk block. Formatting with unchanged dos type is always allowed.
    /// </summary>
    public string? DialogError => IsNew && IsRdb && _partitionTypeOptions.Count == 0
        ? "Rigid Disk Block doesn't have any file systems. Add a file system to Rigid Disk Block or check download pfs3aio or SmartFilesystem from aminet.net to add a partition."
        : (IsNew && IsRdb || IsRdbDosTypeChanged) && PartitionTypeOption == null
            ? $"Rigid Disk Block doesn't have a file system with DOS type {PartitionFileSystems.FormatDosType(PartitionType)}."
            : PartitionTypeError ?? VolumeNameError;

    public bool HasDialogError => DialogError != null;

    /// <summary>
    /// File system displayed, which is the new file system for new or formatted partitions and partition type for new
    /// partitions, which aren't formatted.
    /// </summary>
    public string FileSystemDisplay => IsPiStorm
        ? "PiStorm RDB"
        : IsNew && !IsFormattable
            ? PartitionTypes.GetTitle(TableType, PartitionType)
            : IsNew || (_formatRequested && !IsRdb) || IsRdbDosTypeChanged
                ? PartitionFileSystems.GetTitle(_fileSystem)
                : ExistingFileSystem;

    /// <summary>
    /// Partition type can be selected for new partitions and dos type for existing rigid disk block partitions, which
    /// are formatted.
    /// </summary>
    public bool CanEditPartitionType => IsNew || (IsRdb && _formatRequested);

    /// <summary>
    /// New master boot record partition with bios type 0x76 or guid partition with partition type guid
    /// 3F82EEBC-87C9-4097-8165-89D6540557C0 is a PiStorm partition containing a rigid disk block, which isn't
    /// formatted.
    /// </summary>
    public bool IsPiStorm => IsNew && PartitionTypes.IsPiStorm(TableType, _partitionType);

    /// <summary>
    /// New partition is formatted with a file system. Rigid disk block partitions can only be formatted with fast file
    /// system, pfs3 and smart file system, master boot record and guid partitions are formatted, unless no file system is selected.
    /// </summary>
    public bool IsFormattable => IsRdb
        ? PartitionFileSystems.IsRdbFormattable(_fileSystem)
        : !IsPiStorm && _fileSystem != PartitionFileSystems.None;

    /// <summary>
    /// Volume name.
    /// </summary>
    public string Label
    {
        get => _label;
        set
        {
            // text box sets null, when it's cleared
            this.RaiseAndSetIfChanged(ref _label, value ?? string.Empty);
            this.RaisePropertyChanged(nameof(DialogError));
            this.RaisePropertyChanged(nameof(HasDialogError));
            this.RaisePropertyChanged(nameof(HasError));
        }
    }

    /// <summary>
    /// Device name for rigid disk block partitions, e.g. DH0.
    /// </summary>
    public string DeviceName
    {
        get => _deviceName;
        set => this.RaiseAndSetIfChanged(ref _deviceName, value);
    }

    /// <summary>
    /// Active for master boot record and bootable for rigid disk block partitions.
    /// </summary>
    public bool Bootable
    {
        get => _bootable;
        set => this.RaiseAndSetIfChanged(ref _bootable, value);
    }

    /// <summary>
    /// Format existing partition.
    /// </summary>
    public bool FormatRequested
    {
        get => _formatRequested;
        set
        {
            var isChanged = _formatRequested != value;
            this.RaiseAndSetIfChanged(ref _formatRequested, value);
            if (value)
                IsCut = false;

            // dos type of existing rigid disk block partition can only be changed, when it's formatted
            if (!value && IsRdb && IsExisting)
            {
                IsCustomPartitionType = false;
                FileSystem = ExistingDosType.ToLowerInvariant();
            }
            if (value && string.IsNullOrWhiteSpace(_label))
                Label = "Empty";

            // volume name entered for formatting partition isn't used to rename it, when it's not formatted
            if (isChanged && !value && ExistingVolumeName != null)
                Label = ExistingVolumeName;
            this.RaisePropertyChanged(nameof(CanEditFileSystem));
            this.RaisePropertyChanged(nameof(CanEditLabel));
            this.RaisePropertyChanged(nameof(FileSystemDisplay));
            this.RaisePropertyChanged(nameof(CanEditRdbFileSystemProperties));
            this.RaisePropertyChanged(nameof(ShowClusterSize));
            this.RaisePropertyChanged(nameof(CanResize));
            this.RaisePropertyChanged(nameof(CanMove));
            this.RaisePropertyChanged(nameof(CanEditPartitionType));
            RaiseTypeChanged();

            // file system properties of existing partition can only be changed, when it's formatted
            if (!value && ExistingRdbProperties is { } existing)
            {
                FileSystemBlockSize = existing.FileSystemBlockSize;
                Reserved = existing.Reserved.ToString();
                PreAlloc = existing.PreAlloc.ToString();
            }
        }
    }

    // ─── Rigid disk block properties ──────────────────────────────────────────

    /// <summary>
    /// File system block sizes, which can be selected for rigid disk block partitions.
    /// </summary>
    public static IReadOnlyList<int> FileSystemBlockSizes { get; } = [512, 1024, 2048, 4096, 8192, 16384, 32768];

    /// <summary>
    /// Number of buffers used by file system.
    /// </summary>
    public string Buffers
    {
        get => _rdb.Buffers;
        set => SetRdb(_rdb with { Buffers = value });
    }

    /// <summary>
    /// Max transfer in bytes as hex, e.g. 0x1FE00, or integer value.
    /// </summary>
    public string MaxTransfer
    {
        get => _rdb.MaxTransfer;
        set => SetRdb(_rdb with { MaxTransfer = value });
    }

    /// <summary>
    /// Address mask as hex, e.g. 0x7FFFFFFE, or integer value.
    /// </summary>
    public string Mask
    {
        get => _rdb.Mask;
        set => SetRdb(_rdb with { Mask = value });
    }

    public string BootPriority
    {
        get => _rdb.BootPriority;
        set => SetRdb(_rdb with { BootPriority = value });
    }

    public bool NoMount
    {
        get => _rdb.NoMount;
        set => SetRdb(_rdb with { NoMount = value });
    }

    /// <summary>
    /// Blocks reserved at start of partition.
    /// </summary>
    public string Reserved
    {
        get => _rdb.Reserved;
        set => SetRdb(_rdb with { Reserved = value });
    }

    /// <summary>
    /// Blocks reserved at end of partition.
    /// </summary>
    public string PreAlloc
    {
        get => _rdb.PreAlloc;
        set => SetRdb(_rdb with { PreAlloc = value });
    }

    public int FileSystemBlockSize
    {
        get => _rdb.FileSystemBlockSize;
        set => SetRdb(_rdb with { FileSystemBlockSize = value });
    }

    /// <summary>
    /// Properties of rigid disk block partition or null, if a property entered is invalid.
    /// </summary>
    public RdbPartitionProperties? RdbProperties => _rdb.Parse();

    /// <summary>
    /// Error for invalid rigid disk block property or null, if they are valid.
    /// </summary>
    public string? RdbPropertiesError => IsRdb ? _rdb.Validate() : null;

    public bool HasRdbPropertiesError => RdbPropertiesError != null;

    /// <summary>
    /// Partition has errors preventing partition dialog from being closed with OK.
    /// </summary>
    public bool HasError => HasDialogError || HasRdbPropertiesError;

    /// <summary>
    /// Existing rigid disk block partition has changed device name, bootable or properties. File system properties
    /// block size, reserved and pre alloc are only changed, when partition is formatted.
    /// </summary>
    public bool HasRdbChanges => GetRdbUpdate() != null;

    /// <summary>
    /// Get update of existing rigid disk block partition with changed properties only or null, if partition isn't
    /// changed.
    /// </summary>
    public PlannedPartitionUpdate? GetRdbUpdate()
    {
        if (!IsRdb || IsNew || Number == null || ExistingRdbProperties is not { } existing ||
            RdbProperties is not { } properties)
            return null;

        var update = new PlannedPartitionUpdate
        {
            Number = Number.Value,
            DosType = IsRdbDosTypeChanged ? PartitionType : null,
            DeviceName =!string.Equals(_deviceName, ExistingDeviceName, StringComparison.OrdinalIgnoreCase)
                ? _deviceName
                : null,
            Bootable = _bootable != ExistingBootable ? _bootable : null,
            BootPriority = properties.BootPriority != existing.BootPriority ? properties.BootPriority : null,
            NoMount = properties.NoMount != existing.NoMount ? properties.NoMount : null,
            Buffers = properties.Buffers != existing.Buffers ? properties.Buffers : null,
            MaxTransfer = properties.MaxTransfer != existing.MaxTransfer ? properties.MaxTransfer : null,
            Mask = properties.Mask != existing.Mask ? properties.Mask : null,
            Reserved = _formatRequested && properties.Reserved != existing.Reserved ? properties.Reserved : null,
            PreAlloc = _formatRequested && properties.PreAlloc != existing.PreAlloc ? properties.PreAlloc : null,
            FileSystemBlockSize = _formatRequested && properties.FileSystemBlockSize != existing.FileSystemBlockSize
                ? properties.FileSystemBlockSize
                : null
        };

        return update is
        {
            DosType: null, DeviceName: null, Bootable: null, BootPriority: null, NoMount: null, Buffers: null, MaxTransfer: null,
            Mask: null, Reserved: null, PreAlloc: null, FileSystemBlockSize: null
        }
            ? null
            : update;
    }

    /// <summary>
    /// Set rigid disk block properties, e.g. read from partition block of existing partition.
    /// </summary>
    public void SetRdbProperties(RdbPartitionProperties properties) => SetRdb(RdbPropertiesText.From(properties));

    private void SetRdb(RdbPropertiesText rdb)
    {
        if (rdb == _rdb)
            return;
        _rdb = rdb;
        this.RaisePropertyChanged(nameof(Buffers));
        this.RaisePropertyChanged(nameof(MaxTransfer));
        this.RaisePropertyChanged(nameof(Mask));
        this.RaisePropertyChanged(nameof(BootPriority));
        this.RaisePropertyChanged(nameof(NoMount));
        this.RaisePropertyChanged(nameof(Reserved));
        this.RaisePropertyChanged(nameof(PreAlloc));
        this.RaisePropertyChanged(nameof(FileSystemBlockSize));
        this.RaisePropertyChanged(nameof(RdbProperties));
        this.RaisePropertyChanged(nameof(RdbPropertiesError));
        this.RaisePropertyChanged(nameof(HasRdbPropertiesError));
        this.RaisePropertyChanged(nameof(HasError));
    }

    /// <summary>
    /// File system can be changed for new and formatted master boot record and guid partitions. File system of new
    /// rigid disk block partitions is their dos type and formatting rigid disk block partitions uses dos type of the
    /// partition.
    /// </summary>
    public bool CanEditFileSystem => !IsRdb && ((IsNew && !IsPiStorm) || _formatRequested);

    /// <summary>
    /// File system is shown for master boot record and guid partitions, except PiStorm partitions, and for existing
    /// rigid disk block partitions, which aren't formatted. Dos type is shown as partition type for new and formatted
    /// rigid disk block partitions.
    /// </summary>
    public bool ShowFileSystem => !IsPiStorm && !(IsRdb && CanEditPartitionType);

    /// <summary>
    /// Volume name can be changed for new and formatted partitions and for existing partitions with a file system
    /// supporting changing volume name.
    /// </summary>
    public bool CanEditLabel => (IsNew && IsFormattable) || _formatRequested || CanRenameVolume;

    /// <summary>
    /// Cluster size can be selected for new and formatted master boot record and guid partitions with FAT32 or exFAT
    /// file system.
    /// </summary>
    public bool ShowClusterSize => !IsRdb && ClusterSizeOptions.IsSupported(_fileSystem) &&
                                   ((IsNew && IsFormattable) || _formatRequested);

    /// <summary>
    /// Cluster size in bytes partition is formatted with, auto calculates optimal cluster size.
    /// </summary>
    public int ClusterSize
    {
        get => _clusterSize;
        set
        {
            this.RaiseAndSetIfChanged(ref _clusterSize, value);
            this.RaisePropertyChanged(nameof(ClusterSizeOption));
        }
    }

    /// <summary>
    /// Cluster sizes, which can be selected for file system.
    /// </summary>
    public List<SelectOption> ClusterSizeOptionList => ClusterSizeOptions.GetOptions(_fileSystem);

    /// <summary>
    /// Cluster size selected in partition dialog.
    /// </summary>
    public SelectOption? ClusterSizeOption
    {
        get => ClusterSizeOptionList.FirstOrDefault(x => ClusterSizeOptions.GetClusterSize(x) == _clusterSize);
        set
        {
            if (value == null)
                return;
            ClusterSize = ClusterSizeOptions.GetClusterSize(value);
        }
    }

    /// <summary>
    /// Device name, bootable and properties not affecting file system can be changed for new and existing rigid disk
    /// block partitions.
    /// </summary>
    public bool CanEditRdbProperties => IsRdb;

    /// <summary>
    /// File system block size, reserved and pre alloc blocks can be changed for new rigid disk block partitions and
    /// existing partitions, which are formatted.
    /// </summary>
    public bool CanEditRdbFileSystemProperties => IsRdb && (IsNew || _formatRequested);

    public bool CanEditActive => IsNew && IsMbr;

    /// <summary>
    /// Get editable state of partition, which can be restored when editing partition is cancelled.
    /// </summary>
    public PartitionEntryState GetState() =>
        new(_start, _size, _fileSystem, _partitionType, _isCustomPartitionType, _label, _deviceName, _bootable,
            _formatRequested, _rdb, _clusterSize);

    /// <summary>
    /// Restore editable state of partition except range, which is restored by partition layout.
    /// Label is restored after format requested, as requesting format sets an empty label.
    /// </summary>
    internal void RestoreState(PartitionEntryState state)
    {
        FormatRequested = state.FormatRequested;
        FileSystem = state.FileSystem;
        IsCustomPartitionType = state.IsCustomPartitionType;
        if (!IsRdb)
            PartitionType = state.PartitionType;
        _customPartitionTypeText = PartitionType;
        this.RaisePropertyChanged(nameof(CustomPartitionType));
        Label = state.Label;
        DeviceName = state.DeviceName;
        Bootable = state.Bootable;
        SetRdb(state.Rdb);
        ClusterSize = state.ClusterSize;
    }

    internal void SetRange(long start, long size)
    {
        if (_start == start && _size == size)
            return;
        _start = start;
        _size = size;
        this.RaisePropertyChanged(nameof(Start));
        this.RaisePropertyChanged(nameof(Size));
        this.RaisePropertyChanged(nameof(End));
    }

    private void RaiseTypeChanged()
    {
        this.RaisePropertyChanged(nameof(IsPiStorm));
        this.RaisePropertyChanged(nameof(IsFormattable));
        this.RaisePropertyChanged(nameof(IsRdbDosTypeChanged));
        this.RaisePropertyChanged(nameof(PartitionTypeError));
        this.RaisePropertyChanged(nameof(HasPartitionTypeError));
        this.RaisePropertyChanged(nameof(DialogError));
        this.RaisePropertyChanged(nameof(HasDialogError));
        this.RaisePropertyChanged(nameof(HasError));
        this.RaisePropertyChanged(nameof(CanEditFileSystem));
        this.RaisePropertyChanged(nameof(ShowFileSystem));
        this.RaisePropertyChanged(nameof(CanEditLabel));
        this.RaisePropertyChanged(nameof(FileSystemDisplay));
        this.RaisePropertyChanged(nameof(ShowClusterSize));
        this.RaisePropertyChanged(nameof(ClusterSizeOptionList));
        this.RaisePropertyChanged(nameof(ClusterSizeOption));
    }
}

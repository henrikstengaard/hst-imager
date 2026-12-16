using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Linq;
using System.Text;
using System.Threading.Tasks;
using Hst.Amiga.RigidDiskBlocks.Recovery;
using Hst.Imager.AvaloniaApp.Models;
using Hst.Imager.AvaloniaApp.Services;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Hst.Imager.Core.UaeMetadatas;
using ReactiveUI;
using ReactiveUI.Reactive;
using Unit = System.Reactive.Unit;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// Recovery action to run on target.
/// </summary>
public enum RecoveryAction
{
    Scan,
    Repair,
    Salvage
}

/// <summary>
/// Type of target to run recovery action on.
/// </summary>
public enum RecoveryTargetType
{
    Disk,
    PartitionTable,
    FileSystem
}

public class RecoveryActionOption
{
    public string Title { get; init; } = string.Empty;
    public RecoveryAction Value { get; init; }
}

public class RecoveryTargetTypeOption
{
    public string Title { get; init; } = string.Empty;
    public RecoveryTargetType Value { get; init; }
}

public class RecoveryModeOption
{
    public string Title { get; init; } = string.Empty;
    public RecoveryMode Value { get; init; }
}

public class UaeMetadataOption
{
    public string Title { get; init; } = string.Empty;
    public UaeMetadata Value { get; init; }
}

public class RecoveryViewModel : ViewModelBase
{
    private readonly IImagingService _imagingService;
    private readonly IDialogService _dialogService;
    private readonly INavigationService _navigationService;

    private readonly List<RecoveryTargetTypeOption> _allTargetTypeOptions;
    private RecoveryActionOption _selectedAction;
    private List<RecoveryTargetTypeOption> _targetTypeOptions;
    private RecoveryTargetTypeOption _selectedTargetType;
    private RecoveryTargetType _preferredTargetType;
    private bool _updatingTargetTypeOptions;
    private List<SelectOption> _targetOptions = [];
    private SelectOption? _selectedTarget;
    private string? _previousTarget;
    private RecoveryModeOption _selectedRdbMode;
    private UaeMetadataOption _selectedUaeMetadata;
    private bool _salvageOrphans = true;
    private string _outputPath = string.Empty;
    private string _logPath = string.Empty;
    private bool _logPathEdited;
    private bool _updatingLogPath;

    public RecoveryViewModel(IMediaService mediaService, IImagingService imagingService,
        IDialogService dialogService, INavigationService navigationService, ProgressViewModel progress)
    {
        _imagingService = imagingService;
        _dialogService = dialogService;
        _navigationService = navigationService;

        Progress = progress;
        Source = new MediaSelectionViewModel(mediaService, dialogService, new MediaSelectionOptions
        {
            Title = "Disk",
            AllowImageFile = true,
            AllowPhysicalDisk = true,
            FileFilters =
            [
                new FileFilterItem { Name = "Hard disk and floppy image files", Extensions = ["img", "hdf", "vhd", "adf"] },
                new FileFilterItem { Name = "All files", Extensions = ["*"] }
            ],
            ShowByteswap = true
        });
        SourceLayout = new MediaPartitionLayoutViewModel(mediaService, Source);
        Source.Committed += (_, _) => UpdateDefaultLogPath();

        ActionOptions =
        [
            new RecoveryActionOption { Title = "Scan", Value = RecoveryAction.Scan },
            new RecoveryActionOption { Title = "Repair", Value = RecoveryAction.Repair },
            new RecoveryActionOption { Title = "Salvage", Value = RecoveryAction.Salvage }
        ];
        _selectedAction = ActionOptions[0];

        _allTargetTypeOptions =
        [
            new RecoveryTargetTypeOption { Title = "Disk", Value = RecoveryTargetType.Disk },
            new RecoveryTargetTypeOption { Title = "Partition tables", Value = RecoveryTargetType.PartitionTable },
            new RecoveryTargetTypeOption { Title = "File system", Value = RecoveryTargetType.FileSystem }
        ];
        _targetTypeOptions = _allTargetTypeOptions;
        _selectedTargetType = _allTargetTypeOptions[0];
        _preferredTargetType = _selectedTargetType.Value;

        RdbModeOptions =
        [
            new RecoveryModeOption { Title = "Auto (fix if found, otherwise rebuild)", Value = RecoveryMode.Auto },
            new RecoveryModeOption { Title = "Fix existing rigid disk block", Value = RecoveryMode.Fix },
            new RecoveryModeOption { Title = "Rebuild from file systems found on disk", Value = RecoveryMode.Rebuild }
        ];
        _selectedRdbMode = RdbModeOptions[0];

        UaeMetadataOptions =
        [
            new UaeMetadataOption { Title = "Auto (use type in output directory, otherwise UAEFSDB)", Value = UaeMetadata.Auto },
            new UaeMetadataOption { Title = "UAEFSDB (WinUAE, FS-UAE, Amiberry)", Value = UaeMetadata.UaeFsDb },
            new UaeMetadataOption { Title = "UAE metafile (FS-UAE)", Value = UaeMetadata.UaeMetafile }
        ];
        _selectedUaeMetadata = UaeMetadataOptions[0];

        BrowseOutputPathCommand = ReactiveCommand.CreateFromTask(BrowseOutputPathAsync);
        BrowseLogPathCommand = ReactiveCommand.CreateFromTask(BrowseLogPathAsync);
        ResetLogPathCommand = ReactiveCommand.Create(ResetLogPath);
        StartCommand = ReactiveCommand.CreateFromTask(StartAsync,
            this.WhenAnyValue(x => x.IsTargetReady, x => x.LogPath, x => x.OutputPath, x => x.IsSalvage,
                x => x.Progress.IsRunning,
                (targetReady, log, output, salvage, running) => !running && targetReady &&
                                                                !string.IsNullOrWhiteSpace(log) &&
                                                                (!salvage || !string.IsNullOrWhiteSpace(output))));
        ResetCommand = ReactiveCommand.Create(() => _navigationService.NavigateTo("Recovery"),
            this.WhenAnyValue(x => x.Progress.IsRunning, running => !running));

        // update target types and targets available, when media is loaded and its partition tables are read
        this.WhenAnyValue(x => x.Source.Media, x => x.SourceLayout.ReadMedia)
            .Subscribe(_ => UpdateTargetTypeOptions());

        _ = Source.InitializeAsync();
    }

    public ProgressViewModel Progress { get; }
    public MediaSelectionViewModel Source { get; }
    public MediaPartitionLayoutViewModel SourceLayout { get; }

    public List<RecoveryActionOption> ActionOptions { get; }
    public List<RecoveryModeOption> RdbModeOptions { get; }
    public List<UaeMetadataOption> UaeMetadataOptions { get; }

    public RecoveryActionOption SelectedAction
    {
        get => _selectedAction;
        set
        {
            if (value == null)
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref _selectedAction, value);
            UpdateTargetTypeOptions();
        }
    }

    /// <summary>
    /// Target types available for selected action and disk. Salvage and adf image files only have file system.
    /// </summary>
    public List<RecoveryTargetTypeOption> TargetTypeOptions
    {
        get => _targetTypeOptions;
        private set => this.RaiseAndSetIfChanged(ref _targetTypeOptions, value);
    }

    public RecoveryTargetTypeOption SelectedTargetType
    {
        get => _selectedTargetType;
        set
        {
            // combo box clears selected item, when target type options are changed
            if (value == null)
            {
                return;
            }

            this.RaiseAndSetIfChanged(ref _selectedTargetType, value);
            if (_updatingTargetTypeOptions)
            {
                return;
            }

            _preferredTargetType = value.Value;
            OnOperationChanged();
        }
    }

    /// <summary>
    /// Recovery operation for selected action and target type.
    /// </summary>
    public RecoveryOperation Operation => (_selectedAction.Value, _selectedTargetType.Value) switch
    {
        (RecoveryAction.Salvage, _) => RecoveryOperation.FileSystemSalvage,
        (RecoveryAction.Scan, RecoveryTargetType.Disk) => RecoveryOperation.FullScan,
        (RecoveryAction.Repair, RecoveryTargetType.Disk) => RecoveryOperation.FullRepair,
        (RecoveryAction.Scan, RecoveryTargetType.PartitionTable) => RecoveryOperation.PartitionTableScan,
        (RecoveryAction.Repair, RecoveryTargetType.PartitionTable) => RecoveryOperation.PartitionTableRepair,
        (RecoveryAction.Scan, _) => RecoveryOperation.FileSystemScan,
        _ => RecoveryOperation.FileSystemRepair
    };

    public string OperationTitle => Operation switch
    {
        RecoveryOperation.FullScan => "Full scan",
        RecoveryOperation.FullRepair => "Full repair",
        RecoveryOperation.PartitionTableScan => "Scan partition table",
        RecoveryOperation.PartitionTableRepair => "Repair partition table",
        RecoveryOperation.FileSystemScan => "Scan file system",
        RecoveryOperation.FileSystemRepair => "Repair file system",
        _ => "Salvage file system"
    };

    public string Description => Operation switch
    {
        RecoveryOperation.FullScan =>
            "Scan partition tables, Amiga file systems (FFS, PFS3 and SFS) in all Rigid Disk Block partitions including PiStorm Rigid Disk Blocks and FAT32, NTFS, exFAT and ext2/3/4 file systems in Master Boot Record and Guid Partition Table partitions for errors without writing any changes.",
        RecoveryOperation.FullRepair =>
            "Repair partition tables, read partitions again and repair Amiga file systems (FFS, PFS3 and SFS) in all Rigid Disk Block partitions including PiStorm Rigid Disk Blocks and FAT32, NTFS, exFAT and ext2/3/4 file systems in Master Boot Record and Guid Partition Table partitions.",
        RecoveryOperation.PartitionTableScan =>
            "Scan Rigid Disk Block, Master Boot Record or Guid Partition Table for errors without writing any changes.",
        RecoveryOperation.PartitionTableRepair =>
            "Repair Rigid Disk Block using file systems found on disk or restore Guid Partition Table from backup.",
        RecoveryOperation.FileSystemScan =>
            "Scan Amiga file system (FFS, PFS3 or SFS), FAT32, NTFS, exFAT or ext2/3/4 file system for errors without writing any changes.",
        RecoveryOperation.FileSystemRepair =>
            "Repair errors in Amiga file system (FFS, PFS3 or SFS), FAT32, NTFS, exFAT or ext2/3/4 file system. NTFS repair is limited to boot sectors, MFT mirror and bitmaps and marks the file system for chkdsk at next mount in Windows. ext2/3/4 repair requires journal to be recovered first.",
        _ =>
            "Salvage directories and files from Amiga file system (FFS, PFS3 or SFS), FAT32, NTFS, exFAT or ext2/3/4 file system to a directory. The file system is never written to."
    };

    public bool IsDiskTarget => _selectedTargetType.Value == RecoveryTargetType.Disk;

    private bool IsPartitionTableTarget => _selectedTargetType.Value == RecoveryTargetType.PartitionTable;

    /// <summary>
    /// Partition table or partition can be selected as target. Disk target is the entire disk.
    /// </summary>
    public bool IsTargetSelectable => !IsDiskTarget;

    public string TargetLabel => IsPartitionTableTarget ? "Partition table" : "Partition";

    /// <summary>
    /// Disk is read and target is disk or a partition table or partition is selected.
    /// </summary>
    public bool IsTargetReady => IsDiskTarget
        ? Source.Media != null && !IsReadingPartitionTables
        : _selectedTarget != null;

    public bool IsRepair => Operation is RecoveryOperation.PartitionTableRepair
        or RecoveryOperation.FileSystemRepair or RecoveryOperation.FullRepair;

    /// <summary>
    /// Operation repairs partition table, so rigid disk block repair mode can be selected.
    /// </summary>
    public bool IsPartitionTableRepair => Operation is RecoveryOperation.PartitionTableRepair
        or RecoveryOperation.FullRepair;

    public bool IsSalvage => Operation == RecoveryOperation.FileSystemSalvage;

    /// <summary>
    /// UAE metadata can be selected for salvage of Amiga file systems. FAT32, NTFS, exFAT and ext2/3/4 file
    /// systems are salvaged as plain directories and files.
    /// </summary>
    public bool IsUaeMetadataSelectable =>
        IsSalvage && !RecoveryTargetOptions.IsPartitionFileSystemPath(_selectedTarget?.Value);

    public string StartTitle => IsRepair ? "Start repair" : IsSalvage ? "Start salvage" : "Start scan";

    public string StartIcon => IsRepair ? "fa-screwdriver-wrench" : IsSalvage ? "fa-life-ring" : "fa-stethoscope";

    public string TargetHint => Operation switch
    {
        RecoveryOperation.FullScan =>
            "Partition tables are scanned first, then file systems in all Rigid Disk Block partitions including PiStorm Rigid Disk Blocks and FAT32, NTFS, exFAT and ext2/3/4 file systems in Master Boot Record and Guid Partition Table partitions are scanned.",
        RecoveryOperation.FullRepair =>
            "Partition tables are repaired first, then partitions are read again and file systems in all Rigid Disk Block partitions including PiStorm Rigid Disk Blocks and FAT32, NTFS, exFAT and ext2/3/4 file systems in Master Boot Record and Guid Partition Table partitions are repaired.",
        RecoveryOperation.PartitionTableScan or RecoveryOperation.PartitionTableRepair =>
            "Partition tables present are detected, when all partition tables is selected. Select Rigid Disk Block to scan or repair a Rigid Disk Block, which is damaged and not detected.",
        _ =>
            "Only partitions with Amiga file systems FFS, PFS3 and SFS including partitions in PiStorm Rigid Disk Blocks and partitions with FAT32, NTFS, exFAT and ext2/3/4 file systems are listed. If partitions are missing due to a damaged partition table, repair partition table first. FAT32, NTFS, exFAT and ext2/3/4 file systems are salvaged as plain directories and files without UAE metadata."
    };

    /// <summary>
    /// Update target types available for selected action and disk. Previously selected target type is selected, if
    /// available. Otherwise file system is selected.
    /// </summary>
    private void UpdateTargetTypeOptions()
    {
        var fileSystemOnly = _selectedAction.Value == RecoveryAction.Salvage ||
                             (Source.Media != null && RecoveryTargetOptions.IsAdf(Source.Media));
        var options = fileSystemOnly
            ? _allTargetTypeOptions.Where(x => x.Value == RecoveryTargetType.FileSystem).ToList()
            : _allTargetTypeOptions;

        _updatingTargetTypeOptions = true;
        try
        {
            if (!ReferenceEquals(options, _targetTypeOptions) &&
                !options.SequenceEqual(_targetTypeOptions))
            {
                TargetTypeOptions = options;
            }

            SelectedTargetType = options.FirstOrDefault(x => x.Value == _preferredTargetType) ??
                                 options.First(x => x.Value == RecoveryTargetType.FileSystem);
        }
        finally
        {
            _updatingTargetTypeOptions = false;
        }

        OnOperationChanged();
    }

    /// <summary>
    /// Update properties, targets and log path depending on selected action and target type.
    /// </summary>
    private void OnOperationChanged()
    {
        this.RaisePropertyChanged(nameof(Operation));
        this.RaisePropertyChanged(nameof(OperationTitle));
        this.RaisePropertyChanged(nameof(Description));
        this.RaisePropertyChanged(nameof(IsDiskTarget));
        this.RaisePropertyChanged(nameof(IsTargetSelectable));
        this.RaisePropertyChanged(nameof(TargetLabel));
        this.RaisePropertyChanged(nameof(IsRepair));
        this.RaisePropertyChanged(nameof(IsPartitionTableRepair));
        this.RaisePropertyChanged(nameof(IsSalvage));
        this.RaisePropertyChanged(nameof(IsUaeMetadataSelectable));
        this.RaisePropertyChanged(nameof(StartTitle));
        this.RaisePropertyChanged(nameof(StartIcon));
        this.RaisePropertyChanged(nameof(TargetHint));
        UpdateTargetOptions();
        UpdateDefaultLogPath();
    }

    /// <summary>
    /// Targets available for selected operation and disk with path as value.
    /// </summary>
    public List<SelectOption> TargetOptions
    {
        get => _targetOptions;
        private set => this.RaiseAndSetIfChanged(ref _targetOptions, value);
    }

    public SelectOption? SelectedTarget
    {
        get => _selectedTarget;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedTarget, value);
            this.RaisePropertyChanged(nameof(IsTargetReady));
            this.RaisePropertyChanged(nameof(IsUaeMetadataSelectable));
        }
    }

    public string TargetPlaceholder => !Source.IsSelected
        ? "Select disk first"
        : IsReadingPartitionTables ? "Reading partition tables"
        : IsPartitionTableTarget ? "No partition tables found" : "No partitions with supported file systems found";

    public RecoveryModeOption SelectedRdbMode
    {
        get => _selectedRdbMode;
        set => this.RaiseAndSetIfChanged(ref _selectedRdbMode, value);
    }

    public UaeMetadataOption SelectedUaeMetadata
    {
        get => _selectedUaeMetadata;
        set => this.RaiseAndSetIfChanged(ref _selectedUaeMetadata, value);
    }

    public bool SalvageOrphans
    {
        get => _salvageOrphans;
        set => this.RaiseAndSetIfChanged(ref _salvageOrphans, value);
    }

    private bool IsReadingPartitionTables => !ReferenceEquals(Source.Media, SourceLayout.ReadMedia);

    /// <summary>
    /// Update partition tables or partitions available as targets for selected target type from partition tables of
    /// selected disk. Selects previously selected target, if available. Otherwise first target is selected. No targets
    /// are available for disk target type and while partition tables are being read, and previously selected target is
    /// kept until they are.
    /// </summary>
    private void UpdateTargetOptions()
    {
        _previousTarget = _selectedTarget?.Value ?? _previousTarget;
        var previous = _previousTarget;
        var options = Source.Media == null || IsReadingPartitionTables
            ? []
            : _selectedTargetType.Value switch
            {
                RecoveryTargetType.PartitionTable => RecoveryTargetOptions.GetPartitionTableOptions(Source.Media),
                RecoveryTargetType.FileSystem => RecoveryTargetOptions.GetFileSystemOptions(Source.Media,
                    SourceLayout.Tables),
                _ => []
            };

        TargetOptions = options;
        SelectedTarget = options.FirstOrDefault(x => x.Value == previous) ?? options.FirstOrDefault();
        this.RaisePropertyChanged(nameof(TargetPlaceholder));
        this.RaisePropertyChanged(nameof(IsTargetReady));
    }

    public string OutputPath
    {
        get => _outputPath;
        set => this.RaiseAndSetIfChanged(ref _outputPath, value);
    }

    /// <summary>
    /// Path to log file. Default is next to image file or in home directory for physical disks, until edited.
    /// </summary>
    public string LogPath
    {
        get => _logPath;
        set
        {
            this.RaiseAndSetIfChanged(ref _logPath, value);
            if (!_updatingLogPath)
            {
                _logPathEdited = !string.IsNullOrWhiteSpace(value);
            }
        }
    }

    public ReactiveCommand<Unit, Unit> BrowseOutputPathCommand { get; }
    public ReactiveCommand<Unit, Unit> BrowseLogPathCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetLogPathCommand { get; }
    public ReactiveCommand<Unit, Unit> StartCommand { get; }
    public ReactiveCommand<Unit, Unit> ResetCommand { get; }

    private void ResetLogPath()
    {
        _logPathEdited = false;
        UpdateDefaultLogPath();
    }

    private void UpdateDefaultLogPath()
    {
        if (_logPathEdited)
        {
            return;
        }

        _updatingLogPath = true;
        try
        {
            LogPath = string.IsNullOrWhiteSpace(Source.Path)
                ? string.Empty
                : RecoveryLogPath.GetDefault(Source.Path, Source.IsPhysicalDisk, Operation);
        }
        finally
        {
            _updatingLogPath = false;
        }
    }

    private async Task BrowseOutputPathAsync()
    {
        var path = await _dialogService.ShowOpenFolderDialogAsync("Select directory to write salvaged files to");
        if (path != null) OutputPath = path;
    }

    private async Task BrowseLogPathAsync()
    {
        var path = await _dialogService.ShowSaveFileDialogAsync("Select log file",
        [
            new FileFilterItem { Name = "Log files", Extensions = ["log", "txt"] },
            new FileFilterItem { Name = "All files", Extensions = ["*"] }
        ], System.IO.Path.GetFileName(LogPath));
        if (path != null) LogPath = path;
    }

    private async Task StartAsync()
    {
        var operation = Operation;
        var operationTitle = OperationTitle;
        var targetPath = IsDiskTarget ? Source.Media!.Path : _selectedTarget!.Value;
        var targetTitle = IsDiskTarget ? "Disk" : _selectedTarget!.Title;
        var logPath = LogPath.Trim();
        var outputPath = OutputPath.Trim();
        var byteswap = Source.Byteswap;
        var rdbMode = _selectedRdbMode.Value;
        var uaeMetadata = _selectedUaeMetadata.Value;
        var salvageOrphans = _salvageOrphans;
        var sourceType = Source.IsPhysicalDisk ? "physical disk" : "image file";
        var target = operation switch
        {
            RecoveryOperation.FullScan or RecoveryOperation.FullRepair => "partition tables and file systems",
            RecoveryOperation.PartitionTableScan or RecoveryOperation.PartitionTableRepair => "partition table",
            _ => "file system"
        };
        var description = $"'{targetTitle}' in {sourceType} '{Source.Media?.Name ?? Source.Path}'";

        var confirmed = operation switch
        {
            RecoveryOperation.PartitionTableRepair or RecoveryOperation.FileSystemRepair
                or RecoveryOperation.FullRepair =>
                await _dialogService.ShowConfirmDialogAsync($"Repair {target}",
                    $"WARNING: Repair writes changes to {description} and can potentially corrupt the {target} further.{Environment.NewLine}{Environment.NewLine}Repair should only be done on a backup of the disk or image file. Make sure you have a backup before continuing.{Environment.NewLine}{Environment.NewLine}Do you understand the risk and want to repair the {target}?"),
            RecoveryOperation.FileSystemSalvage =>
                await _dialogService.ShowConfirmDialogAsync("Salvage file system",
                    $"Do you want to salvage directories and files from {description} to directory '{outputPath}'?"),
            _ => await _dialogService.ShowConfirmDialogAsync($"Scan {target}",
                $"Do you want to scan {description}?")
        };

        if (!confirmed)
            return;

        await Progress.RunAsync($"{operationTitle} {description}", async (progress, details, token) =>
        {
            var report = operation switch
            {
                RecoveryOperation.FullScan => await _imagingService.FullScanAsync(targetPath, byteswap, logPath,
                    progress, token, details),
                RecoveryOperation.PartitionTableScan => await _imagingService.ScanPartitionTableAsync(targetPath,
                    null, byteswap, logPath, progress, token, details),
                RecoveryOperation.PartitionTableRepair => await _imagingService.RepairPartitionTableAsync(
                    targetPath, null, rdbMode, byteswap, logPath, progress, token, details),
                RecoveryOperation.FileSystemScan => await _imagingService.ScanFileSystemAsync(targetPath, byteswap,
                    logPath, progress, token, details),
                RecoveryOperation.FileSystemRepair => await _imagingService.RepairFileSystemAsync(targetPath,
                    byteswap, logPath, progress, token, details),
                RecoveryOperation.FileSystemSalvage => await _imagingService.SalvageFileSystemAsync(targetPath,
                    outputPath, uaeMetadata, salvageOrphans, byteswap, logPath, progress, token, details),
                RecoveryOperation.FullRepair => await _imagingService.FullRepairAsync(targetPath, rdbMode, byteswap,
                    logPath, progress, token, details),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
            return new ProgressResult(FormatReport(report), GetStatus(report), IsWarning(report));
        });

        // read disk again after repair to refresh partition tables and partitions available as targets
        if (operation is RecoveryOperation.PartitionTableRepair or RecoveryOperation.FileSystemRepair
            or RecoveryOperation.FullRepair)
        {
            await Source.ReloadMediaAsync();
        }
    }

    /// <summary>
    /// Format recovery report as result message.
    /// </summary>
    public static string FormatReport(RecoveryReport report)
    {
        var builder = new StringBuilder();

        if (report.PartitionTablesFound.HasValue)
        {
            builder.AppendLine(Count(report.PartitionTablesFound.Value, "partition table", "partition tables", "found"));
        }

        if (report.PartitionsFound.HasValue)
        {
            builder.AppendLine(Count(report.PartitionsFound.Value, "partition", "partitions", "found"));
        }

        if (report.FileSystemsFound.HasValue)
        {
            builder.AppendLine(Count(report.FileSystemsFound.Value, "file system", "file systems", "found on disk"));
        }

        if (report.DirectoriesFound.HasValue)
        {
            builder.AppendLine(Count(report.DirectoriesFound.Value, "directory", "directories", "found"));
        }

        if (report.FileSystemsChecked.HasValue)
        {
            builder.AppendLine(Count(report.FileSystemsChecked.Value, "file system", "file systems", "checked"));
        }

        if (report.FilesFound.HasValue)
        {
            builder.AppendLine(Count(report.FilesFound.Value, "file", "files", "found"));
        }

        if (report.Salvage != null)
        {
            var salvage = report.Salvage;
            builder.AppendLine(Count(salvage.Directories, "directory", "directories", "salvaged"));
            builder.AppendLine(Count(salvage.Files, "file", "files", "salvaged"));
            builder.AppendLine($"{MediaOptions.FormatBytes(salvage.Bytes)} salvaged");
            if (salvage.PartialFiles > 0)
            {
                builder.AppendLine(Count(salvage.PartialFiles, "partial file", "partial files", "salvaged"));
            }

            if (salvage.OrphanedDirectories > 0)
            {
                builder.AppendLine(Count(salvage.OrphanedDirectories, "orphaned directory", "orphaned directories",
                    "salvaged"));
            }

            if (salvage.Skipped > 0)
            {
                builder.AppendLine(Count(salvage.Skipped, "entry", "entries", "skipped"));
            }

            if (salvage.Errors > 0)
            {
                builder.AppendLine(Count(salvage.Errors, "error", "errors", "during salvage"));
            }
        }

        builder.AppendLine(Count(report.IssuesFound, "issue", "issues", "found"));
        if (report.Operation is RecoveryOperation.PartitionTableRepair or RecoveryOperation.FileSystemRepair
            or RecoveryOperation.FullRepair)
        {
            builder.AppendLine(Count(report.Fixed, "issue", "issues", "fixed"));
            builder.AppendLine(Count(report.IssuesNotFixed, "issue", "issues", "not fixed"));
        }

        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// Get total status of recovery operation, e.g. "Partition table valid" or "File system repaired".
    /// </summary>
    public static string GetStatus(RecoveryReport report)
    {
        if (report.Aborted)
        {
            return "Aborted";
        }

        switch (report.Operation)
        {
            case RecoveryOperation.PartitionTableScan:
            case RecoveryOperation.PartitionTableRepair:
                if (report.PartitionTablesFound == 0)
                {
                    return "No partition table found";
                }

                var multiple = report.PartitionTablesFound > 1;
                var partitionTable = multiple ? "Partition tables" : "Partition table";
                return GetStatus(report, partitionTable, multiple);
            case RecoveryOperation.FileSystemSalvage:
                return report.Errors == 0 ? "Files salvaged" : "Files salvaged with errors";
            case RecoveryOperation.FullScan:
            case RecoveryOperation.FullRepair:
                return GetStatus(report, "Disk", false);
            default:
                return GetStatus(report, "File system", false);
        }
    }

    private static string GetStatus(RecoveryReport report, string target, bool multiple)
    {
        if (report.Operation is RecoveryOperation.PartitionTableRepair or RecoveryOperation.FileSystemRepair
            or RecoveryOperation.FullRepair)
        {
            return report.IsValid
                ? report.Written ? $"{target} repaired" : $"{target} valid, no repair needed"
                : $"{target} not repaired";
        }

        return report.IsValid ? $"{target} valid" : $"{target} {(multiple ? "have" : "has")} errors";
    }

    /// <summary>
    /// Status is a warning, if operation was aborted, errors were found or not repaired, or no partition table was
    /// found.
    /// </summary>
    public static bool IsWarning(RecoveryReport report) =>
        report.Aborted ||
        report.PartitionTablesFound == 0 ||
        (report.Operation == RecoveryOperation.FileSystemSalvage ? report.Errors > 0 : !report.IsValid);

    private static string Count(int count, string singular, string plural, string suffix) =>
        $"{count} {(count == 1 ? singular : plural)} {suffix}";
}

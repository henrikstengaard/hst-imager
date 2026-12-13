using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.AvaloniaApp.Models;
using Hst.Imager.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.GptCommands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Models;
using Hst.Imager.Core.PhysicalDrives;
using Hst.Imager.Core.UaeMetadatas;
using Hst.Amiga.RigidDiskBlocks.Recovery;
using Microsoft.Extensions.Logging;

namespace Hst.Imager.AvaloniaApp.Services;

public class ImagingService : IImagingService
{
    public const string WritingToCacheStage = "Writing data to cache";
    public const string WritingCachedDataStage = "Writing cache to destination";

    private readonly ILoggerFactory _loggerFactory;
    private readonly AppStateModel _appState;

    public ImagingService(ILoggerFactory loggerFactory, AppStateModel appState)
    {
        _loggerFactory = loggerFactory;
        _appState = appState;
    }

    public async Task ReadAsync(string sourcePath, string destinationPath, long startOffset, long size, bool byteswap,
        IProgress<ProgressModel> progress, CancellationToken cancellationToken)
    {
        var physicalDrives = await GetPhysicalDrivesAsync();
        var stage = GetCacheStage(destinationPath, physicalDrives);
        progress.Report(new ProgressModel { Title = "Reading", Stage = stage, PercentComplete = 0 });
        using var cache = TrackCache(progress, cancellationToken);
        using var commandHelper = CreateCommandHelper();

        var readPath = string.Concat(byteswap ? "+bs:" : string.Empty, sourcePath);
        var cmd = new ReadCommand(
            _loggerFactory.CreateLogger<ReadCommand>(), commandHelper, physicalDrives,
            readPath, destinationPath,
            new Size(size, Unit.Bytes), _appState.Settings.Retries,
            _appState.Settings.Verify, _appState.Settings.Force, startOffset,
            _appState.Settings.SparseFiles);

        cmd.DataProcessed += (_, args) => progress.Report(MapProgress("Reading", args, stage));
        var result = await cmd.Execute(cache.Token);
        ThrowIfFaulted(result);
    }

    public async Task WriteAsync(string sourcePath, string destinationPath, long startOffset, long size, bool byteswap,
        IProgress<ProgressModel> progress, CancellationToken cancellationToken)
    {
        var physicalDrives = await GetPhysicalDrivesAsync();
        var stage = GetCacheStage(destinationPath, physicalDrives);
        progress.Report(new ProgressModel { Title = "Writing", Stage = stage, PercentComplete = 0 });
        using var cache = TrackCache(progress, cancellationToken);
        using var commandHelper = CreateCommandHelper();

        var writePath = string.Concat(byteswap ? "+bs:" : string.Empty, sourcePath);
        var cmd = new WriteCommand(
            _loggerFactory.CreateLogger<WriteCommand>(), commandHelper, physicalDrives,
            writePath, destinationPath,
            new Size(size, Unit.Bytes), _appState.Settings.Retries,
            _appState.Settings.Verify, _appState.Settings.Force, _appState.Settings.SkipUnusedSectors,
            startOffset);

        cmd.DataProcessed += (_, args) => progress.Report(MapProgress("Writing", args, stage));
        var result = await cmd.Execute(cache.Token);
        ThrowIfFaulted(result);
    }

    public async Task CompareAsync(string sourcePath, long sourceStartOffset, string destinationPath, long destinationStartOffset,
        long size, bool byteswap, IProgress<ProgressModel> progress, CancellationToken cancellationToken)
    {
        // compare only reads, so nothing is written to cache
        progress.Report(new ProgressModel { Title = "Comparing", PercentComplete = 0 });
        using var cache = TrackCache(progress, cancellationToken);

        var physicalDrives = await GetPhysicalDrivesAsync();
        using var commandHelper = CreateCommandHelper();

        var cmpPath = string.Concat(byteswap ? "+bs:" : string.Empty, sourcePath);
        var cmd = new CompareCommand(
            _loggerFactory.CreateLogger<CompareCommand>(), commandHelper, physicalDrives,
            cmpPath, sourceStartOffset, destinationPath, destinationStartOffset,
            new Size(size, Unit.Bytes), _appState.Settings.Retries,
            _appState.Settings.Force, _appState.Settings.SkipUnusedSectors);

        cmd.DataProcessed += (_, args) => progress.Report(MapProgress("Comparing", args, null));
        var result = await cmd.Execute(cache.Token);
        ThrowIfFaulted(result);
    }

    public async Task TransferAsync(string sourcePath, long srcStartOffset, string destinationPath, long destStartOffset,
        long size, bool byteswap, IProgress<ProgressModel> progress, CancellationToken cancellationToken)
    {
        var stage = GetCacheStage(destinationPath, []);
        progress.Report(new ProgressModel { Title = "Transferring", Stage = stage, PercentComplete = 0 });
        using var cache = TrackCache(progress, cancellationToken);
        using var commandHelper = CreateCommandHelper();

        var transferPath = string.Concat(byteswap ? "+bs:" : string.Empty, sourcePath);
        var cmd = new TransferCommand(commandHelper, transferPath, destinationPath,
            new Size(size, Unit.Bytes), false, srcStartOffset, destStartOffset,
            _appState.Settings.SparseFiles);

        cmd.DataProcessed += (_, args) => progress.Report(MapProgress("Transferring", args, stage));
        var result = await cmd.Execute(cache.Token);
        ThrowIfFaulted(result);
    }

    public async Task CreateDiskAsync(string path, long size, bool compatibleSize,
        IProgress<ProgressModel> progress, CancellationToken cancellationToken)
    {
        var stage = GetCacheStage(path, []);
        progress.Report(new ProgressModel { Title = "Creating disk image", Stage = stage, PercentComplete = 50 });
        using var cache = TrackCache(progress, cancellationToken);
        using var commandHelper = CreateCommandHelper();

        var cmd = new CreateDiskCommand(_loggerFactory.CreateLogger<CreateDiskCommand>(), commandHelper,
            path, new Size(size, Unit.Bytes), compatibleSize);

        var result = await cmd.Execute(cache.Token);
        ThrowIfFaulted(result);
    }

    public async Task<OptimizeResult> OptimizeAsync(string path, long size, bool compact, bool examineFileSystems,
        bool byteswap, IProgress<ProgressModel> progress, CancellationToken cancellationToken)
    {
        var stage = GetCacheStage(path, []);
        progress.Report(new ProgressModel { Title = "Optimizing", Stage = stage, PercentComplete = compact ? 0 : 50 });
        using var cache = TrackCache(progress, cancellationToken);
        using var commandHelper = CreateCommandHelper();

        var optimizePath = string.Concat(byteswap ? "+bs:" : string.Empty, path);
        var cmd = new OptimizeCommand(commandHelper, optimizePath, new Size(size, Unit.Bytes), PartitionTable.None,
            compact, examineFileSystems);
        cmd.DataProcessed += (_, args) => progress.Report(MapProgress("Optimizing", args, stage));

        var result = await cmd.Execute(cache.Token);
        ThrowIfFaulted(result);

        return new OptimizeResult(cmd.OriginalFileSize, cmd.OptimizedFileSize, cmd.IsCompacted, cmd.PercentReduced);
    }

    public async Task FormatAsync(string path, FormatType formatType, string fileSystem, string? fileSystemPath,
        long size, long maxPartitionSize, bool useExperimental, bool kickstart31, int clusterSize, bool byteswap,
        IProgress<ProgressModel> progress, CancellationToken cancellationToken)
    {
        var physicalDrives = await GetPhysicalDrivesAsync();
        var stage = GetCacheStage(path, physicalDrives);
        progress.Report(new ProgressModel { Title = "Formatting", Stage = stage, PercentComplete = 0 });
        using var cache = TrackCache(progress, cancellationToken);
        using var commandHelper = CreateCommandHelper();

        var formatPath = string.Concat(byteswap ? "+bs:" : string.Empty, path);
        var cmd = new FormatCommand(
            _loggerFactory.CreateLogger<FormatCommand>(), _loggerFactory, commandHelper, physicalDrives,
            formatPath, formatType, fileSystem, fileSystemPath, _appState.AppDataPath,
            new Size(size, Unit.Bytes), new Size(maxPartitionSize, Unit.Bytes),
            useExperimental, kickstart31, clusterSize);

        cmd.DataProcessed += (_, args) => progress.Report(MapProgress("Formatting", args, stage));
        var result = await cmd.Execute(cache.Token);
        ThrowIfFaulted(result);
    }

    /// <summary>
    /// Partition disk by initializing partition table or deleting partitions, then adding and formatting partitions.
    /// Partitions are formatted after all partitions are added, as partition numbers can change when adding.
    /// </summary>
    public async Task PartitionAsync(PartitionPlan plan, IProgress<ProgressModel> progress,
        CancellationToken cancellationToken)
    {
        var physicalDrives = await GetPhysicalDrivesAsync();
        var stage = GetCacheStage(plan.Path, physicalDrives);
        using var cache = TrackCache(progress, cancellationToken);
        using var commandHelper = CreateCommandHelper();
        var token = cache.Token;

        var path = string.Concat(plan.Byteswap ? "+bs:" : string.Empty, plan.Path);

        // PiStorm disk in master boot record or guid partition table partition added by preceding plan is
        // partitioned using partition number of partition read from disk
        if (plan.ContainerStartOffset.HasValue)
        {
            var containerTableType = plan.ContainerTableType == PartitionTableType.GuidPartitionTable
                ? PartitionTableType.GuidPartitionTable
                : PartitionTableType.MasterBootRecord;
            var containerPartitionNumbers = await ReadPartitionNumbersAsync(commandHelper, physicalDrives, path,
                containerTableType, token);
            if (!containerPartitionNumbers.TryGetValue(plan.ContainerStartOffset.Value,
                    out var containerPartitionNumber))
            {
                throw new ImagingException(
                    $"PiStorm partition at offset {plan.ContainerStartOffset.Value} not found in {(containerTableType == PartitionTableType.GuidPartitionTable ? "Guid Partition Table" : "Master Boot Record")}");
            }

            var separator = plan.Path.StartsWith('/') ? "/" : "\\";
            path = string.Concat(path, separator,
                containerTableType == PartitionTableType.GuidPartitionTable ? "gpt" : "mbr", separator,
                containerPartitionNumber);
        }

        var isRdb = plan.TableType == PartitionTableType.RigidDiskBlock;
        var rdbDosTypes = isRdb
            ? plan.AddPartitions.Select(x => GetDosType(x.FileSystem)).Distinct().ToList()
            : [];
        var cloneFileSystems = plan.AddFileSystems.Where(x => x.CloneNumber.HasValue).ToList();

        var shrinkPartitions = plan.ResizePartitions.Where(x => !x.IsExpanded).ToList();
        var expandPartitions = plan.ResizePartitions.Where(x => x.IsExpanded).ToList();

        // master boot record and guid partition table partitions to expand are checked before anything is changed, as
        // file system might not support new size
        var checkExpandPartitions = isRdb ? [] : expandPartitions;

        // file systems are checked when shrinking and expanding partitions, so only partitions, which aren't shrunk or
        // expanded, are checked
        var checkPartitionNumbers = plan.MovePartitions.Select(x => x.Number).Distinct()
            .Where(x => shrinkPartitions.All(s => s.Number != x) && checkExpandPartitions.All(e => e.Number != x))
            .ToList();

        var steps = (plan.Initialize ? 2 : 0) + (plan.ResizeRdbSize.HasValue ? 1 : 0) +
                    plan.DeletePartitionNumbers.Count + plan.UpdatePartitions.Count +
                    shrinkPartitions.Count * 2 + expandPartitions.Count + checkExpandPartitions.Count +
                    checkPartitionNumbers.Count + plan.MovePartitions.Count +
                    plan.UpdateFileSystems.Count +
                    plan.DeleteFileSystemNumbers.Count + plan.AddFileSystems.Count * 2 + rdbDosTypes.Count +
                    cloneFileSystems.Count +
                    plan.AddPartitions.Count * 2 + plan.FormatPartitions.Count + 1;
        var stepsExecuted = 0;

        void ReportStep() => progress.Report(new ProgressModel
        {
            Title = "Partitioning",
            Stage = stage,
            PercentComplete = Math.Min(100, Math.Round(100d / steps * stepsExecuted))
        });

        async Task Run(CommandBase command)
        {
            token.ThrowIfCancellationRequested();
            ThrowIfFaulted(await command.Execute(token));
            stepsExecuted++;
            ReportStep();
        }

        // partition numbers after deleting partitions, which decrease numbers of partitions after them
        int GetNumberAfterDelete(int number) => number - plan.DeletePartitionNumbers.Count(x => x < number);

        // move and resize report stages and data processed, which is shown as progress within their step
        async Task RunWithStages(CommandBase command, Action<EventHandler<string>> addStageChanged, string title)
        {
            var commandStage = title;
            addStageChanged((_, message) =>
            {
                commandStage = $"{title}: {message}";
                progress.Report(new ProgressModel
                {
                    Title = "Partitioning",
                    Stage = commandStage,
                    IsIndeterminate = true
                });
            });
            command.DataProcessed += (_, args) =>
            {
                var progressModel = MapProgress("Partitioning", args, commandStage);
                progressModel.PercentComplete =
                    Math.Min(99.9, 100d / steps * (stepsExecuted + args.PercentComplete / 100));
                progress.Report(progressModel);
            };
            await Run(command);
        }

        // rigid disk block partitions are resized and moved in cylinders, master boot record and guid partition table
        // partitions in sectors
        async Task ResizePartition(PlannedPartitionResize resize, int partitionNumber, bool dryRun,
            bool checkOnly = false)
        {
            var title = $"{(resize.IsExpanded ? "Expand" : "Shrink")} partition #{resize.Number}";
            var size = new Size(resize.Size, Unit.Bytes);
            if (isRdb)
            {
                var rdbCommand = new RdbPartResizeCommand(_loggerFactory.CreateLogger<RdbPartResizeCommand>(),
                    commandHelper, physicalDrives, path, partitionNumber, size, null, plan.UseExperimental, dryRun);
                await RunWithStages(rdbCommand, x => rdbCommand.StageChanged += x, title);
                return;
            }

            var command = new PartResizeCommand(_loggerFactory.CreateLogger<PartResizeCommand>(), commandHelper,
                physicalDrives, plan.TableType, path, partitionNumber, size, null, dryRun, checkOnly);
            await RunWithStages(command, x => command.StageChanged += x, title);
        }

        async Task MovePartition(int number, int partitionNumber, long startOffset, bool checkOnly)
        {
            var title = $"Move partition #{number}";
            if (isRdb)
            {
                var rdbCommand = new RdbPartMoveCommand(_loggerFactory.CreateLogger<RdbPartMoveCommand>(),
                    commandHelper, physicalDrives, path, partitionNumber, (uint)(startOffset / plan.CylinderSize),
                    checkOnly);
                await RunWithStages(rdbCommand, x => rdbCommand.StageChanged += x, title);
                return;
            }

            var command = new PartMoveCommand(_loggerFactory.CreateLogger<PartMoveCommand>(), commandHelper,
                physicalDrives, plan.TableType, path, partitionNumber, startOffset / plan.CylinderSize, checkOnly);
            await RunWithStages(command, x => command.StageChanged += x, title);
        }

        async Task ResizeRdb()
        {
            await Run(new RdbResizeCommand(_loggerFactory.CreateLogger<RdbResizeCommand>(), commandHelper,
                physicalDrives, path, new Size(plan.ResizeRdbSize!.Value, Unit.Bytes)));
        }

        ReportStep();

        // check all partitions can be shrunk before anything is changed, as files might not fit in new size
        foreach (var resize in shrinkPartitions)
            await ResizePartition(resize, resize.Number, true);

        // check file systems of partitions to expand support new size before anything is changed. space for new size
        // isn't checked, as it can be used by partitions, which are deleted, shrunk or moved first
        foreach (var resize in checkExpandPartitions)
            await ResizePartition(resize, resize.Number, false, true);

        // check file systems of all partitions to move before anything is changed
        foreach (var number in checkPartitionNumbers)
            await MovePartition(number, number, 0, true);

        // initialize partition table
        if (plan.Initialize)
        {
            // erase partition tables for whole disk, a part of it like a PiStorm disk only has rigid disk block.
            // keeping master boot record for a hybrid disk only erases sectors rigid disk block can be written to
            if (plan.KeepMasterBootRecord)
                await EraseRigidDiskBlockSectorsAsync(commandHelper, physicalDrives, path, token);
            else if (plan.IsDiskPath)
                await ErasePartitionTablesAsync(commandHelper, physicalDrives, path, token);
            stepsExecuted++;
            ReportStep();

            await Run(plan.TableType switch
            {
                PartitionTableType.MasterBootRecord => new MbrInitCommand(
                    _loggerFactory.CreateLogger<MbrInitCommand>(), commandHelper, physicalDrives, path),
                PartitionTableType.GuidPartitionTable => new GptInitCommand(
                    _loggerFactory.CreateLogger<GptInitCommand>(), commandHelper, physicalDrives, path),
                PartitionTableType.RigidDiskBlock => new RdbInitCommand(
                    _loggerFactory.CreateLogger<RdbInitCommand>(), commandHelper, physicalDrives, path,
                    "HstImager", new Size(plan.RdbSize, Unit.Bytes), string.Empty, plan.RdbBlockLo),
                _ => throw new ImagingException($"Unsupported partition table '{plan.TableType}'")
            });
        }

        // delete partitions from highest number, so partition numbers to delete are not changed by deleting
        foreach (var partitionNumber in plan.DeletePartitionNumbers.OrderByDescending(x => x))
        {
            await Run(plan.TableType switch
            {
                PartitionTableType.MasterBootRecord => new MbrPartDelCommand(
                    _loggerFactory.CreateLogger<MbrPartDelCommand>(), commandHelper, physicalDrives, path,
                    partitionNumber),
                PartitionTableType.GuidPartitionTable => new GptPartDelCommand(
                    _loggerFactory.CreateLogger<GptPartDelCommand>(), commandHelper, physicalDrives, path,
                    partitionNumber),
                PartitionTableType.RigidDiskBlock => new RdbPartDelCommand(
                    _loggerFactory.CreateLogger<RdbInitCommand>(), commandHelper, physicalDrives, path,
                    partitionNumber),
                _ => throw new ImagingException($"Unsupported partition table '{plan.TableType}'")
            });
        }

        // shrink partitions before resizing rigid disk block, which frees space at end of it for shrinking it
        foreach (var resize in shrinkPartitions)
            await ResizePartition(resize, GetNumberAfterDelete(resize.Number), false);

        // expand rigid disk block before moving and adding partitions, which can use space of expanded rigid disk block
        if (plan.ResizeRdbSize.HasValue && !plan.IsRdbShrunk)
            await ResizeRdb();

        // move partitions in planned order, which can use space of deleted and shrunk partitions
        foreach (var move in plan.MovePartitions)
            await MovePartition(move.Number, GetNumberAfterDelete(move.Number), move.StartOffset, false);

        // shrink rigid disk block after deleting, shrinking and moving partitions, which frees space at end of it
        if (plan.ResizeRdbSize.HasValue && plan.IsRdbShrunk)
            await ResizeRdb();

        // expand partitions, which can use space of deleted and moved partitions and expanded rigid disk block
        foreach (var resize in expandPartitions)
            await ResizePartition(resize, GetNumberAfterDelete(resize.Number), false);

        // update existing rigid disk block partitions before formatting to format with new block size
        foreach (var update in plan.UpdatePartitions.OrderBy(x => x.Number))
        {
            var partitionNumber = GetNumberAfterDelete(update.Number);
            await Run(new RdbPartUpdateCommand(_loggerFactory.CreateLogger<RdbPartUpdateCommand>(), commandHelper,
                physicalDrives, path, partitionNumber, update.DeviceName ?? string.Empty, string.Empty,
                (int?)update.Reserved, (int?)update.PreAlloc, (int?)update.Buffers, update.MaxTransfer, update.Mask,
                update.NoMount, update.Bootable, update.BootPriority, update.FileSystemBlockSize));
        }

        // export file systems to clone before existing file systems are updated or deleted, which changes their
        // numbers and data. cloned file systems are added from exported files
        var cloneFileSystemPaths = new Dictionary<PlannedFileSystem, string>();
        foreach (var fileSystem in cloneFileSystems)
        {
            var outputPath = System.IO.Path.Combine(_appState.AppDataPath, "filesystems");
            System.IO.Directory.CreateDirectory(outputPath);
            var fileSystemPath = System.IO.Path.Combine(outputPath, $"clone-{Guid.NewGuid():N}");
            await Run(new RdbFsExportCommand(_loggerFactory.CreateLogger<RdbFsExportCommand>(), commandHelper,
                physicalDrives, path, fileSystem.CloneNumber!.Value, fileSystemPath));
            cloneFileSystemPaths[fileSystem] = fileSystemPath;
        }

        // update existing file systems by number before deleting file systems changes their numbers
        foreach (var update in plan.UpdateFileSystems.OrderBy(x => x.Number))
        {
            await Run(new RdbFsUpdateCommand(_loggerFactory.CreateLogger<RdbFsUpdateCommand>(), commandHelper,
                physicalDrives, path, update.Number, update.DosType ?? string.Empty, update.Name ?? string.Empty,
                update.Path ?? string.Empty, update.Version, update.Revision));
        }

        // delete file systems from highest number, so file system numbers to delete are not changed by deleting
        foreach (var fileSystemNumber in plan.DeleteFileSystemNumbers.OrderByDescending(x => x))
        {
            await Run(new RdbFsDelCommand(_loggerFactory.CreateLogger<RdbFsDelCommand>(), commandHelper,
                physicalDrives, path, fileSystemNumber));
        }

        // add and import file systems, which replace existing file systems with same dos type. name and version are
        // set after adding, as file system name is set to name of file or name found in media and version is read
        // from version string of file system when added
        foreach (var fileSystem in plan.AddFileSystems)
        {
            if (fileSystem.IsImport)
            {
                await ThrowIfFileSystemNotInMediaAsync(commandHelper, fileSystem.Path, fileSystem.Name);
                await Run(new RdbFsImportCommand(_loggerFactory.CreateLogger<RdbFsImportCommand>(), commandHelper,
                    physicalDrives, path, fileSystem.Path, fileSystem.DosType, fileSystem.Name,
                    _appState.AppDataPath));
            }
            else if (cloneFileSystemPaths.TryGetValue(fileSystem, out var clonePath))
            {
                try
                {
                    await Run(new RdbFsAddCommand(_loggerFactory.CreateLogger<RdbFsAddCommand>(), commandHelper,
                        physicalDrives, path, clonePath, fileSystem.DosType, fileSystem.Name, fileSystem.Version,
                        fileSystem.Revision));
                }
                finally
                {
                    System.IO.File.Delete(clonePath);
                }
            }
            else
            {
                await Run(new RdbFsAddCommand(_loggerFactory.CreateLogger<RdbFsAddCommand>(), commandHelper,
                    physicalDrives, path, fileSystem.Path, fileSystem.DosType, fileSystem.Name, fileSystem.Version,
                    fileSystem.Revision));
            }

            var fileSystemNumber = await ReadRdbFileSystemNumberAsync(commandHelper, physicalDrives, path,
                fileSystem.DosType, token);
            await Run(new RdbFsUpdateCommand(_loggerFactory.CreateLogger<RdbFsUpdateCommand>(), commandHelper,
                physicalDrives, path, fileSystemNumber, string.Empty, fileSystem.Name, string.Empty, fileSystem.Version,
                fileSystem.Revision));
        }

        // add file systems used by new partitions, which are not already in rigid disk block
        if (isRdb)
        {
            var existingDosTypes = await ReadRdbDosTypesAsync(commandHelper, physicalDrives, path, token);
            foreach (var dosType in rdbDosTypes)
            {
                if (!existingDosTypes.Contains(dosType))
                {
                    // pfs3aio, smart file system and fast file system are added from media, other file systems
                    // must be added or imported to rigid disk block by plan
                    var (mediaPath, fileSystemName) = dosType switch
                    {
                        "PFS3" or "PDS3" => (plan.Pfs3FileSystemPath, "pfs3aio"),
                        _ when ViewModels.PartitionFileSystems.IsSmartFileSystem(dosType) =>
                            (plan.SmartFileSystemPath, "SmartFilesystem"),
                        _ when ViewModels.PartitionFileSystems.IsFastFileSystem(dosType) =>
                            (plan.FastFileSystemPath, "FastFileSystem"),
                        _ => throw new ImagingException(
                            $"File system with DOS type '{dosType}' not found in Rigid Disk Block. Import a file system with DOS type '{dosType}'")
                    };

                    var fileSystemPath = await PrepareRdbFileSystemAsync(commandHelper, mediaPath, fileSystemName,
                        token);
                    await Run(new RdbFsAddCommand(_loggerFactory.CreateLogger<RdbFsAddCommand>(), commandHelper,
                        physicalDrives, path, fileSystemPath, dosType, string.Empty, null, null));
                }
                else
                {
                    stepsExecuted++;
                    ReportStep();
                }
            }
        }

        // add partitions ordered by start offset
        foreach (var partition in plan.AddPartitions.OrderBy(x => x.StartOffset))
        {
            var startSector = partition.StartOffset / 512;
            var endSector = (partition.StartOffset + partition.Size) / 512 - 1;
            await Run(plan.TableType switch
            {
                PartitionTableType.MasterBootRecord => new MbrPartAddCommand(
                    _loggerFactory.CreateLogger<MbrPartAddCommand>(), commandHelper, physicalDrives, path,
                    partition.IsPiStorm
                        ? nameof(MbrPartType.PiStormRdb)
                        : string.IsNullOrWhiteSpace(partition.PartitionType)
                            ? GetMbrPartType(partition.FileSystem)
                            : partition.PartitionType,
                    new Size(partition.Size, Unit.Bytes), startSector,
                    endSector, partition.Bootable),
                PartitionTableType.GuidPartitionTable => new GptPartAddCommand(
                    _loggerFactory.CreateLogger<GptPartAddCommand>(), commandHelper, physicalDrives, path,
                    partition.IsPiStorm
                        ? Core.Constants.GuidPartitionTypes.PiStormRdb.ToString()
                        : string.IsNullOrWhiteSpace(partition.PartitionType)
                            ? GetGptPartType(partition.FileSystem).ToString()
                            : partition.PartitionType,
                    partition.IsPiStorm ? Core.Constants.FileSystemNames.PiStormRdb : partition.Label,
                    new Size(partition.Size, Unit.Bytes), startSector, endSector),
                PartitionTableType.RigidDiskBlock => new RdbPartAddCommand(
                    _loggerFactory.CreateLogger<RdbPartAddCommand>(), commandHelper, physicalDrives, path,
                    partition.DeviceName, GetDosType(partition.FileSystem), new Size(partition.Size, Unit.Bytes),
                    partition.RdbProperties.Reserved, partition.RdbProperties.PreAlloc,
                    partition.RdbProperties.Buffers, partition.RdbProperties.MaxTransfer, partition.RdbProperties.Mask,
                    partition.RdbProperties.NoMount, partition.Bootable, partition.RdbProperties.BootPriority,
                    partition.RdbProperties.FileSystemBlockSize, plan.UseExperimental,
                    (uint)(partition.StartOffset / plan.CylinderSize)),
                _ => throw new ImagingException($"Unsupported partition table '{plan.TableType}'")
            });
        }

        // format new and existing partitions using partition numbers read from partition table after changes
        var partitionNumbers = await ReadPartitionNumbersAsync(commandHelper, physicalDrives, path,
            plan.TableType, token);
        foreach (var partition in plan.AddPartitions.Concat(plan.FormatPartitions).OrderBy(x => x.StartOffset))
        {
            // PiStorm partitions contain a rigid disk block partitioned by another plan and are not formatted.
            // partitions with partition types without a supported file system are only added
            if (partition.IsPiStorm || !partition.Format)
            {
                stepsExecuted++;
                ReportStep();
                continue;
            }

            if (!partitionNumbers.TryGetValue(partition.StartOffset, out var partitionNumber))
            {
                throw new ImagingException(
                    $"Partition at offset {partition.StartOffset} not found in partition table after partitioning");
            }

            await Run(plan.TableType switch
            {
                PartitionTableType.MasterBootRecord => new MbrPartFormatCommand(
                    _loggerFactory.CreateLogger<MbrPartFormatCommand>(), commandHelper, physicalDrives, path,
                    partitionNumber, partition.Label, GetMbrPartType(partition.FileSystem), partition.ClusterSize),
                PartitionTableType.GuidPartitionTable => new GptPartFormatCommand(
                    _loggerFactory.CreateLogger<GptPartFormatCommand>(), commandHelper, physicalDrives, path,
                    partitionNumber, GetGptPartType(partition.FileSystem), partition.Label, partition.ClusterSize),
                PartitionTableType.RigidDiskBlock => new RdbPartFormatCommand(
                    _loggerFactory.CreateLogger<RdbPartFormatCommand>(), commandHelper, physicalDrives, path,
                    partitionNumber, partition.Label, false, string.Empty, string.Empty),
                _ => throw new ImagingException($"Unsupported partition table '{plan.TableType}'")
            });
        }

        if (physicalDrives.Any(x => plan.Path.StartsWith(x.Path, StringComparison.OrdinalIgnoreCase)))
            await commandHelper.RescanPhysicalDrives();

        stepsExecuted = steps;
        ReportStep();
    }

    public async Task ExportRdbFileSystemAsync(string path, bool byteswap, int fileSystemNumber, string outputPath,
        CancellationToken cancellationToken)
    {
        var physicalDrives = await GetPhysicalDrivesAsync();
        using var commandHelper = CreateCommandHelper();
        ThrowIfFaulted(await new RdbFsExportCommand(_loggerFactory.CreateLogger<RdbFsExportCommand>(), commandHelper,
                physicalDrives, string.Concat(byteswap ? "+bs:" : string.Empty, path), fileSystemNumber, outputPath)
            .Execute(cancellationToken));
    }

    public async Task<RdbFileSystemInfo?> FindRdbFileSystemAsync(string mediaPath, string fileSystemName)
    {
        using var commandHelper = CreateCommandHelper();
        var findResult = await AmigaFileSystemHelper.FindFileSystemInMedia(commandHelper, mediaPath, fileSystemName);
        if (findResult.IsFaulted)
            throw new ImagingException(findResult.Error?.Message ?? $"Failed to read '{mediaPath}'");

        var (name, data) = findResult.Value;
        if (data.Length == 0)
            return null;

        var version = Hst.Amiga.VersionStrings.VersionStringReader.Read(data);
        return new RdbFileSystemInfo(name, data.Length, ViewModels.RdbFileSystemEntry.FormatVersion(version));
    }

    /// <summary>
    /// Throw, if file system is not found in media. Import command adds an empty file system, if it's not found.
    /// Media from urls are downloaded by import command and not checked.
    /// </summary>
    private static async Task ThrowIfFileSystemNotInMediaAsync(ICommandHelper commandHelper, string mediaPath,
        string fileSystemName)
    {
        if (mediaPath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return;

        var findResult = await AmigaFileSystemHelper.FindFileSystemInMedia(commandHelper, mediaPath, fileSystemName);
        if (findResult.IsFaulted)
            throw new ImagingException(findResult.Error?.Message ?? $"Failed to read '{mediaPath}'");
        if (findResult.Value.Item2.Length == 0)
            throw new ImagingException($"File system '{fileSystemName}' not found in '{mediaPath}'");
    }

    /// <summary>
    /// Read number of file system with dos type in rigid disk block.
    /// </summary>
    private async Task<int> ReadRdbFileSystemNumberAsync(ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, string dosType, CancellationToken token)
    {
        var diskInfo = await ReadDiskInfoAsync(commandHelper, physicalDrives, path, token);
        var fileSystems = (diskInfo?.RigidDiskBlock?.FileSystemHeaderBlocks ?? []).ToList();
        var index = fileSystems.FindIndex(x => string.Equals(x.DosTypeFormatted.Replace("\\", string.Empty),
            dosType, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            throw new ImagingException($"File system with DOS type '{dosType}' not found in Rigid Disk Block after adding it");
        return index + 1;
    }

    private static string GetMbrPartType(string fileSystem) => fileSystem switch
    {
        "fat32" => MbrPartType.Fat32Lba.ToString(),
        "exfat" => MbrPartType.ExFat.ToString(),
        "ntfs" => MbrPartType.Ntfs.ToString(),
        _ => throw new ImagingException($"Unsupported Master Boot Record file system '{fileSystem}'")
    };

    private static GptPartType GetGptPartType(string fileSystem) => fileSystem switch
    {
        "fat32" => GptPartType.Fat32,
        "exfat" => GptPartType.ExFat,
        "ntfs" => GptPartType.Ntfs,
        _ => throw new ImagingException($"Unsupported Guid Partition Table file system '{fileSystem}'")
    };

    private static string GetDosType(string fileSystem) => fileSystem.ToUpperInvariant();

    /// <summary>
    /// Erase existing partition tables by writing zeros to first 10MB of disk, same as format.
    /// </summary>
    private static async Task ErasePartitionTablesAsync(ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, CancellationToken token)
    {
        var mediaResult = await commandHelper.GetWritableMedia(physicalDrives, path);
        if (mediaResult.IsFaulted)
            throw new ImagingException(mediaResult.Error?.Message ?? $"Failed to open '{path}'");

        using var media = mediaResult.Value;
        await using var stream = media.Stream;
        var eraseSize = Math.Min(media.Size, 10L * 1024 * 1024) / 512 * 512;
        using var streamCopier = new StreamCopier();
        await streamCopier.Copy(token, new System.IO.MemoryStream(new byte[eraseSize]), stream, eraseSize, 0, 0);
    }

    /// <summary>
    /// Erase sectors 1 to 15, which rigid disk block can be written to, keeping master boot record in sector 0.
    /// Prevents an existing rigid disk block in another sector from being found before the new rigid disk block.
    /// First 16 sectors are read and written as a whole to keep writes aligned for physical disks.
    /// </summary>
    private static async Task EraseRigidDiskBlockSectorsAsync(ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, CancellationToken token)
    {
        var mediaResult = await commandHelper.GetWritableMedia(physicalDrives, path);
        if (mediaResult.IsFaulted)
            throw new ImagingException(mediaResult.Error?.Message ?? $"Failed to open '{path}'");

        using var media = mediaResult.Value;
        await using var stream = media.Stream;
        var sectors = new byte[16 * 512];
        stream.Position = 0;
        await stream.ReadExactlyAsync(sectors, token);
        Array.Clear(sectors, 512, sectors.Length - 512);
        stream.Position = 0;
        await stream.WriteAsync(sectors, token);
        await stream.FlushAsync(token);
    }

    private async Task<DiskInfo?> ReadDiskInfoAsync(ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, CancellationToken token)
    {
        var infoCommand = new InfoCommand(_loggerFactory.CreateLogger<InfoCommand>(), commandHelper, physicalDrives,
            path, false);
        DiskInfo? diskInfo = null;
        infoCommand.DiskInfoRead += (_, args) => diskInfo = args.MediaInfo?.DiskInfo;
        ThrowIfFaulted(await infoCommand.Execute(token));
        return diskInfo;
    }

    private async Task<HashSet<string>> ReadRdbDosTypesAsync(ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, CancellationToken token)
    {
        var diskInfo = await ReadDiskInfoAsync(commandHelper, physicalDrives, path, token);
        return (diskInfo?.RigidDiskBlock?.FileSystemHeaderBlocks ?? [])
            .Select(x => x.DosTypeFormatted.Replace("\\", string.Empty))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Read partition numbers by start offset from partition table.
    /// </summary>
    private async Task<Dictionary<long, int>> ReadPartitionNumbersAsync(ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, PartitionTableType tableType,
        CancellationToken token)
    {
        var diskInfo = await ReadDiskInfoAsync(commandHelper, physicalDrives, path, token);
        var partitionTablePart = tableType switch
        {
            PartitionTableType.MasterBootRecord => diskInfo?.MbrPartitionTablePart,
            PartitionTableType.GuidPartitionTable => diskInfo?.GptPartitionTablePart,
            PartitionTableType.RigidDiskBlock => diskInfo?.RdbPartitionTablePart,
            _ => null
        };

        var partitionNumbers = new Dictionary<long, int>();
        foreach (var part in (partitionTablePart?.Parts ?? [])
                 .Where(x => x.PartType == PartType.Partition && x.PartitionNumber.HasValue))
        {
            partitionNumbers.TryAdd(part.StartOffset, part.PartitionNumber!.Value);
        }

        return partitionNumbers;
    }

    /// <summary>
    /// Prepare file system file for rigid disk block by downloading it, if path is an url, and finding file system
    /// in media like lha, adf or iso.
    /// </summary>
    private async Task<string> PrepareRdbFileSystemAsync(ICommandHelper commandHelper, string? mediaPath,
        string fileSystemName, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(mediaPath))
            throw new ImagingException($"Path to media with file system '{fileSystemName}' is required");

        if (mediaPath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            mediaPath = await FileSystemHelper.DownloadFile(mediaPath, _appState.AppDataPath,
                System.IO.Path.GetFileName(new Uri(mediaPath).LocalPath));

        var findResult = await AmigaFileSystemHelper.FindFileSystemInMedia(commandHelper, mediaPath, fileSystemName);
        if (findResult.IsFaulted)
            throw new ImagingException(findResult.Error?.Message ?? $"Failed to read '{mediaPath}'");

        var (name, data) = findResult.Value;
        if (data.Length == 0)
            throw new ImagingException($"File system '{fileSystemName}' not found in '{mediaPath}'");

        var outputPath = System.IO.Path.Combine(_appState.AppDataPath, "filesystems");
        System.IO.Directory.CreateDirectory(outputPath);
        var fileSystemPath = System.IO.Path.Combine(outputPath,
            string.IsNullOrWhiteSpace(name) ? fileSystemName : System.IO.Path.GetFileName(name));
        await System.IO.File.WriteAllBytesAsync(fileSystemPath, data, token);

        return fileSystemPath;
    }

    public Task<RecoveryReport> ScanPartitionTableAsync(string path, PartitionTableType? partitionTableType,
        bool byteswap, string logPath, IProgress<ProgressModel> progress, CancellationToken cancellationToken, IProgress<string>? details = null) =>
        RecoverAsync("Scanning partition table", progress, details, cancellationToken, (commandHelper, physicalDrives) =>
            new PartitionTableScanCommand(_loggerFactory.CreateLogger<PartitionTableScanCommand>(), commandHelper,
                physicalDrives, GetRecoveryPath(path, byteswap), logPath, partitionTableType));

    public Task<RecoveryReport> RepairPartitionTableAsync(string path, PartitionTableType? partitionTableType,
        RecoveryMode rdbMode, bool byteswap, string logPath, IProgress<ProgressModel> progress,
        CancellationToken cancellationToken, IProgress<string>? details = null) =>
        RecoverAsync("Repairing partition table", progress, details, cancellationToken, (commandHelper, physicalDrives) =>
            new PartitionTableRepairCommand(_loggerFactory.CreateLogger<PartitionTableRepairCommand>(),
                commandHelper, physicalDrives, GetRecoveryPath(path, byteswap), logPath, partitionTableType,
                rdbMode));

    public Task<RecoveryReport> ScanFileSystemAsync(string path, bool byteswap, string logPath,
        IProgress<ProgressModel> progress, CancellationToken cancellationToken, IProgress<string>? details = null) =>
        RecoverAsync("Scanning file system", progress, details, cancellationToken, (commandHelper, physicalDrives) =>
            new FsScanCommand(_loggerFactory.CreateLogger<FsScanCommand>(), commandHelper, physicalDrives,
                GetRecoveryPath(path, byteswap), logPath));

    public Task<RecoveryReport> RepairFileSystemAsync(string path, bool byteswap, string logPath,
        IProgress<ProgressModel> progress, CancellationToken cancellationToken, IProgress<string>? details = null) =>
        RecoverAsync("Repairing file system", progress, details, cancellationToken, (commandHelper, physicalDrives) =>
            new FsRepairCommand(_loggerFactory.CreateLogger<FsRepairCommand>(), commandHelper, physicalDrives,
                GetRecoveryPath(path, byteswap), logPath));

    public Task<RecoveryReport> SalvageFileSystemAsync(string path, string outputPath, UaeMetadata uaeMetadata,
        bool salvageOrphans, bool byteswap, string logPath, IProgress<ProgressModel> progress,
        CancellationToken cancellationToken, IProgress<string>? details = null) =>
        RecoverAsync("Salvaging file system", progress, details, cancellationToken, (commandHelper, physicalDrives) =>
            new FsSalvageCommand(_loggerFactory.CreateLogger<FsSalvageCommand>(), commandHelper, physicalDrives,
                GetRecoveryPath(path, byteswap), outputPath, uaeMetadata, salvageOrphans, logPath));

    public Task<RecoveryReport> FullScanAsync(string path, bool byteswap, string logPath,
        IProgress<ProgressModel> progress, CancellationToken cancellationToken, IProgress<string>? details = null) =>
        RecoverAsync("Scanning partition tables and file systems", progress, details, cancellationToken,
            (commandHelper, physicalDrives) =>
                new FullScanCommand(_loggerFactory.CreateLogger<FullScanCommand>(), commandHelper,
                    physicalDrives, GetRecoveryPath(path, byteswap), logPath));

    public Task<RecoveryReport> FullRepairAsync(string path, RecoveryMode rdbMode, bool byteswap, string logPath,
        IProgress<ProgressModel> progress, CancellationToken cancellationToken, IProgress<string>? details = null) =>
        RecoverAsync("Repairing partition tables and file systems", progress, details, cancellationToken,
            (commandHelper, physicalDrives) =>
                new FullRepairCommand(_loggerFactory.CreateLogger<FullRepairCommand>(), commandHelper,
                    physicalDrives, GetRecoveryPath(path, byteswap), logPath, rdbMode));

    private static string GetRecoveryPath(string path, bool byteswap) =>
        string.Concat(byteswap ? "+bs:" : string.Empty, path);

    /// <summary>
    /// Run recovery command and return report.
    /// </summary>
    private async Task<RecoveryReport> RecoverAsync<T>(string title, IProgress<ProgressModel> progress,
        IProgress<string>? details, CancellationToken cancellationToken,
        Func<ICommandHelper, IEnumerable<IPhysicalDrive>, T> createCommand)
        where T : CommandBase, IRecoveryCommand
    {
        var physicalDrives = await GetPhysicalDrivesAsync();
        progress.Report(new ProgressModel { Title = title, IsIndeterminate = true });
        using var commandHelper = CreateCommandHelper();

        var cmd = createCommand(commandHelper, physicalDrives);
        RecoveryReport? report = null;
        cmd.RecoveryReportRead += (_, args) => report = args.Report;
        cmd.LogLineWritten += (_, line) => details?.Report(line);
        string? stage = null;
        cmd.InformationMessage += (_, message) =>
        {
            stage = message;
            progress.Report(new ProgressModel { Title = title, Stage = stage, IsIndeterminate = true });
        };
        cmd.DataProcessed += (_, args) => progress.Report(MapProgress(title, args, stage));

        var result = await cmd.Execute(cancellationToken);
        ThrowIfFaulted(result);

        return report ?? throw new ImagingException("Recovery operation didn't return a report");
    }

    public async Task<long> GetMinPartitionSizeAsync(string path, bool byteswap, PartitionTableType tableType,
        int partitionNumber, CancellationToken cancellationToken)
    {
        // calculated in background without cache, so it doesn't use same cache files as running tasks
        var physicalDrives = await GetPhysicalDrivesAsync();
        using var commandHelper = new CommandHelper(_loggerFactory.CreateLogger<ICommandHelper>(),
            _appState.IsAdministrator, _appState.Settings.SparseFiles, false, _appState.Settings.CacheType);
        var mediaPath = string.Concat(byteswap ? "+bs:" : string.Empty, path);
        if (tableType == PartitionTableType.RigidDiskBlock)
        {
            var rdbCommand = new RdbPartMinSizeCommand(_loggerFactory.CreateLogger<RdbPartMinSizeCommand>(),
                commandHelper, physicalDrives, mediaPath, partitionNumber);
            ThrowIfFaulted(await rdbCommand.Execute(cancellationToken));
            return rdbCommand.MinSize;
        }

        var command = new PartMinSizeCommand(_loggerFactory.CreateLogger<PartMinSizeCommand>(), commandHelper,
            physicalDrives, tableType, mediaPath, partitionNumber);
        ThrowIfFaulted(await command.Execute(cancellationToken));
        return command.MinSize;
    }

    private async Task<List<IPhysicalDrive>> GetPhysicalDrivesAsync()
    {
        var physicalDriveManager = CreatePhysicalDriveManager();
        return (await physicalDriveManager.GetPhysicalDrives(_appState.Settings.AllPhysicalDrives)).ToList();
    }

    private IPhysicalDriveManager CreatePhysicalDriveManager()
    {
        if (Hst.Core.OperatingSystem.IsWindows())
            return new WindowsPhysicalDriveManager(_loggerFactory.CreateLogger<WindowsPhysicalDriveManager>());
        if (Hst.Core.OperatingSystem.IsMacOs())
            return new MacOsPhysicalDriveManager(_loggerFactory.CreateLogger<MacOsPhysicalDriveManager>());
        if (Hst.Core.OperatingSystem.IsLinux())
            return new LinuxPhysicalDriveManager(_loggerFactory.CreateLogger<LinuxPhysicalDriveManager>());
        return new StaticPhysicalDriveManager([]);
    }

    private CommandHelper CreateCommandHelper() =>
        new(_loggerFactory.CreateLogger<ICommandHelper>(),
            _appState.IsAdministrator,
            _appState.Settings.SparseFiles,
            _appState.Settings.UseCache,
            _appState.Settings.CacheType);

    /// <summary>
    /// Get stage for writing data to cache, if use cache is enabled and destination is cached.
    /// Command helper only caches physical drives and vhd image files, other image files are written directly.
    /// </summary>
    private string? GetCacheStage(string destinationPath, IEnumerable<IPhysicalDrive> physicalDrives) =>
        _appState.Settings.UseCache && IsCachedMedia(destinationPath, physicalDrives)
            ? WritingToCacheStage
            : null;

    private static bool IsCachedMedia(string path, IEnumerable<IPhysicalDrive> physicalDrives)
    {
        // vhd image file or part of it, e.g. "disk.vhd" or "disk.vhd\mbr\1"
        if (path.Split('\\', '/').Any(x => x.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // physical drive or part of it, e.g. "\\.\PhysicalDrive2" or "\\.\PhysicalDrive2\mbr\1"
        return physicalDrives.Any(x =>
            path.Equals(x.Path, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(x.Path + "\\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(x.Path + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static ProgressModel MapProgress(string title, DataProcessedEventArgs args, string? stage) => new()
    {
        Title = title,
        Stage = stage,
        IsComplete = false,
        PercentComplete = args.PercentComplete,
        IsIndeterminate = args.Indeterminate,
        BytesPerSecond = args.BytesPerSecond,
        BytesProcessed = args.BytesProcessed,
        BytesRemaining = args.Indeterminate ? null : args.BytesRemaining,
        BytesTotal = args.Indeterminate ? null : args.BytesTotal,
        MillisecondsElapsed = args.PercentComplete > 0 || args.Indeterminate ? (long)args.TimeElapsed.TotalMilliseconds : null,
        MillisecondsRemaining = args.PercentComplete > 0 && !args.Indeterminate ? (long)args.TimeRemaining.TotalMilliseconds : null,
        MillisecondsTotal = args.PercentComplete > 0 && !args.Indeterminate ? (long)args.TimeTotal.TotalMilliseconds : null
    };

    /// <summary>
    /// Track cache used by task. Writes to physical disks and vhd image files are cached, when use cache is enabled,
    /// and flushed to the destination when it's closed after data is processed.
    /// Reports progress of flushing cache to destination, as that is when data is actually written.
    /// Discards cached writes when cancelled, so cancel doesn't flush cached data to the destination, which can
    /// take minutes for physical disks.
    /// </summary>
    private static CacheTracker TrackCache(IProgress<ProgressModel> progress, CancellationToken cancellationToken)
    {
        // command gets its own token cancelled after cached writes are discarded. cancelling a token runs callbacks
        // in reverse order, so discarding on the same token could run after the command has seen the cancel and
        // flushed the cache when closing the destination
        var commandCancellationTokenSource = new CancellationTokenSource();
        var discardOnCancel = cancellationToken.Register(() =>
        {
            CacheHelper.DiscardCachedWrites();
            commandCancellationTokenSource.Cancel();
        });
        CommandLogger.Instance.DataProcessed += OnDataProcessed;

        return new CacheTracker(commandCancellationTokenSource.Token, Disposable.Create(() =>
        {
            CommandLogger.Instance.DataProcessed -= OnDataProcessed;
            discardOnCancel.Dispose();
            commandCancellationTokenSource.Dispose();
        }));

        void OnDataProcessed(object? sender, DataProcessedEventArgs args)
        {
            var progressModel = MapProgress("Flushing cache", args, WritingCachedDataStage);
            progressModel.IsCacheFlush = true;
            progress.Report(progressModel);
        }
    }

    /// <summary>
    /// Cache tracked for a task with cancellation token to use for commands.
    /// </summary>
    private sealed class CacheTracker(CancellationToken token, IDisposable disposable) : IDisposable
    {
        public CancellationToken Token { get; } = token;

        public void Dispose() => disposable.Dispose();
    }

    private static void ThrowIfFaulted(Hst.Core.Result result)
    {
        if (result.IsFaulted)
            throw new ImagingException(result.Error?.Message ?? "Command failed without an error message");
    }
}

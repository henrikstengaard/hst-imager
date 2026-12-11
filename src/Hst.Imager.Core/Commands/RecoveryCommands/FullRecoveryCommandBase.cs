using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Amiga.RigidDiskBlocks.Recovery;
using Hst.Core;
using Hst.Imager.Core.FileSystems.ExFat.Doctor;
using Hst.Imager.Core.FileSystems.Ext.Doctor;
using Hst.Imager.Core.FileSystems.Fat32.Doctor;
using Hst.Imager.Core.FileSystems.Ntfs.Doctor;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Full scan or repair of disk scanning or repairing partition tables, then reading partitions and scanning or
/// repairing Amiga file systems in rigid disk block partitions and FAT32, NTFS, exFAT and ext2/3/4 file systems in
/// master boot record and guid partition table partitions. A disk includes PiStorm rigid disk blocks in master boot record and guid
/// partition table partitions. Partition table and file system results are written to the same log file and combined
/// in one report.
/// </summary>
public abstract class FullRecoveryCommandBase(
    ILogger logger,
    ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives,
    string path,
    string logPath)
    : CommandBase, IRecoveryCommand
{
    public event EventHandler<RecoveryReportReadEventArgs> RecoveryReportRead;
    public event EventHandler<string> LogLineWritten;

    /// <summary>
    /// Full recovery operation, full scan or full repair.
    /// </summary>
    protected abstract RecoveryOperation Operation { get; }

    /// <summary>
    /// Full recovery repairs and writes to disk.
    /// </summary>
    protected abstract bool Repair { get; }

    /// <summary>
    /// Options written to log file header.
    /// </summary>
    protected virtual (string Name, object Value)[] LogOptions => [];

    /// <summary>
    /// Create command to scan or repair partition tables at path.
    /// </summary>
    protected abstract RecoveryCommandBase CreatePartitionTableCommand(List<IPhysicalDrive> drives,
        string partitionTablePath, string fullLogPath);

    /// <summary>
    /// Create command to scan or repair file system in partition at path.
    /// </summary>
    protected abstract RecoveryCommandBase CreateFileSystemCommand(List<IPhysicalDrive> drives,
        string partitionPath, string fullLogPath);

    private string Verb => Repair ? "repair" : "scan";
    private string Title => Repair ? "Full repair" : "Full scan";

    public override async Task<Result> Execute(CancellationToken token)
    {
        var mediaResult = commandHelper.ResolveMedia(path);
        if (mediaResult.IsFaulted)
        {
            return new Result(mediaResult.Error);
        }

        var resolvedMedia = mediaResult.Value;
        var separator = resolvedMedia.DirectorySeparatorChar;
        var pathComponents = (resolvedMedia.FileSystemPath ?? string.Empty)
            .Split(separator, StringSplitOptions.RemoveEmptyEntries);

        if (!IsValidPath(pathComponents))
        {
            return new Result(new Error(
                $"Invalid path '{path}' for full {Verb}, expected disk or disk with partition table, e.g. 'disk.img' or 'disk.img{separator}rdb'"));
        }

        var drives = physicalDrives.ToList();
        var isPhysicalDrive = drives.Any(x =>
            x.Path.Equals(resolvedMedia.MediaPath, StringComparison.OrdinalIgnoreCase));
        var logFile = string.IsNullOrWhiteSpace(logPath)
            ? RecoveryLogPath.GetDefault(resolvedMedia.MediaPath, isPhysicalDrive, Operation)
            : logPath;

        // create log file with header for full recovery. partition table and file system results are appended
        string fullLogPath;
        try
        {
            using var log = CreateLog(logFile, false);
            log.WriteHeader(Operation, path, LogOptions);
            fullLogPath = log.Path;
        }
        catch (Exception e)
        {
            return new Result(new Error($"Failed to create log file '{logFile}': {e.Message}"));
        }

        var report = new RecoveryReport
        {
            Operation = Operation,
            Target = path,
            LogPath = fullLogPath,
            FileSystemsChecked = 0
        };

        OnInformationMessage($"Writing log to '{fullLogPath}'");

        await RecoverPartitionTables(drives, fullLogPath, path, string.Empty, report, token);

        // PiStorm partitions are read after partition tables are repaired, as they can be missing before repair
        var piStormRdbPartitions = pathComponents.Length == 0 && !token.IsCancellationRequested
            ? await ReadPiStormRdbPartitions(drives, report)
            : [];

        if (!token.IsCancellationRequested)
        {
            await RecoverFileSystems(drives, fullLogPath, separator, pathComponents, piStormRdbPartitions.Count > 0,
                report, token);
        }

        if (!token.IsCancellationRequested)
        {
            await RecoverPartitionFileSystems(drives, fullLogPath, separator, pathComponents, report, token);
        }

        foreach (var (partitionTable, partitionNumber) in piStormRdbPartitions)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            var rigidDiskBlockPath = string.Concat(path.TrimEnd('\\', '/'), separator, partitionTable, separator,
                partitionNumber, separator, "rdb");
            var name = $"PiStorm {partitionTable.ToUpperInvariant()} partition #{partitionNumber}: ";

            await RecoverPartitionTables(drives, fullLogPath, rigidDiskBlockPath, name, report, token);

            if (!token.IsCancellationRequested)
            {
                await RecoverRigidDiskBlockFileSystems(drives, fullLogPath, separator, rigidDiskBlockPath, name, true,
                    report, token);
            }
        }

        report.Aborted |= token.IsCancellationRequested;

        try
        {
            using var log = CreateLog(fullLogPath, true);
            log.WriteRaw(string.Empty);
            log.WriteRaw(Title);
            log.WriteRaw(new string('=', Title.Length));
            log.WriteReport(report);
        }
        catch (Exception e)
        {
            logger?.LogError(e, "Failed to write full {Verb} summary to log file", Verb);
        }

        RecoveryReportRead?.Invoke(this, new RecoveryReportReadEventArgs(report));

        return report.Aborted
            ? new Result(new Error($"{Title} was cancelled"))
            : new Result();
    }

    private RecoveryLogWriter CreateLog(string file, bool append)
    {
        var log = new RecoveryLogWriter(file, append);
        log.LineWritten += (_, line) => LogLineWritten?.Invoke(this, line);
        return log;
    }

    /// <summary>
    /// Path is disk, partition table or PiStorm rigid disk block, e.g. "disk.img", "disk.img\rdb" or
    /// "disk.img\mbr\2\rdb".
    /// </summary>
    private static bool IsValidPath(string[] pathComponents) => pathComponents.Length switch
    {
        0 => true,
        1 => pathComponents[0].ToLowerInvariant() is "rdb" or "mbr" or "gpt",
        3 => pathComponents[0].ToLowerInvariant() is "mbr" or "gpt" &&
             int.TryParse(pathComponents[1], out _) &&
             pathComponents[2].Equals("rdb", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    /// <summary>
    /// Read partition table and number of PiStorm rigid disk block partitions in disk.
    /// </summary>
    private async Task<IReadOnlyList<(string PartitionTable, int PartitionNumber)>> ReadPiStormRdbPartitions(
        List<IPhysicalDrive> drives, RecoveryReport report)
    {
        var mediaResult = commandHelper.ResolveMedia(path);
        var openResult = mediaResult.IsFaulted
            ? new Result<Media>(mediaResult.Error)
            : await commandHelper.GetReadableMedia(drives, mediaResult.Value.MediaPath, mediaResult.Value.Modifiers);
        if (openResult.IsFaulted)
        {
            report.AddIssue(RecoveryIssueLevel.Error,
                $"Failed to read PiStorm partitions: {openResult.Error.Message}");
            return [];
        }

        using var media = openResult.Value;
        return MediaHelper.GetPiStormRdbPartitions(media);
    }

    /// <summary>
    /// Scan or repair partition tables at path and add result to report with name in front of issues and stats.
    /// </summary>
    private async Task RecoverPartitionTables(List<IPhysicalDrive> drives, string fullLogPath,
        string partitionTablePath, string name, RecoveryReport report, CancellationToken token)
    {
        OnInformationMessage($"{(Repair ? "Repairing" : "Scanning")} partition tables in '{partitionTablePath}'");

        var command = CreatePartitionTableCommand(drives, partitionTablePath, fullLogPath);
        command.AppendLog = true;

        var (result, partitionTableReport) = await Run(command, token);

        if (partitionTableReport != null)
        {
            report.TargetType = name.Length == 0
                ? partitionTableReport.TargetType
                : $"{report.TargetType}, PiStorm {partitionTableReport.TargetType}";
            report.PartitionTablesFound = Add(report.PartitionTablesFound, partitionTableReport.PartitionTablesFound);
            report.PartitionsFound = Add(report.PartitionsFound, partitionTableReport.PartitionsFound);
            report.FileSystemsFound = Add(report.FileSystemsFound, partitionTableReport.FileSystemsFound);
            report.Written |= partitionTableReport.Written;
            report.Aborted |= partitionTableReport.Aborted;
            foreach (var issue in partitionTableReport.Issues)
            {
                report.AddIssue(issue.Level, $"{name}{issue.Message}", issue.Block, issue.Path, issue.Fixed);
            }

            foreach (var stat in partitionTableReport.Stats)
            {
                report.AddStat($"{name}{stat.Key}", stat.Value);
            }
        }

        if (result.IsFaulted)
        {
            report.AddIssue(RecoveryIssueLevel.Error, $"{name}Partition table {Verb} failed: {result.Error.Message}");
        }
    }

    private static int? Add(int? total, int? count) => count.HasValue ? (total ?? 0) + count : total;

    private async Task RecoverFileSystems(List<IPhysicalDrive> drives, string fullLogPath, string separator,
        string[] pathComponents, bool hasPiStormRdb, RecoveryReport report, CancellationToken token)
    {
        // amiga file systems are scanned or repaired in rigid disk block partitions
        var rigidDiskBlockPath = pathComponents.Length == 0
            ? string.Concat(path.TrimEnd('\\', '/'), separator, "rdb")
            : pathComponents[^1].Equals("rdb", StringComparison.OrdinalIgnoreCase)
                ? path
                : null;

        if (rigidDiskBlockPath == null)
        {
            return;
        }

        // disk without rigid disk block, e.g. master boot record or guid partition table disk
        var rigidDiskBlockExpected = pathComponents.Length > 0 || (report.TargetType ?? string.Empty).Contains("RDB");
        if (!rigidDiskBlockExpected && hasPiStormRdb)
        {
            return;
        }

        await RecoverRigidDiskBlockFileSystems(drives, fullLogPath, separator, rigidDiskBlockPath, string.Empty,
            rigidDiskBlockExpected, report, token);
    }

    /// <summary>
    /// Scan or repair file systems in partitions of rigid disk block at path and add result to report with name in
    /// front of issues and stats.
    /// </summary>
    private async Task RecoverRigidDiskBlockFileSystems(List<IPhysicalDrive> drives, string fullLogPath,
        string separator, string rigidDiskBlockPath, string name, bool rigidDiskBlockExpected, RecoveryReport report,
        CancellationToken token)
    {
        OnInformationMessage($"Reading partitions in rigid disk block at '{rigidDiskBlockPath}'");

        var partitionBlocks = await ReadPartitionBlocks(drives, rigidDiskBlockPath);
        if (partitionBlocks == null)
        {
            report.AddIssue(rigidDiskBlockExpected ? RecoveryIssueLevel.Error : RecoveryIssueLevel.Info,
                rigidDiskBlockExpected
                    ? Repair
                        ? $"{name}Rigid disk block can't be read after partition table repair, file systems in partitions can't be repaired"
                        : $"{name}Rigid disk block can't be read, file systems in partitions can't be scanned"
                    : $"No rigid disk block found, no Amiga file systems in rigid disk block partitions to {Verb}");
            return;
        }

        for (var i = 0; i < partitionBlocks.Count; i++)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var partitionBlock = partitionBlocks[i];
            var driveName = string.Concat(name, string.IsNullOrWhiteSpace(partitionBlock.DriveName)
                ? $"Partition #{i + 1}"
                : partitionBlock.DriveName);

            if (!RecoveryFileSystems.IsSupported(partitionBlock.DosTypeFormatted))
            {
                report.AddIssue(RecoveryIssueLevel.Info,
                    $"{driveName}: File system with dos type '{partitionBlock.DosTypeFormatted}' is not supported, skipped");
                continue;
            }

            await RecoverFileSystem(drives, fullLogPath, string.Concat(rigidDiskBlockPath, separator, i + 1),
                driveName, report, token);
        }
    }

    /// <summary>
    /// Scan or repair FAT32, NTFS, exFAT and ext2/3/4 file systems in master boot record or guid partition table
    /// partitions of disk path or partition table path, e.g. "disk.img" or "disk.img\mbr". Guid partition table is used for disk
    /// path, if present. Otherwise master boot record.
    /// </summary>
    private async Task RecoverPartitionFileSystems(List<IPhysicalDrive> drives, string fullLogPath,
        string separator, string[] pathComponents, RecoveryReport report, CancellationToken token)
    {
        string[] partitionTables = pathComponents.Length switch
        {
            0 => ["gpt", "mbr"],
            1 when pathComponents[0].ToLowerInvariant() is "mbr" or "gpt" => [pathComponents[0].ToLowerInvariant()],
            _ => []
        };

        if (partitionTables.Length == 0)
        {
            return;
        }

        var partitions = await ReadPartitions(drives, partitionTables);
        foreach (var (partition, isSupported) in partitions)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            var name = $"{partition.PartitionTable.ToUpperInvariant()} partition #{partition.Number}";
            if (!isSupported)
            {
                report.AddIssue(RecoveryIssueLevel.Info, $"{name}: File system is not supported, skipped");
                continue;
            }

            var partitionPath = pathComponents.Length == 0
                ? string.Concat(path.TrimEnd('\\', '/'), separator, partition.PartitionTable, separator,
                    partition.Number)
                : string.Concat(path.TrimEnd('\\', '/'), separator, partition.Number);

            await RecoverFileSystem(drives, fullLogPath, partitionPath, name, report, token);
        }
    }

    /// <summary>
    /// Read partitions in first partition table found and detect FAT32, NTFS, exFAT and ext2/3/4 file systems in
    /// them. PiStorm rigid disk block partitions and protective master boot record partitions are not returned.
    /// </summary>
    private async Task<IReadOnlyList<(RecoveryPartition Partition, bool IsSupported)>> ReadPartitions(
        List<IPhysicalDrive> drives, IEnumerable<string> partitionTables)
    {
        var mediaResult = commandHelper.ResolveMedia(path);
        if (mediaResult.IsFaulted)
        {
            return [];
        }

        var openResult = await commandHelper.GetReadableMedia(drives, mediaResult.Value.MediaPath,
            mediaResult.Value.Modifiers);
        if (openResult.IsFaulted)
        {
            return [];
        }

        using var media = openResult.Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        foreach (var partitionTable in partitionTables)
        {
            var partitions = await RecoveryPartitions.Read(media, partitionTable);
            if (partitions == null)
            {
                continue;
            }

            var result = new List<(RecoveryPartition, bool)>();
            foreach (var partition in partitions.Where(x => !x.IsPiStormRdb && !x.IsProtective))
            {
                result.Add((partition, await Fat32DoctorVolume.HasFileSystem(stream, partition.Offset) ||
                                       await NtfsDoctorVolume.HasFileSystem(stream, partition.Offset, partition.Size) ||
                                       await ExFatDoctorVolume.HasFileSystem(stream, partition.Offset) ||
                                       await ExtDoctorVolume.HasFileSystem(stream, partition.Offset,
                                           partition.Size)));
            }

            return result;
        }

        return [];
    }

    /// <summary>
    /// Scan or repair file system in partition at path and add result to report with drive name in front of issues
    /// and stats.
    /// </summary>
    private async Task RecoverFileSystem(List<IPhysicalDrive> drives, string fullLogPath, string partitionPath,
        string driveName, RecoveryReport report, CancellationToken token)
    {
        OnInformationMessage($"{(Repair ? "Repairing" : "Scanning")} file system in partition '{driveName}'");

        var command = CreateFileSystemCommand(drives, partitionPath, fullLogPath);
        command.AppendLog = true;

        var (result, fileSystemReport) = await Run(command, token);

        report.FileSystemsChecked++;

        if (fileSystemReport != null)
        {
            report.DirectoriesFound = (report.DirectoriesFound ?? 0) + (fileSystemReport.DirectoriesFound ?? 0);
            report.FilesFound = (report.FilesFound ?? 0) + (fileSystemReport.FilesFound ?? 0);
            report.Written |= fileSystemReport.Written;
            report.Aborted |= fileSystemReport.Aborted;
            report.AddStat($"{driveName} file system", fileSystemReport.TargetType);
            report.AddStat($"{driveName} result", fileSystemReport.IsValid
                ? fileSystemReport.Written ? "Repaired" : "Valid"
                : Repair ? "Errors not repaired" : "Has errors");
            foreach (var issue in fileSystemReport.Issues)
            {
                report.AddIssue(issue.Level, $"{driveName}: {issue.Message}", issue.Block, issue.Path,
                    issue.Fixed);
            }
        }

        if (result.IsFaulted)
        {
            report.AddIssue(RecoveryIssueLevel.Error,
                $"{driveName}: File system {Verb} failed: {result.Error.Message}");
        }
    }

    /// <summary>
    /// Read partition blocks from rigid disk block at path. Returns null, if rigid disk block can't be read.
    /// </summary>
    private async Task<IList<PartitionBlock>> ReadPartitionBlocks(List<IPhysicalDrive> drives,
        string rigidDiskBlockPath)
    {
        var mediaResult = commandHelper.ResolveMedia(rigidDiskBlockPath);
        if (mediaResult.IsFaulted)
        {
            return null;
        }

        var resolvedMedia = mediaResult.Value;
        var openResult = await commandHelper.GetReadableMedia(drives, resolvedMedia.MediaPath,
            resolvedMedia.Modifiers);
        if (openResult.IsFaulted)
        {
            return null;
        }

        using var media = openResult.Value;
        var piStormRdbMediaResult = MediaHelper.GetPiStormRdbMedia(media,
            resolvedMedia.FileSystemPath ?? string.Empty, resolvedMedia.DirectorySeparatorChar);

        try
        {
            var rigidDiskBlock = await MediaHelper.ReadRigidDiskBlockFromMedia(piStormRdbMediaResult.Media);
            return rigidDiskBlock?.PartitionBlocks.ToList();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Run recovery command forwarding messages, progress and log lines and return result and report.
    /// </summary>
    private async Task<(Result, RecoveryReport)> Run(RecoveryCommandBase command, CancellationToken token)
    {
        RecoveryReport report = null;
        command.DebugMessage += (_, message) => OnDebugMessage(message);
        command.WarningMessage += (_, message) => OnWarningMessage(message);
        command.InformationMessage += (_, message) => OnInformationMessage(message);
        command.DataProcessed += (_, args) => OnDataProcessed(args.Indeterminate, args.PercentComplete,
            args.BytesProcessed, args.BytesRemaining, args.BytesTotal, args.TimeElapsed, args.TimeRemaining,
            args.TimeTotal, args.BytesPerSecond);
        command.LogLineWritten += (_, line) => LogLineWritten?.Invoke(this, line);
        command.RecoveryReportRead += (_, args) => report = args.Report;

        Result result;
        try
        {
            result = await command.Execute(token);
        }
        catch (OperationCanceledException)
        {
            result = new Result(new Error("Cancelled"));
        }

        return (result, report);
    }
}

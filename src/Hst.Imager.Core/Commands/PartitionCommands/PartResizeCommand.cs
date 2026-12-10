using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging;

namespace Hst.Imager.Core.Commands.PartitionCommands;

/// <summary>
/// Resize partition in master boot record or guid partition table including FAT32, NTFS, exFAT or ext2/3/4 file system in it.
/// </summary>
public class PartResizeCommand : BasicPartitionCommandBase
{
    private readonly IEnumerable<IPhysicalDrive> _physicalDrives;
    private readonly string _path;
    private readonly int _partitionNumber;
    private readonly Size _size;
    private readonly long? _startSector;
    private readonly bool _dryRun;
    private readonly bool _checkOnly;

    /// <param name="logger">Logger.</param>
    /// <param name="commandHelper">Command helper.</param>
    /// <param name="physicalDrives">Physical drives.</param>
    /// <param name="tableType">Master boot record or guid partition table.</param>
    /// <param name="path">Path to physical drive or image file.</param>
    /// <param name="partitionNumber">Partition number starting from 1.</param>
    /// <param name="size">New size of partition. Size 0 uses all space available up to next partition or end of
    /// disk.</param>
    /// <param name="startSector">New start sector of partition or null to keep start sector. Changing start sector
    /// moves all data in partition.</param>
    /// <param name="dryRun">Validate resize without changing partition.</param>
    /// <param name="checkOnly">Only check file system in partition can be resized to new size without
    /// changing partition. Sectors for new size aren't checked, as they can be used by other partitions, which are
    /// deleted, moved or shrunk first.</param>
    public PartResizeCommand(ILogger<PartResizeCommand> logger, ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, PartitionTableType tableType, string path, int partitionNumber,
        Size size, long? startSector, bool dryRun, bool checkOnly = false)
        : base(commandHelper, tableType)
    {
        _physicalDrives = physicalDrives;
        _path = path;
        _partitionNumber = partitionNumber;
        _size = size;
        _startSector = startSector;
        _dryRun = dryRun;
        _checkOnly = checkOnly;
    }

    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"{(_checkOnly ? "Checking resize of" : "Resizing")} partition in {TableName} at '{_path}'");

        OnDebugMessage($"Opening '{_path}' as writable");

        var writableMediaResult = await commandHelper.GetWritableMedia(_physicalDrives, _path);
        if (writableMediaResult.IsFaulted)
        {
            return new Result(writableMediaResult.Error);
        }

        using var media = writableMediaResult.Value;
        var stream = MediaHelper.GetStreamFromMedia(media);

        OnDebugMessage($"Reading {TableName}");

        var tableResult = await BasicPartitionTable.Read(commandHelper, media, tableType);
        if (tableResult.IsFaulted)
        {
            return new Result(tableResult.Error);
        }

        var table = tableResult.Value;
        var partitionResult = await GetPartition(table, _partitionNumber);
        if (partitionResult.IsFaulted)
        {
            return new Result(partitionResult.Error);
        }

        var partition = partitionResult.Value;
        var sectorSize = table.SectorSize;
        var newStartSector = _startSector ?? partition.StartSector;
        var newEndSector = table.GetLastAvailableSector(partition, newStartSector);
        var offset = partition.StartSector * sectorSize;
        var resizer = await FileSystemResizers.Find(stream, offset, token);
        if (_size.Value != 0 || _size.Unit != Unit.Bytes)
        {
            // size in bytes isn't limited to size of disk, so a too large size returns an error
            var requestedSize = _size.Unit == Unit.Bytes
                ? Convert.ToInt64(_size.Value)
                : media.Size.ResolveSize(_size);
            newEndSector = newStartSector + (requestedSize + sectorSize - 1) / sectorSize - 1;
        }
        else if (resizer != null)
        {
            // size 0 uses all space available up to max size file system supports
            var maxSizeResult = await resizer.GetMaxSize(stream, offset, token);
            if (maxSizeResult.IsFaulted)
            {
                return new Result(maxSizeResult.Error);
            }

            var maxSectors = maxSizeResult.Value / sectorSize;
            if (newEndSector - newStartSector + 1 > maxSectors)
            {
                newEndSector = newStartSector + maxSectors - 1;
                OnInformationMessage(
                    $"- Size is limited to max size '{maxSizeResult.Value.FormatBytes()}' ({maxSizeResult.Value} bytes) of {resizer.Name} file system");
            }
        }

        if (newEndSector < newStartSector)
        {
            return new Result(new Error(
                $"Invalid size '{_size}' for partition starting at sector '{newStartSector}'"));
        }

        var oldSize = partition.Sectors * sectorSize;
        var newSize = (newEndSector - newStartSector + 1) * sectorSize;

        OnInformationMessage($"- Partition number '{_partitionNumber}'");
        OnInformationMessage(
            $"- Old size '{oldSize.FormatBytes()}' ({oldSize} bytes), sectors '{partition.StartSector}-{partition.EndSector}'");
        OnInformationMessage(
            $"- New size '{newSize.FormatBytes()}' ({newSize} bytes), sectors '{newStartSector}-{newEndSector}'");

        if (!_checkOnly && !table.IsAvailable(partition, newStartSector, newEndSector))
        {
            return new Result(new Error(
                $"Sectors '{newStartSector}-{newEndSector}' are not available for partition number '{_partitionNumber}'. Usable sectors are '{table.FirstUsableSector}-{table.LastUsableSector}' and other partitions can't be overlapped"));
        }

        if (newStartSector == partition.StartSector && newEndSector == partition.EndSector)
        {
            OnInformationMessage("Partition already has new size");
            return new Result();
        }

        if (resizer == null)
        {
            return new Result(new Error(
                $"Partition number '{_partitionNumber}' doesn't contain a {FileSystemResizers.SupportedFileSystemsText} file system. Only partitions with {FileSystemResizers.SupportedFileSystemsText} file system can be resized"));
        }

        if (newSize < oldSize && !resizer.CanShrink)
        {
            return new Result(new Error($"Shrinking {resizer.Name} file system isn't supported"));
        }

        if (newSize > oldSize && !resizer.CanGrow)
        {
            return new Result(new Error($"Expanding {resizer.Name} file system isn't supported"));
        }

        // dry run checks file system and plans resize, so errors are found before anything is written
        OnStageChanged("Checking file system and planning resize");

        var dryRunResult = await resizer.Resize(stream, offset, newSize, true, null, token);
        if (dryRunResult.IsFaulted)
        {
            return new Result(newSize < oldSize
                ? await AddMinSize(resizer, dryRunResult.Error, stream, offset, sectorSize, token)
                : dryRunResult.Error);
        }

        foreach (var message in dryRunResult.Value.Messages)
        {
            OnInformationMessage(message);
        }

        if (_dryRun || _checkOnly)
        {
            OnInformationMessage($"{(_checkOnly ? "Check" : "Dry run")} completed, partition is not changed");
            return new Result();
        }

        // last chance to cancel, as resizing and moving can't be cancelled once started
        if (token.IsCancellationRequested)
        {
            return new Result(new Error("Cancelled"));
        }

        // shrinking resizes file system before moving it, so less data is moved. expanding moves file system before
        // resizing it, as resized file system uses space at new position. partition table is updated after each
        // step, so it points to file system, if a later step fails
        var progress = new FileSystemResizeProgressReporter(this, OnStageChanged);
        var newSectors = newEndSector - newStartSector + 1;
        if (newSize < oldSize)
        {
            var resizeResult = await Resize(resizer, stream, offset, newSize, progress);
            if (resizeResult.IsFaulted)
            {
                return resizeResult;
            }

            var shrunkResult = await UpdateTable(table, partition, partition.StartSector, newSectors);
            if (shrunkResult.IsFaulted)
            {
                return new Result(shrunkResult.Error);
            }

            partition = shrunkResult.Value;

            var moveResult = await MoveData(stream, table, partition.StartSector, newStartSector, newSize,
                CancellationToken.None);
            if (moveResult.IsFaulted)
            {
                return moveResult;
            }

            var movedResult = await UpdateTable(table, partition, newStartSector, newSectors);
            if (movedResult.IsFaulted)
            {
                return new Result(movedResult.Error);
            }
        }
        else
        {
            var moveResult = await MoveData(stream, table, partition.StartSector, newStartSector, oldSize,
                CancellationToken.None);
            if (moveResult.IsFaulted)
            {
                return moveResult;
            }

            var movedResult = await UpdateTable(table, partition, newStartSector, partition.Sectors);
            if (movedResult.IsFaulted)
            {
                return new Result(movedResult.Error);
            }

            partition = movedResult.Value;

            var resizeResult = await Resize(resizer, stream, newStartSector * sectorSize, newSize, progress);
            if (resizeResult.IsFaulted)
            {
                return resizeResult;
            }

            var expandedResult = await UpdateTable(table, partition, newStartSector, newSectors);
            if (expandedResult.IsFaulted)
            {
                return new Result(expandedResult.Error);
            }
        }

        OnInformationMessage(
            $"Resized partition number '{_partitionNumber}' from '{oldSize.FormatBytes()}' to '{newSize.FormatBytes()}'");

        if (writableMediaResult.Value.IsPhysicalDrive)
        {
            await commandHelper.RescanPhysicalDrives();
        }

        return new Result();
    }

    /// <summary>
    /// Update start sector and number of sectors of partition in partition table, if they are changed.
    /// </summary>
    private async Task<Result<BasicPartition>> UpdateTable(BasicPartitionTable table, BasicPartition partition,
        long startSector, long sectors)
    {
        var endSector = startSector + sectors - 1;
        if (partition.StartSector == startSector && partition.EndSector == endSector)
        {
            return new Result<BasicPartition>(partition);
        }

        OnDebugMessage($"Writing {TableName}");
        var updateResult = await table.Update(partition, startSector, endSector);
        return updateResult.IsFaulted
            ? new Result<BasicPartition>(updateResult.Error)
            : new Result<BasicPartition>(partition with { StartSector = startSector, EndSector = endSector });
    }

    private static async Task<Result> Resize(IFileSystemResizer resizer, Stream stream, long offset, long newSize,
        IProgress<FileSystemResizeProgress> progress)
    {
        // resize can't be cancelled, as stopping between writes leaves file system damaged
        var resizeResult = await resizer.Resize(stream, offset, newSize, false, progress,
            CancellationToken.None);
        return resizeResult.IsFaulted ? new Result(resizeResult.Error) : new Result();
    }

    /// <summary>
    /// Add min size to error, when partition can't be shrunk to new size. Error isn't changed, if min size can't be
    /// calculated, e.g. when file system has errors.
    /// </summary>
    private async Task<Error> AddMinSize(IFileSystemResizer resizer, Error error, Stream stream, long offset, int sectorSize,
        CancellationToken token)
    {
        OnStageChanged("Calculating min size");

        var minSizeResult = await resizer.GetMinSize(stream, offset, token);
        if (minSizeResult.IsFaulted)
        {
            return error;
        }

        // min size is rounded up to whole sectors like part min size command
        var minSize = (minSizeResult.Value + sectorSize - 1) / sectorSize * sectorSize;
        return new Error(
            $"{error.Message}. Min size of partition number '{_partitionNumber}' is '{minSize.FormatBytes()}' ({minSize} bytes)");
    }
}

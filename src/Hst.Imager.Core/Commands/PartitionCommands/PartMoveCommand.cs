using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.FileSystems.Fat32;
using Hst.Imager.Core.Helpers;
using Microsoft.Extensions.Logging;

namespace Hst.Imager.Core.Commands.PartitionCommands;

/// <summary>
/// Move partition with FAT32 file system in master boot record or guid partition table keeping its size. Partition
/// data is moved and FAT32 file system in partition is updated with new start sector. Partitions with other file
/// systems can't be moved, as their file systems also store the start sector.
/// </summary>
public class PartMoveCommand : BasicPartitionCommandBase
{
    private readonly IEnumerable<IPhysicalDrive> _physicalDrives;
    private readonly string _path;
    private readonly int _partitionNumber;
    private readonly long _startSector;
    private readonly bool _checkOnly;

    /// <param name="logger">Logger.</param>
    /// <param name="commandHelper">Command helper.</param>
    /// <param name="physicalDrives">Physical drives.</param>
    /// <param name="tableType">Master boot record or guid partition table.</param>
    /// <param name="path">Path to physical drive or image file.</param>
    /// <param name="partitionNumber">Partition number starting from 1.</param>
    /// <param name="startSector">New start sector of partition.</param>
    /// <param name="checkOnly">Only check FAT32 file system in partition without moving it. New start sector isn't
    /// checked, as it can be used by another partition, which is moved first.</param>
    public PartMoveCommand(ILogger<PartMoveCommand> logger, ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, PartitionTableType tableType, string path, int partitionNumber,
        long startSector, bool checkOnly = false)
        : base(commandHelper, tableType)
    {
        _physicalDrives = physicalDrives;
        _path = path;
        _partitionNumber = partitionNumber;
        _startSector = startSector;
        _checkOnly = checkOnly;
    }

    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"{(_checkOnly ? "Checking" : "Moving")} partition in {TableName} at '{_path}'");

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
        var offset = partition.StartSector * table.SectorSize;

        // other file systems like NTFS and exFAT also store start sector, which isn't updated
        if (!await Fat32Resizer.HasFileSystem(stream, offset, token))
        {
            return new Result(new Error(
                $"Partition number '{_partitionNumber}' doesn't contain a FAT32 file system. Only partitions with FAT32 file system can be moved"));
        }

        if (_checkOnly)
        {
            OnStageChanged("Checking file system");
            var checkResult = await Fat32Resizer.GetMinSize(stream, offset, token);
            return checkResult.IsFaulted ? new Result(checkResult.Error) : new Result();
        }

        var endSector = _startSector + partition.Sectors - 1;
        var size = partition.Sectors * table.SectorSize;

        OnInformationMessage($"- Partition number '{_partitionNumber}'");
        OnInformationMessage($"- Size '{size.FormatBytes()}' ({size} bytes)");
        OnInformationMessage($"Move partition from:");
        OnInformationMessage($"- Start sector '{partition.StartSector}'");
        OnInformationMessage($"- End sector '{partition.EndSector}'");
        OnInformationMessage($"Move partition to:");
        OnInformationMessage($"- Start sector '{_startSector}'");
        OnInformationMessage($"- End sector '{endSector}'");

        if (partition.StartSector == _startSector)
        {
            OnInformationMessage("From and to partition sectors are the same.");
            return new Result();
        }

        if (!table.IsAvailable(partition, _startSector, endSector))
        {
            return new Result(new Error(
                $"{TableName} does not have unallocated disk space from start sector '{_startSector}' to end sector '{endSector}'. Usable sectors are '{table.FirstUsableSector}-{table.LastUsableSector}'"));
        }

        var moveResult = await MoveData(stream, table, partition.StartSector, _startSector, size, token);
        if (moveResult.IsFaulted)
        {
            return moveResult;
        }

        OnDebugMessage($"Writing {TableName}");
        var updateResult = await table.Update(partition, _startSector, endSector);
        if (updateResult.IsFaulted)
        {
            return updateResult;
        }

        if (writableMediaResult.Value.IsPhysicalDrive)
        {
            await commandHelper.RescanPhysicalDrives();
        }

        return new Result();
    }
}

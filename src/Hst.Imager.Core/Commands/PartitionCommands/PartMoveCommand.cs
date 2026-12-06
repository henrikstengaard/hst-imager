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
/// Move partition in master boot record or guid partition table keeping its size. Partition data is moved and FAT32
/// file system in partition is updated with new start sector.
/// </summary>
public class PartMoveCommand : BasicPartitionCommandBase
{
    private readonly ILogger<PartMoveCommand> logger;
    private readonly IEnumerable<IPhysicalDrive> physicalDrives;
    private readonly string path;
    private readonly int partitionNumber;
    private readonly long startSector;
    private readonly bool checkOnly;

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
        this.logger = logger;
        this.physicalDrives = physicalDrives;
        this.path = path;
        this.partitionNumber = partitionNumber;
        this.startSector = startSector;
        this.checkOnly = checkOnly;
    }

    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"{(checkOnly ? "Checking" : "Moving")} partition in {TableName} at '{path}'");

        OnDebugMessage($"Opening '{path}' as writable");

        var writableMediaResult = await commandHelper.GetWritableMedia(physicalDrives, path);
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
        var partitionResult = GetPartition(table, partitionNumber);
        if (partitionResult.IsFaulted)
        {
            return new Result(partitionResult.Error);
        }

        var partition = partitionResult.Value;
        var offset = partition.StartSector * table.SectorSize;

        if (checkOnly)
        {
            if (!await Fat32Resizer.HasFileSystem(stream, offset, token))
            {
                return new Result();
            }

            OnStageChanged("Checking file system");
            var checkResult = await Fat32Resizer.GetMinSize(stream, offset, token);
            return checkResult.IsFaulted ? new Result(checkResult.Error) : new Result();
        }

        var endSector = startSector + partition.Sectors - 1;
        var size = partition.Sectors * table.SectorSize;

        OnInformationMessage($"- Partition number '{partitionNumber}'");
        OnInformationMessage($"- Size '{size.FormatBytes()}' ({size} bytes)");
        OnInformationMessage($"Move partition from:");
        OnInformationMessage($"- Start sector '{partition.StartSector}'");
        OnInformationMessage($"- End sector '{partition.EndSector}'");
        OnInformationMessage($"Move partition to:");
        OnInformationMessage($"- Start sector '{startSector}'");
        OnInformationMessage($"- End sector '{endSector}'");

        if (partition.StartSector == startSector)
        {
            OnInformationMessage("From and to partition sectors are the same.");
            return new Result();
        }

        if (!table.IsAvailable(partition, startSector, endSector))
        {
            return new Result(new Error(
                $"{TableName} does not have unallocated disk space from start sector '{startSector}' to end sector '{endSector}'. Usable sectors are '{table.FirstUsableSector}-{table.LastUsableSector}'"));
        }

        var moveResult = await MoveData(stream, table, partition.StartSector, startSector, size, token);
        if (moveResult.IsFaulted)
        {
            return moveResult;
        }

        OnDebugMessage($"Writing {TableName}");
        await table.Update(partition, startSector, endSector);

        if (writableMediaResult.Value.IsPhysicalDrive)
        {
            await commandHelper.RescanPhysicalDrives();
        }

        return new Result();
    }
}

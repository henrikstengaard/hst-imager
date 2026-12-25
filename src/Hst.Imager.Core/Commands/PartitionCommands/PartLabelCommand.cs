using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.FileSystems.VolumeNames;
using Hst.Imager.Core.Helpers;
using Microsoft.Extensions.Logging;

namespace Hst.Imager.Core.Commands.PartitionCommands;

/// <summary>
/// Change volume name of FAT, exFAT, NTFS or ext2/3/4 file system in master boot record or guid partition table
/// partition without formatting it.
/// </summary>
public class PartLabelCommand : BasicPartitionCommandBase
{
    private readonly IEnumerable<IPhysicalDrive> _physicalDrives;
    private readonly string _path;
    private readonly int _partitionNumber;
    private readonly string _name;

    public PartLabelCommand(ILogger<PartLabelCommand> logger, ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, PartitionTableType tableType, string path, int partitionNumber,
        string name)
        : base(commandHelper, tableType)
    {
        _physicalDrives = physicalDrives;
        _path = path;
        _partitionNumber = partitionNumber;
        _name = name ?? string.Empty;
    }

    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"Changing volume name of partition in {TableName} at '{_path}'");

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
        if (_partitionNumber < 1 || _partitionNumber > table.Partitions.Count)
        {
            return new Result(new Error($"Invalid partition number '{_partitionNumber}'"));
        }

        var partition = table.Partitions[_partitionNumber - 1];
        var size = partition.Sectors * table.SectorSize;

        OnInformationMessage($"- Partition number '{_partitionNumber}'");
        OnInformationMessage($"- Size '{size.FormatBytes()}' ({size} bytes)");
        OnInformationMessage($"- Volume name '{_name}'");

        var result = await VolumeNames.Change(stream, partition.StartSector * table.SectorSize, _name, token);
        if (result.IsFaulted)
        {
            return result;
        }

        if (media.IsPhysicalDrive)
        {
            await commandHelper.RescanPhysicalDrives();
        }

        return new Result();
    }
}

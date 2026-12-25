using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.Extensions;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.FileSystems.VolumeNames;
using Hst.Imager.Core.Helpers;
using Microsoft.Extensions.Logging;

namespace Hst.Imager.Core.Commands.RdbCommands;

/// <summary>
/// Change volume name of file system in rigid disk block partition without formatting it.
/// </summary>
public class RdbPartLabelCommand : CommandBase
{
    private readonly ICommandHelper _commandHelper;
    private readonly IEnumerable<IPhysicalDrive> _physicalDrives;
    private readonly string _path;
    private readonly int _partitionNumber;
    private readonly string _name;

    public RdbPartLabelCommand(ILogger<RdbPartLabelCommand> logger, ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, int partitionNumber, string name)
    {
        _commandHelper = commandHelper;
        _physicalDrives = physicalDrives;
        _path = path;
        _partitionNumber = partitionNumber;
        _name = name ?? string.Empty;
    }

    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"Changing volume name of partition in Rigid Disk Block at '{_path}'");

        OnDebugMessage($"Opening '{_path}' as writable");

        var writableMediaResult = await _commandHelper.GetWritableMedia(_physicalDrives, _path);
        if (writableMediaResult.IsFaulted)
        {
            return new Result(writableMediaResult.Error);
        }

        using var media = MediaHelper.GetMediaWithPiStormRdbSupport(_commandHelper, writableMediaResult.Value, _path);
        var stream = MediaHelper.GetStreamFromMedia(media);

        OnDebugMessage("Reading Rigid Disk Block");

        var rigidDiskBlock = await MediaHelper.ReadRigidDiskBlockFromMedia(media);
        if (rigidDiskBlock == null)
        {
            return new Result(new Error("Rigid Disk Block not found"));
        }

        var partitionBlocks = rigidDiskBlock.PartitionBlocks.ToList();
        if (_partitionNumber < 1 || _partitionNumber > partitionBlocks.Count)
        {
            return new Result(new Error($"Invalid partition number '{_partitionNumber}'"));
        }

        var partitionBlock = partitionBlocks[_partitionNumber - 1];
        var size = PartitionGeometry.GetSize(partitionBlock);

        OnInformationMessage($"- Partition number '{_partitionNumber}'");
        OnInformationMessage($"- Name '{partitionBlock.DriveName}'");
        OnInformationMessage($"- DOS type '{partitionBlock.DosType.FormatDosType()}'");
        OnInformationMessage($"- Size '{size.FormatBytes()}' ({size} bytes)");
        OnInformationMessage($"- Volume name '{_name}'");

        return await AmigaVolumeNames.Change(stream, partitionBlock, _name, token);
    }
}

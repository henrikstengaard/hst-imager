using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.Extensions;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.Helpers;
using Microsoft.Extensions.Logging;

namespace Hst.Imager.Core.Commands.RdbCommands;

/// <summary>
/// Calculate min size partition in rigid disk block can be resized to without changing it.
/// </summary>
public class RdbPartMinSizeCommand : CommandBase
{
    private readonly ILogger<RdbPartMinSizeCommand> logger;
    private readonly ICommandHelper commandHelper;
    private readonly IEnumerable<IPhysicalDrive> physicalDrives;
    private readonly string path;
    private readonly int partitionNumber;

    public RdbPartMinSizeCommand(ILogger<RdbPartMinSizeCommand> logger, ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, int partitionNumber)
    {
        this.logger = logger;
        this.commandHelper = commandHelper;
        this.physicalDrives = physicalDrives;
        this.path = path;
        this.partitionNumber = partitionNumber;
    }

    /// <summary>
    /// Min size in bytes calculated, when command is executed successfully.
    /// </summary>
    public long MinSize { get; private set; }

    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"Calculating min size of partition in Rigid Disk Block at '{path}'");

        OnDebugMessage($"Opening '{path}' as readable");

        var readableMediaResult = await commandHelper.GetReadableMedia(physicalDrives, path);
        if (readableMediaResult.IsFaulted)
        {
            return new Result(readableMediaResult.Error);
        }

        using var media = MediaHelper.GetMediaWithPiStormRdbSupport(commandHelper, readableMediaResult.Value, path);
        var stream = MediaHelper.GetStreamFromMedia(media);

        OnDebugMessage("Reading Rigid Disk Block");

        var rigidDiskBlock = await MediaHelper.ReadRigidDiskBlockFromMedia(media);
        if (rigidDiskBlock == null)
        {
            return new Result(new Error("Rigid Disk Block not found"));
        }

        var partitionBlocks = rigidDiskBlock.PartitionBlocks.ToList();
        if (partitionNumber < 1 || partitionNumber > partitionBlocks.Count)
        {
            return new Result(new Error($"Invalid partition number '{partitionNumber}'"));
        }

        var partitionBlock = partitionBlocks[partitionNumber - 1];
        var size = PartitionGeometry.GetSize(partitionBlock);

        OnInformationMessage($"- Partition number '{partitionNumber}'");
        OnInformationMessage($"- Name '{partitionBlock.DriveName}'");
        OnInformationMessage($"- DOS type '{partitionBlock.DosType.FormatDosType()}'");
        OnInformationMessage($"- Size '{size.FormatBytes()}' ({size} bytes)");

        if (RdbPartitionFileSystemHelper.IsSupported(partitionBlock.DosType) &&
            !await RdbPartitionFileSystemHelper.HasFileSystem(stream, partitionBlock))
        {
            return new Result(new Error($"Partition '{partitionBlock.DriveName}' is not formatted"));
        }

        OnInformationMessage("Checking file system");

        var minSizeResult = await RdbPartitionFileSystemHelper.GetMinSize(stream, partitionBlock, partitionNumber,
            token);
        if (minSizeResult.IsFaulted)
        {
            return new Result(minSizeResult.Error);
        }

        foreach (var message in minSizeResult.Value.Messages)
        {
            OnInformationMessage(message);
        }

        MinSize = minSizeResult.Value.MinSize;
        OnInformationMessage($"- Min size '{MinSize.FormatBytes()}' ({MinSize} bytes)");

        if (FileSystemHelper.IsPfs3DosType(partitionBlock.DosType))
        {
            OnInformationMessage("Min size includes PFS3 reserved area, which can't be shrunk");
        }

        return new Result();
    }
}

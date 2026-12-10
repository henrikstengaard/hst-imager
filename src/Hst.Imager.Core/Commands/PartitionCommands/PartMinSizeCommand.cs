using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.Helpers;
using Microsoft.Extensions.Logging;

namespace Hst.Imager.Core.Commands.PartitionCommands;

/// <summary>
/// Calculate min size partition with FAT32, NTFS, exFAT or ext2/3/4 file system in master boot record or guid partition table
/// can be resized to without changing it.
/// </summary>
public class PartMinSizeCommand : BasicPartitionCommandBase
{
    private readonly IEnumerable<IPhysicalDrive> _physicalDrives;
    private readonly string _path;
    private readonly int _partitionNumber;

    public PartMinSizeCommand(ILogger<PartMinSizeCommand> logger, ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, PartitionTableType tableType, string path, int partitionNumber)
        : base(commandHelper, tableType)
    {
        _physicalDrives = physicalDrives;
        _path = path;
        _partitionNumber = partitionNumber;
    }

    /// <summary>
    /// Min size in bytes calculated, when command is executed successfully.
    /// </summary>
    public long MinSize { get; private set; }

    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"Calculating min size of partition in {TableName} at '{_path}'");

        OnDebugMessage($"Opening '{_path}' as readable");

        var readableMediaResult = await commandHelper.GetReadableMedia(_physicalDrives, _path);
        if (readableMediaResult.IsFaulted)
        {
            return new Result(readableMediaResult.Error);
        }

        using var media = readableMediaResult.Value;
        var stream = MediaHelper.GetStreamFromMedia(media);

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

        var offset = partition.StartSector * table.SectorSize;
        var resizer = await FileSystemResizers.Find(stream, offset, token);
        if (resizer == null)
        {
            return new Result(new Error(
                $"Partition number '{_partitionNumber}' doesn't contain a {FileSystemResizers.SupportedFileSystemsText} file system"));
        }

        OnInformationMessage("Checking file system");

        var minSizeResult = await resizer.GetMinSize(stream, offset, token);
        if (minSizeResult.IsFaulted)
        {
            return new Result(minSizeResult.Error);
        }

        // min size is rounded up to whole sectors
        MinSize = (minSizeResult.Value + table.SectorSize - 1) / table.SectorSize * table.SectorSize;
        OnInformationMessage($"- Min size '{MinSize.FormatBytes()}' ({MinSize} bytes)");

        return new Result();
    }
}

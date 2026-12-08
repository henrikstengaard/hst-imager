using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.FileSystems.Fat32;
using Hst.Imager.Core.Models;

namespace Hst.Imager.Core.Commands.PartitionCommands;

/// <summary>
/// Base for commands moving and resizing partitions in master boot record or guid partition table.
/// </summary>
public abstract class BasicPartitionCommandBase : CommandBase
{
    protected readonly ICommandHelper commandHelper;
    protected readonly PartitionTableType tableType;

    public event EventHandler<IoErrorEventArgs> SrcError;
    public event EventHandler<IoErrorEventArgs> DestError;

    /// <summary>
    /// Stage started, e.g. checking file system or moving data.
    /// </summary>
    public event EventHandler<string> StageChanged;

    protected BasicPartitionCommandBase(ICommandHelper commandHelper, PartitionTableType tableType)
    {
        if (tableType != PartitionTableType.MasterBootRecord && tableType != PartitionTableType.GuidPartitionTable)
        {
            throw new ArgumentException($"Unsupported partition table '{tableType}'", nameof(tableType));
        }

        this.commandHelper = commandHelper;
        this.tableType = tableType;
    }

    protected string TableName => tableType == PartitionTableType.MasterBootRecord
        ? "Master Boot Record"
        : "Guid Partition Table";

    protected void OnStageChanged(string stage)
    {
        OnInformationMessage(stage);
        StageChanged?.Invoke(this, stage);
    }

    /// <summary>
    /// Get partition, which can be moved and resized. Partition table entry of partition is found before anything is
    /// changed, so partition table can be updated after data is moved.
    /// </summary>
    protected async Task<Result<BasicPartition>> GetPartition(BasicPartitionTable table, int partitionNumber)
    {
        if (partitionNumber < 1 || partitionNumber > table.Partitions.Count)
        {
            return new Result<BasicPartition>(new Error($"Invalid partition number '{partitionNumber}'"));
        }

        var partition = table.Partitions[partitionNumber - 1];
        if (!partition.CanChange)
        {
            return new Result<BasicPartition>(new Error(
                $"Partition number '{partitionNumber}' is a logical partition, only primary partitions can be moved and resized"));
        }

        var entryResult = await table.CheckEntry(partition);
        return entryResult.IsFaulted
            ? new Result<BasicPartition>(entryResult.Error)
            : new Result<BasicPartition>(partition);
    }

    /// <summary>
    /// Move data of partition and update hidden sectors of FAT32 file system to new start sector. Moving data
    /// overwriting its own data can't be cancelled, as data is neither complete at old nor new position.
    /// </summary>
    protected async Task<Result> MoveData(Stream stream, BasicPartitionTable table, long startSector,
        long newStartSector, long size, CancellationToken token)
    {
        var srcOffset = startSector * table.SectorSize;
        var destOffset = newStartSector * table.SectorSize;
        if (srcOffset == destOffset)
        {
            return new Result();
        }

        var hasFat32 = await Fat32Resizer.HasFileSystem(stream, srcOffset, token);

        if (Math.Abs(destOffset - srcOffset) < size)
        {
            if (token.IsCancellationRequested)
            {
                return new Result(new Error("Cancelled"));
            }

            token = CancellationToken.None;
        }

        OnStageChanged("Moving data");

        long bytesProcessed = 0;
        var timeElapsed = TimeSpan.Zero;
        using var streamCopier = new StreamCopier();
        streamCopier.DataProcessed += (_, e) =>
        {
            bytesProcessed = e.BytesProcessed;
            timeElapsed = e.TimeElapsed;
            OnDataProcessed(e.Indeterminate, e.PercentComplete, e.BytesProcessed, e.BytesRemaining, e.BytesTotal,
                e.TimeElapsed, e.TimeRemaining, e.TimeTotal, e.BytesPerSecond);
        };
        streamCopier.SrcError += (_, args) => SrcError?.Invoke(this, args);
        streamCopier.DestError += (_, args) => DestError?.Invoke(this, args);

        var result = await streamCopier.Copy(token, stream, stream, size, sourceOffset: srcOffset,
            destinationOffset: destOffset);
        if (result.IsFaulted)
        {
            return new Result(result.Error);
        }

        // bytes processed by copy are used, as data processed events can be sent after copy returns
        bytesProcessed = streamCopier.BytesProcessed;

        if (size != 0 && bytesProcessed != size)
        {
            return new Result(new Error(
                $"Moved '{bytesProcessed.FormatBytes()}' ({bytesProcessed} bytes) is not equal to size '{size.FormatBytes()}' ({size} bytes)"));
        }

        OnInformationMessage(
            $"Moved '{bytesProcessed.FormatBytes()}' ({bytesProcessed} bytes) in {timeElapsed.FormatElapsed()}");

        // fat32 file system stores start sector of partition as hidden sectors
        if (hasFat32)
        {
            var hiddenSectorsResult = await Fat32Resizer.UpdateHiddenSectors(stream, destOffset,
                (uint)Math.Min(uint.MaxValue, newStartSector), CancellationToken.None);
            if (hiddenSectorsResult.IsFaulted)
            {
                return hiddenSectorsResult;
            }
        }

        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }
}

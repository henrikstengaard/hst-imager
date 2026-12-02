using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.Extensions;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging;
using PartitionBlock = Hst.Amiga.RigidDiskBlocks.PartitionBlock;

namespace Hst.Imager.Core.Commands.RdbCommands;

/// <summary>
/// Resize partition in rigid disk block including the file system in it.
/// </summary>
public class RdbPartResizeCommand : CommandBase
{
    private readonly ILogger<RdbPartResizeCommand> logger;
    private readonly ICommandHelper commandHelper;
    private readonly IEnumerable<IPhysicalDrive> physicalDrives;
    private readonly string path;
    private readonly int partitionNumber;
    private readonly Size size;
    private readonly uint? startCylinder;
    private readonly bool useExperimental;
    private readonly bool dryRun;

    /// <summary>
    /// Stage of resize started, e.g. checking file system or moving data.
    /// </summary>
    public event EventHandler<string> StageChanged;

    /// <param name="logger">Logger.</param>
    /// <param name="commandHelper">Command helper.</param>
    /// <param name="physicalDrives">Physical drives.</param>
    /// <param name="path">Path to physical drive or image file.</param>
    /// <param name="partitionNumber">Partition number starting from 1.</param>
    /// <param name="size">New size of partition. Size 0 uses all space available up to next partition or end of
    /// rigid disk block.</param>
    /// <param name="startCylinder">New start cylinder of partition or null to keep start cylinder. Changing start
    /// cylinder moves all data in partition.</param>
    /// <param name="useExperimental">Allow expanding PFS3 partitions to experimental sizes.</param>
    /// <param name="dryRun">Validate resize without changing partition.</param>
    public RdbPartResizeCommand(ILogger<RdbPartResizeCommand> logger, ICommandHelper commandHelper,
        IEnumerable<IPhysicalDrive> physicalDrives, string path, int partitionNumber, Size size, uint? startCylinder,
        bool useExperimental, bool dryRun)
    {
        this.logger = logger;
        this.commandHelper = commandHelper;
        this.physicalDrives = physicalDrives;
        this.path = path;
        this.partitionNumber = partitionNumber;
        this.size = size;
        this.startCylinder = startCylinder;
        this.useExperimental = useExperimental;
        this.dryRun = dryRun;
    }

    public override async Task<Result> Execute(CancellationToken token)
    {
        OnInformationMessage($"Resizing partition in Rigid Disk Block at '{path}'");

        OnDebugMessage($"Opening '{path}' as writable");

        var writableMediaResult = await commandHelper.GetWritableMedia(physicalDrives, path);
        if (writableMediaResult.IsFaulted)
        {
            return new Result(writableMediaResult.Error);
        }

        using var media = MediaHelper.GetMediaWithPiStormRdbSupport(commandHelper, writableMediaResult.Value, path);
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
        var cylinderSize = PartitionGeometry.GetCylinderSize(partitionBlock);
        if (cylinderSize <= 0)
        {
            return new Result(new Error($"Partition '{partitionBlock.DriveName}' has invalid geometry"));
        }

        // calculate new cylinders using geometry of partition, which can differ from rigid disk block
        var available = PartitionGeometry.GetAvailableCylinders(rigidDiskBlock, partitionBlock);
        var oldSize = PartitionGeometry.GetSize(partitionBlock);
        var lowCyl = startCylinder ?? partitionBlock.LowCyl;
        long highCyl = available.HighCyl;
        if (size.Value != 0 || size.Unit != Unit.Bytes)
        {
            // size in bytes isn't limited to size of rigid disk block, so a too large size returns an error
            var requestedSize = size.Unit == Unit.Bytes
                ? Convert.ToInt64(size.Value)
                : rigidDiskBlock.DiskSize.ResolveSize(size);
            highCyl = lowCyl + (requestedSize + cylinderSize - 1) / cylinderSize - 1;
        }

        if (highCyl < lowCyl)
        {
            return new Result(new Error($"Invalid size '{size}' for partition starting at cylinder '{lowCyl}'"));
        }

        var newSize = (highCyl - lowCyl + 1) * cylinderSize;

        OnInformationMessage($"- Partition number '{partitionNumber}'");
        OnInformationMessage($"- Name '{partitionBlock.DriveName}'");
        OnInformationMessage($"- DOS type '{partitionBlock.DosType.FormatDosType()}'");
        OnInformationMessage(
            $"- Old size '{oldSize.FormatBytes()}' ({oldSize} bytes), cylinders '{partitionBlock.LowCyl}-{partitionBlock.HighCyl}'");
        OnInformationMessage(
            $"- New size '{newSize.FormatBytes()}' ({newSize} bytes), cylinders '{lowCyl}-{highCyl}'");

        if (lowCyl < available.LowCyl || highCyl > available.HighCyl)
        {
            return new Result(new Error(
                $"Cylinders '{lowCyl}-{highCyl}' are not available for partition '{partitionBlock.DriveName}', which can use cylinders '{available.LowCyl}-{available.HighCyl}'"));
        }

        if (lowCyl == partitionBlock.LowCyl && highCyl == partitionBlock.HighCyl)
        {
            OnInformationMessage("Partition already has new size");
            return new Result();
        }

        if (newSize > oldSize && FileSystemHelper.IsPfs3DosType(partitionBlock.DosType) &&
            FileSystemHelper.IsPfs3PartitionSizeExperimental(newSize) && !useExperimental)
        {
            return new Result(new Error(
                $"Partition size is larger than size '{FileSystemHelper.Pfs3MaxPartitionSize.FormatBytes()}' ({FileSystemHelper.Pfs3MaxPartitionSize} bytes) and requires use experimental option to confirm use of experimental PFS3 partition size"));
        }

        if (RdbPartitionFileSystemHelper.IsSupported(partitionBlock.DosType) &&
            !await RdbPartitionFileSystemHelper.HasFileSystem(stream, partitionBlock))
        {
            return new Result(new Error(
                $"Partition '{partitionBlock.DriveName}' is not formatted. Delete and add partition to change its size"));
        }

        // dry run checks file system and plans resize, so errors are found before anything is written
        OnStageChanged("Checking file system and planning resize");

        var dryRunResult = await RdbPartitionFileSystemHelper.Resize(stream, partitionBlock, partitionNumber,
            CreateOptions(lowCyl, (uint)highCyl, null), token);
        if (dryRunResult.IsFaulted)
        {
            return new Result(newSize < oldSize
                ? await AddMinSize(dryRunResult.Error, stream, partitionBlock, token)
                : dryRunResult.Error);
        }

        foreach (var message in dryRunResult.Value.Messages)
        {
            OnInformationMessage(message);
        }

        if (dryRun)
        {
            OnInformationMessage("Dry run completed, partition is not changed");
            return new Result();
        }

        token.ThrowIfCancellationRequested();

        // resize can't be cancelled, as stopping between writes leaves file system damaged
        var resizeResult = await RdbPartitionFileSystemHelper.Resize(stream, partitionBlock, partitionNumber,
            CreateOptions(lowCyl, (uint)highCyl, new RdbPartitionProgress(this, OnStageChanged)),
            CancellationToken.None);
        if (resizeResult.IsFaulted)
        {
            return new Result(resizeResult.Error);
        }

        await stream.FlushAsync(CancellationToken.None);

        OnInformationMessage(
            $"Resized partition '{partitionBlock.DriveName}' from '{oldSize.FormatBytes()}' to '{newSize.FormatBytes()}'");

        if (writableMediaResult.Value.IsPhysicalDrive)
        {
            await commandHelper.RescanPhysicalDrives();
        }

        return new Result();
    }

    private void OnStageChanged(string stage)
    {
        OnInformationMessage(stage);
        StageChanged?.Invoke(this, stage);
    }

    /// <summary>
    /// Add min size to error, when partition can't be shrunk to new size. Error isn't changed, if min size can't be
    /// calculated, e.g. when file system has errors.
    /// </summary>
    private async Task<Error> AddMinSize(Error error, Stream stream, PartitionBlock partitionBlock,
        CancellationToken token)
    {
        OnStageChanged("Calculating min size");

        var minSizeResult = await RdbPartitionFileSystemHelper.GetMinSize(stream, partitionBlock, partitionNumber,
            token);
        return minSizeResult.IsFaulted
            ? error
            : new Error(
                $"{error.Message}. Min size of partition '{partitionBlock.DriveName}' is '{minSizeResult.Value.MinSize.FormatBytes()}' ({minSizeResult.Value.MinSize} bytes)");
    }

    /// <summary>
    /// Create options for resize, which is a dry run without progress.
    /// </summary>
    private static PartitionResizeOptions CreateOptions(uint lowCyl, uint highCyl, RdbPartitionProgress progress) =>
        new()
        {
            NewLowCyl = lowCyl,
            NewHighCyl = highCyl,
            DryRun = progress == null,
            Progress = progress
        };
}

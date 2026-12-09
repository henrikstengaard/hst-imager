using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Full scan of disk scanning partition tables, Amiga file systems in rigid disk block partitions and FAT32 file
/// systems in master boot record and guid partition table partitions without writing any changes. Full scan of a disk includes PiStorm rigid disk blocks in master boot record and guid partition table
/// partitions. Partition table and file system scans are written to the same log file and combined in one report.
/// </summary>
public class FullScanCommand(
    ILogger<FullScanCommand> logger,
    ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives,
    string path,
    string logPath = null)
    : FullRecoveryCommandBase(logger, commandHelper, physicalDrives, path, logPath)
{
    private readonly ICommandHelper _commandHelper = commandHelper;

    protected override RecoveryOperation Operation => RecoveryOperation.FullScan;

    protected override bool Repair => false;

    protected override RecoveryCommandBase CreatePartitionTableCommand(List<IPhysicalDrive> drives,
        string partitionTablePath, string fullLogPath) =>
        new PartitionTableScanCommand(NullLogger<PartitionTableScanCommand>.Instance, _commandHelper, drives,
            partitionTablePath, fullLogPath);

    protected override RecoveryCommandBase CreateFileSystemCommand(List<IPhysicalDrive> drives,
        string partitionPath, string fullLogPath) =>
        new FsScanCommand(NullLogger<FsScanCommand>.Instance, _commandHelper, drives, partitionPath, fullLogPath);
}

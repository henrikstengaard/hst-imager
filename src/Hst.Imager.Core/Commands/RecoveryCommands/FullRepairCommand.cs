using System.Collections.Generic;
using Hst.Amiga.RigidDiskBlocks.Recovery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Full repair of disk repairing partition tables, then reading partitions again and repairing Amiga file systems
/// in rigid disk block partitions and FAT32 file systems in master boot record and guid partition table partitions. Full repair of a disk includes PiStorm rigid disk blocks in master boot record and
/// guid partition table partitions. Partition table and file system repairs are written to the same log file and
/// combined in one report. Repair writes to disk and should only be done on a backup.
/// </summary>
public class FullRepairCommand(
    ILogger<FullRepairCommand> logger,
    ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives,
    string path,
    string logPath = null,
    RecoveryMode rdbMode = RecoveryMode.Auto)
    : FullRecoveryCommandBase(logger, commandHelper, physicalDrives, path, logPath)
{
    private readonly ICommandHelper _commandHelper = commandHelper;

    protected override RecoveryOperation Operation => RecoveryOperation.FullRepair;

    protected override bool Repair => true;

    protected override (string Name, object Value)[] LogOptions => [("Rigid disk block mode", rdbMode)];

    protected override RecoveryCommandBase CreatePartitionTableCommand(List<IPhysicalDrive> drives,
        string partitionTablePath, string fullLogPath) =>
        new PartitionTableRepairCommand(NullLogger<PartitionTableRepairCommand>.Instance, _commandHelper, drives,
            partitionTablePath, fullLogPath, null, rdbMode);

    protected override RecoveryCommandBase CreateFileSystemCommand(List<IPhysicalDrive> drives,
        string partitionPath, string fullLogPath) =>
        new FsRepairCommand(NullLogger<FsRepairCommand>.Instance, _commandHelper, drives, partitionPath,
            fullLogPath);
}

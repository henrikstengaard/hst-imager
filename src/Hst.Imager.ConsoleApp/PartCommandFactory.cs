using System.CommandLine;
using Hst.Imager.Core.Commands;

namespace Hst.Imager.ConsoleApp;

/// <summary>
/// Commands moving and resizing partitions with FAT32, NTFS, exFAT or ext2/3/4 file system shared by master boot record and guid
/// partition table.
/// </summary>
public static class PartCommandFactory
{
    public static Command CreatePartMove(PartitionTableType tableType)
    {
        var pathArgument = new Argument<string>("Path")
        {
            Description = "Path to physical drive or image file."
        };

        var partitionNumberArgument = new Argument<int>("PartitionNumber")
        {
            Description = "Partition number to move."
        };

        var startSectorArgument = new Argument<long>("StartSector")
        {
            Description = "Start sector to move partition to."
        };

        var command = new Command("move", "Move partition with FAT32, NTFS, exFAT or ext2/3/4 file system. FAT32, NTFS and exFAT file systems are updated with new start sector.");
        command.SetAction((ParseResult ctx) =>
        {
            var path = ctx.GetValue(pathArgument);
            var partitionNumber = ctx.GetValue(partitionNumberArgument);
            var startSector = ctx.GetValue(startSectorArgument);
            return CommandHandler.PartMove(tableType, path, partitionNumber, startSector);
        });
        command.Add(pathArgument);
        command.Add(partitionNumberArgument);
        command.Add(startSectorArgument);

        return command;
    }

    public static Command CreatePartResize(PartitionTableType tableType)
    {
        var pathArgument = new Argument<string>("Path")
        {
            Description = "Path to physical drive or image file."
        };

        var partitionNumberArgument = new Argument<int>("PartitionNumber")
        {
            Description = "Partition number to resize."
        };

        var sizeArgument = new Argument<string>("Size")
        {
            Description = "New size of the partition. Use * for all space up to next partition or end of disk."
        };

        var startSectorOption = new Option<long?>("--start-sector")
        {
            Description = "New start sector of partition, which moves all data in partition."
        };

        var dryRunOption = new Option<bool>("--dry-run")
        {
            Description = "Check if partition can be resized without changing it."
        };

        var command = new Command("resize", "Resize partition and FAT32, NTFS, exFAT or ext2/3/4 file system in it.");
        command.SetAction((ParseResult ctx) =>
        {
            var path = ctx.GetValue(pathArgument);
            var partitionNumber = ctx.GetValue(partitionNumberArgument);
            var size = ctx.GetValue(sizeArgument);
            var startSector = ctx.GetValue(startSectorOption);
            var dryRun = ctx.GetValue(dryRunOption);
            return CommandHandler.PartResize(tableType, path, partitionNumber, size, startSector, dryRun);
        });
        command.Add(pathArgument);
        command.Add(partitionNumberArgument);
        command.Add(sizeArgument);
        command.Add(startSectorOption);
        command.Add(dryRunOption);

        return command;
    }

    public static Command CreatePartMinSize(PartitionTableType tableType)
    {
        var pathArgument = new Argument<string>("Path")
        {
            Description = "Path to physical drive or image file."
        };

        var partitionNumberArgument = new Argument<int>("PartitionNumber")
        {
            Description = "Partition number to calculate min size for."
        };

        var command = new Command("min-size", "Calculate min size partition with FAT32, NTFS, exFAT or ext2/3/4 file system can be resized to.");
        command.SetAction((ParseResult ctx) =>
        {
            var path = ctx.GetValue(pathArgument);
            var partitionNumber = ctx.GetValue(partitionNumberArgument);
            return CommandHandler.PartMinSize(tableType, path, partitionNumber);
        });
        command.Add(pathArgument);
        command.Add(partitionNumberArgument);

        return command;
    }

    public static Command CreatePartLabel(PartitionTableType tableType)
    {
        var pathArgument = new Argument<string>("Path")
        {
            Description = "Path to physical drive or image file."
        };

        var partitionNumberArgument = new Argument<int>("PartitionNumber")
        {
            Description = "Partition number to change volume name of."
        };

        var nameArgument = new Argument<string>("Name")
        {
            Description = "New volume name. Use \"\" to remove volume name."
        };

        var command = new Command("label", "Change volume name of partition with FAT12/16/32, exFAT, NTFS or ext2/3/4 file system without formatting it.");
        command.SetAction((ParseResult ctx) =>
        {
            var path = ctx.GetValue(pathArgument);
            var partitionNumber = ctx.GetValue(partitionNumberArgument);
            var name = ctx.GetValue(nameArgument);
            return CommandHandler.PartLabel(tableType, path, partitionNumber, name);
        });
        command.Add(pathArgument);
        command.Add(partitionNumberArgument);
        command.Add(nameArgument);

        return command;
    }
}

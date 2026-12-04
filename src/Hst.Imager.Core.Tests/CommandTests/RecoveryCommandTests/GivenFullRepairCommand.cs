using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RecoveryCommandTests;

public class GivenFullRepairCommand : RecoveryTestBase
{
    private async Task<(Hst.Core.Result Result, RecoveryReport Report)> FullRepair(
        TestCommandHelper testCommandHelper, string path)
    {
        RecoveryReport report = null;
        var command = new FullRepairCommand(new NullLogger<FullRepairCommand>(), testCommandHelper, [], path,
            LogPath);
        command.RecoveryReportRead += (_, args) => report = args.Report;
        var result = await command.Execute(CancellationToken.None);
        return (result, report);
    }

    [Fact]
    public async Task When_FullRepairingValidDisk_Then_PartitionTableAndFileSystemsAreChecked()
    {
        // arrange - create dos3 formatted rdb disk
        var mediaPath = $"rdb_{Guid.NewGuid()}.vhd";
        var testCommandHelper = new TestCommandHelper();
        await TestHelper.CreateDos3FormattedDisk(testCommandHelper, mediaPath);

        // act - full repair disk
        var (result, report) = await FullRepair(testCommandHelper, mediaPath);

        // assert - partition table and file system are checked and valid
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(RecoveryOperation.FullRepair, report.Operation);
        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal(1, report.PartitionTablesFound);
        Assert.Equal(1, report.PartitionsFound);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.NotNull(report.DirectoriesFound);
    }

    [Fact]
    public async Task When_FullRepairingDiskWithDamagedRdbAndFileSystem_Then_BothAreRepaired()
    {
        // arrange - create dos3 formatted rdb disk
        var mediaPath = $"rdb_{Guid.NewGuid()}.vhd";
        var testCommandHelper = new TestCommandHelper();
        await TestHelper.CreateDos3FormattedDisk(testCommandHelper, mediaPath);

        // arrange - corrupt fast file system root block checksum and rigid disk block checksum
        var rootBlockOffset = await FindFastFileSystemRootBlockOffset(testCommandHelper, mediaPath);
        await Corrupt(testCommandHelper, mediaPath, rootBlockOffset + 20);
        await Corrupt(testCommandHelper, mediaPath, 8);

        // act - full repair disk
        var (result, report) = await FullRepair(testCommandHelper, mediaPath);

        // assert - rigid disk block and file system are repaired
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.Written);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Equal(0, report.IssuesNotFixed);
        Assert.Contains(report.Issues, x => x.Message.StartsWith("DH0: RootBlockChecksum") && x.Fixed);
        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Issues));

        // assert - log contains full repair, partition table repair and file system repair
        var log = await File.ReadAllTextAsync(LogPath);
        Assert.Contains("Operation: FullRepair", log);
        Assert.Contains("Operation: PartitionTableRepair", log);
        Assert.Contains("Operation: FileSystemRepair", log);

        // assert - scanning partition table and file system after full repair are valid
        var (_, partitionTableReport) = await ScanPartitionTable(testCommandHelper, mediaPath);
        Assert.Equal(0, partitionTableReport.Errors);
        var (_, fileSystemReport) = await ScanFileSystem(testCommandHelper, Path.Combine(mediaPath, "rdb", "dh0"));
        Assert.True(fileSystemReport.IsValid, string.Join(Environment.NewLine, fileSystemReport.Issues));
    }

    [Theory]
    [InlineData("mbr", false)]
    [InlineData("mbr", true)]
    [InlineData("gpt", false)]
    [InlineData("gpt", true)]
    public async Task When_FullRepairingDiskWithPiStormRdb_Then_PiStormRdbAndFileSystemsAreRepaired(
        string partitionTable, bool damaged)
    {
        // arrange - create disk with pistorm rdb in partition 2
        var mediaPath = $"pistorm_{Guid.NewGuid()}.img";
        var testCommandHelper = new TestCommandHelper();
        long piStormRdbOffset;
        if (partitionTable == "gpt")
        {
            await PiStormRdbTestHelper.CreateGptPiStormRdbDisk(testCommandHelper, mediaPath);
            piStormRdbOffset = (2048 + 16384) * 512;
        }
        else
        {
            await PiStormRdbTestHelper.CreatePiStormRdbDisk(testCommandHelper, mediaPath);
            piStormRdbOffset = (63 + 16384 + 1) * 512;
        }

        // arrange - corrupt pistorm rigid disk block checksum
        if (damaged)
        {
            await Corrupt(testCommandHelper, mediaPath, piStormRdbOffset + 8);
        }

        // act - full repair disk
        var (result, report) = await FullRepair(testCommandHelper, mediaPath);

        // assert - disk, pistorm rigid disk block and file system in its partition are checked
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Issues));
        Assert.Equal(damaged, report.Issues.Any(x => x.Fixed && x.Message.StartsWith(
            $"PiStorm {partitionTable.ToUpperInvariant()} partition #2: RDB: Rigid disk block on disk is missing or damaged")));
        Assert.Equal(2, report.PartitionTablesFound);
        Assert.Equal(3, report.PartitionsFound);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Contains(report.Stats,
            x => x.Key == $"PiStorm {partitionTable.ToUpperInvariant()} partition #2: DH0 result" &&
                 x.Value == "Valid");

        // assert - pistorm rigid disk block and file system are valid after full repair
        var rigidDiskBlockPath = Path.Combine(mediaPath, partitionTable, "2", "rdb");
        var (_, partitionTableReport) = await ScanPartitionTable(testCommandHelper, rigidDiskBlockPath);
        Assert.Equal(0, partitionTableReport.Errors);
        var (_, fileSystemReport) = await ScanFileSystem(testCommandHelper, Path.Combine(rigidDiskBlockPath, "dh0"));
        Assert.True(fileSystemReport.IsValid, string.Join(Environment.NewLine, fileSystemReport.Issues));
    }

    [Fact]
    public async Task When_FullRepairingPartitionPath_Then_ErrorIsReturned()
    {
        // arrange - create dos3 formatted rdb disk
        var mediaPath = $"rdb_{Guid.NewGuid()}.vhd";
        var testCommandHelper = new TestCommandHelper();
        await TestHelper.CreateDos3FormattedDisk(testCommandHelper, mediaPath);

        // act - full repair partition path
        var (result, _) = await FullRepair(testCommandHelper, Path.Combine(mediaPath, "rdb", "dh0"));

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains("Invalid path", result.Error.Message);
    }
}

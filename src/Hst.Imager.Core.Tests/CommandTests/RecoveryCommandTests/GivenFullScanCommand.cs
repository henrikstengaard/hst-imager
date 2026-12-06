using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RecoveryCommandTests;

public class GivenFullScanCommand : RecoveryTestBase
{
    private async Task<(Hst.Core.Result Result, RecoveryReport Report)> FullScan(
        TestCommandHelper testCommandHelper, string path)
    {
        RecoveryReport report = null;
        var command = new FullScanCommand(new NullLogger<FullScanCommand>(), testCommandHelper, [], path, LogPath);
        command.RecoveryReportRead += (_, args) => report = args.Report;
        var result = await command.Execute(CancellationToken.None);
        return (result, report);
    }

    [Fact]
    public async Task When_FullScanningValidDisk_Then_PartitionTableAndFileSystemsAreValid()
    {
        // arrange - create dos3 formatted rdb disk
        var mediaPath = $"rdb_{Guid.NewGuid()}.vhd";
        var testCommandHelper = new TestCommandHelper();
        await TestHelper.CreateDos3FormattedDisk(testCommandHelper, mediaPath);

        // act - full scan disk
        var (result, report) = await FullScan(testCommandHelper, mediaPath);

        // assert - partition table and file system are scanned and valid
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(RecoveryOperation.FullScan, report.Operation);
        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Issues));
        Assert.False(report.Written);
        Assert.Equal(1, report.PartitionTablesFound);
        Assert.Equal(1, report.PartitionsFound);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.NotNull(report.DirectoriesFound);
        Assert.Contains(report.Stats, x => x.Key == "DH0 result" && x.Value == "Valid");

        // assert - log contains full scan, partition table scan and file system scan
        var log = await File.ReadAllTextAsync(LogPath);
        Assert.Contains("Operation: FullScan", log);
        Assert.Contains("Operation: PartitionTableScan", log);
        Assert.Contains("Operation: FileSystemScan", log);
        Assert.Contains("Full scan", log);
    }

    [Fact]
    public async Task When_FullScanningDiskWithDamagedFileSystem_Then_ErrorsAreFoundAndNothingIsWritten()
    {
        // arrange - create dos3 formatted rdb disk
        var mediaPath = $"rdb_{Guid.NewGuid()}.vhd";
        var testCommandHelper = new TestCommandHelper();
        await TestHelper.CreateDos3FormattedDisk(testCommandHelper, mediaPath);

        // arrange - corrupt fast file system root block checksum
        var rootBlockOffset = await FindFastFileSystemRootBlockOffset(testCommandHelper, mediaPath);
        await Corrupt(testCommandHelper, mediaPath, rootBlockOffset + 20);

        // act - full scan disk
        var (result, report) = await FullScan(testCommandHelper, mediaPath);

        // assert - file system errors are found and not fixed
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.False(report.Written);
        Assert.False(report.IsValid);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Equal(0, report.Fixed);
        Assert.Contains(report.Issues, x => x.Message.StartsWith("DH0: RootBlockChecksum") && !x.Fixed);
        Assert.Contains(report.Stats, x => x.Key == "DH0 result" && x.Value == "Has errors");

        // assert - file system still has errors after full scan
        var (_, fileSystemReport) = await ScanFileSystem(testCommandHelper, Path.Combine(mediaPath, "rdb", "dh0"));
        Assert.False(fileSystemReport.IsValid);
    }

    [Theory]
    [InlineData("mbr")]
    [InlineData("gpt")]
    public async Task When_FullScanningDiskWithPiStormRdb_Then_PiStormRdbAndFileSystemsAreScanned(
        string partitionTable)
    {
        // arrange - create disk with pistorm rdb in partition 2
        var mediaPath = $"pistorm_{Guid.NewGuid()}.img";
        var testCommandHelper = new TestCommandHelper();
        if (partitionTable == "gpt")
        {
            await PiStormRdbTestHelper.CreateGptPiStormRdbDisk(testCommandHelper, mediaPath);
        }
        else
        {
            await PiStormRdbTestHelper.CreatePiStormRdbDisk(testCommandHelper, mediaPath);
        }

        // act - full scan disk
        var (result, report) = await FullScan(testCommandHelper, mediaPath);

        // assert - disk, pistorm rigid disk block and file system in its partition are scanned
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.DoesNotContain(report.Issues,
            x => x.Level == RecoveryIssueLevel.Error && x.Message.StartsWith("PiStorm"));
        Assert.False(report.Written);
        Assert.Equal(2, report.PartitionTablesFound);
        Assert.Equal(3, report.PartitionsFound);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Contains(report.Stats,
            x => x.Key == $"PiStorm {partitionTable.ToUpperInvariant()} partition #2: DH0 result" &&
                 x.Value == "Valid");
    }

    [Fact]
    public async Task When_FullScanningPartitionPath_Then_ErrorIsReturned()
    {
        // arrange - create dos3 formatted rdb disk
        var mediaPath = $"rdb_{Guid.NewGuid()}.vhd";
        var testCommandHelper = new TestCommandHelper();
        await TestHelper.CreateDos3FormattedDisk(testCommandHelper, mediaPath);

        // act - full scan partition path
        var (result, _) = await FullScan(testCommandHelper, Path.Combine(mediaPath, "rdb", "dh0"));

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains("Invalid path", result.Error.Message);
        Assert.Contains("for full scan", result.Error.Message);
    }
}

using System;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartMoveCommandWithExFat : ExFatPartitionTestBase
{
    private const long StartSector = 2048;

    private static Task<Result> Move(TestCommandHelper testCommandHelper, string path, PartitionTableType tableType,
        long startSector, bool checkOnly = false) =>
        new PartMoveCommand(new NullLogger<PartMoveCommand>(), testCommandHelper, [], tableType, path, 1,
            startSector, checkOnly).Execute(default);

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, 20480)]
    [InlineData(PartitionTableType.MasterBootRecord, 4096)]
    [InlineData(PartitionTableType.GuidPartitionTable, 20480)]
    [InlineData(PartitionTableType.GuidPartitionTable, 4096)]
    public async Task When_MovingPartitionForward_Then_PartitionIsMovedAndFilesAreKept(
        PartitionTableType tableType, long newStartSector)
    {
        // arrange - disk with 32 MB exfat partition with files
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var sectors = 32.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 100.MB(), tableType, 4096, (StartSector, sectors));
        var files = await WriteFiles(testCommandHelper, path, tableType);

        // act - move partition forward, which overlaps old position when moved by less than partition size
        var result = await Move(testCommandHelper, path, tableType, newStartSector);

        // assert - partition is moved and file system has new start sector as partition offset
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(newStartSector, startSector);
        Assert.Equal(newStartSector + sectors - 1, endSector);
        var bootSector = await ReadBootSector(testCommandHelper, path, tableType);
        Assert.Equal((ulong)newStartSector, bootSector.PartitionOffset);
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_MovingPartitionBackward_Then_PartitionIsMovedAndFilesAreKept(
        PartitionTableType tableType)
    {
        // arrange - disk with 32 MB exfat partition with files starting at 10 MB
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var sectors = 32.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 100.MB(), tableType, 4096, (20480, sectors));
        var files = await WriteFiles(testCommandHelper, path, tableType);

        // act - move partition backward overlapping old position
        var result = await Move(testCommandHelper, path, tableType, StartSector);

        // assert - partition is moved and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        var bootSector = await ReadBootSector(testCommandHelper, path, tableType);
        Assert.Equal((ulong)StartSector, bootSector.PartitionOffset);
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_CheckingMove_Then_PartitionIsUnchanged()
    {
        // arrange - disk with exfat partition
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 100.MB(), tableType, 4096, (StartSector, 32.MB() / SectorSize));
        var before = await ReadBootRegions(testCommandHelper, path, tableType);

        // act - check move
        var result = await Move(testCommandHelper, path, tableType, 20480, true);

        // assert - partition is unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        var after = await ReadBootRegions(testCommandHelper, path, tableType);
        Assert.Equal(before.Main, after.Main);
        Assert.Equal(before.Backup, after.Backup);
    }
}

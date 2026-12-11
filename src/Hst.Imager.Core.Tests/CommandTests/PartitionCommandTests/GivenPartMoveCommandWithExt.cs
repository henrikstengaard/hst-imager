using System;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartMoveCommandWithExt : ExtPartitionTestBase
{
    [Theory]
    [InlineData("resize-ext2.img", PartitionTableType.MasterBootRecord, 4096)]
    [InlineData("resize-ext3.img", PartitionTableType.GuidPartitionTable, 4096)]
    [InlineData("resize-ext4.img", PartitionTableType.MasterBootRecord, 300000)]
    [InlineData("resize-ext4-nocsum.img", PartitionTableType.GuidPartitionTable, 300000)]
    public async Task When_MovingPartitionForward_Then_PartitionIsMovedAndFilesAreKept(string imageName,
        PartitionTableType tableType, long newStartSector)
    {
        // arrange - disk with partition with ext file system
        var path = $"{Guid.NewGuid()}.img";
        var image = ReadImage(imageName);
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, newStartSector * SectorSize + image.Length * 2L, tableType,
            image);
        var files = await ReadFiles(testCommandHelper, path, tableType);

        // act - move partition forward, which overlaps old position when moved by less than partition size
        var result = await Move(testCommandHelper, path, tableType, newStartSector);

        // assert - partition is moved and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(newStartSector, startSector);
        Assert.Equal(newStartSector + image.Length / SectorSize - 1, endSector);
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, tableType));
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_MovingPartitionBackward_Then_PartitionIsMovedAndFilesAreKept(
        PartitionTableType tableType)
    {
        // arrange - disk with partition with ext file system starting at 10 MB
        const long oldStartSector = 20480;
        var path = $"{Guid.NewGuid()}.img";
        var image = ReadImage("resize-ext4.img");
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, oldStartSector * SectorSize + image.Length * 2L, tableType,
            image, oldStartSector);
        var files = await ReadFiles(testCommandHelper, path, tableType);

        // act - move partition backward to 1 MB
        var result = await Move(testCommandHelper, path, tableType, StartSector);

        // assert - partition is moved and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + image.Length / SectorSize - 1, endSector);
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, tableType));
    }
}

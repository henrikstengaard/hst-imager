using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RdbCommandTests;

public class GivenRdbPartMoveCommandWithFileSystems : RdbPartitionTestBase
{
    private static Task<Result> Move(TestCommandHelper testCommandHelper, string path, int partitionNumber,
        uint startCylinder, bool checkOnly = false) =>
        new RdbPartMoveCommand(new NullLogger<RdbPartMoveCommand>(), testCommandHelper, [], path, partitionNumber,
            startCylinder, checkOnly).Execute(CancellationToken.None);

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("SFS0")]
    public async Task When_MovingFormattedPartition_Then_FileIsSame(string dosType)
    {
        // arrange - disk with formatted partition and file
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 30.MB(), dosType, true, 10.MB());
        var data = CreateFileData(2 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data);
        var startCylinder = (await ReadPartitionBlock(testCommandHelper, path)).LowCyl + 5;

        // act - move partition
        var result = await Move(testCommandHelper, path, 1, startCylinder);

        // assert - partition is moved and file is same
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(startCylinder, (await ReadPartitionBlock(testCommandHelper, path)).LowCyl);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1"));
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("SFS0")]
    public async Task When_MovingPartitionOverAnotherPartition_Then_FilesInBothPartitionsAreSame(string dosType)
    {
        // arrange - disk with 2 formatted partitions with files and free space after them
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 50.MB(), dosType, true, 10.MB(), 15.MB());
        var data1 = CreateFileData(2 * 1024 * 1024);
        var data2 = CreateFileData(3 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data1);
        await WriteFile(testCommandHelper, path, "file2", data2, 2);
        var partitionBlock2 = await ReadPartitionBlock(testCommandHelper, path, 2);

        // act - move partition 1 after partition 2
        var result = await Move(testCommandHelper, path, 1, partitionBlock2.HighCyl + 1);

        // assert - partition 1 is moved and keeps its number, partition 2 isn't changed
        Assert.True(result.IsSuccess, result.Error?.Message);
        var movedPartitionBlock = await ReadPartitionBlock(testCommandHelper, path);
        Assert.Equal("DH0", movedPartitionBlock.DriveName);
        Assert.Equal(partitionBlock2.HighCyl + 1, movedPartitionBlock.LowCyl);
        Assert.Equal(partitionBlock2.LowCyl, (await ReadPartitionBlock(testCommandHelper, path, 2)).LowCyl);

        // assert - files are same
        Assert.Equal(data1, await ReadFile(testCommandHelper, path, "file1"));
        Assert.Equal(data2, await ReadFile(testCommandHelper, path, "file2", 2));
    }

    [Fact]
    public async Task When_ExecutingPlannedMovesSwitchingPartitions_Then_FilesInBothPartitionsAreSame()
    {
        // arrange - disk with 2 formatted partitions with files and free space after them
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 50.MB(), "PFS3", true, 10.MB(), 15.MB());
        var data1 = CreateFileData(2 * 1024 * 1024);
        var data2 = CreateFileData(3 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data1);
        await WriteFile(testCommandHelper, path, "file2", data2, 2);

        // arrange - plan moves to place partition 2 before partition 1
        var partitionBlock1 = await ReadPartitionBlock(testCommandHelper, path);
        var partitionBlock2 = await ReadPartitionBlock(testCommandHelper, path, 2);
        var cylinderSize = PartitionGeometry.GetCylinderSize(partitionBlock1);
        var start = PartitionGeometry.GetStartOffset(partitionBlock1);
        var newStart1 = start + PartitionGeometry.GetSize(partitionBlock2);
        var planResult = RdbPartitionMovePlanner.Plan(
        [
            new RdbPartitionPosition(1, start, newStart1, PartitionGeometry.GetSize(partitionBlock1)),
            new RdbPartitionPosition(2, PartitionGeometry.GetStartOffset(partitionBlock2), start,
                PartitionGeometry.GetSize(partitionBlock2))
        ], start, 49.MB(), cylinderSize);
        Assert.True(planResult.IsSuccess, planResult.Error?.Message);

        // act - execute planned moves
        foreach (var move in planResult.Value)
        {
            var result = await Move(testCommandHelper, path, move.Number, (uint)(move.StartOffset / cylinderSize));
            Assert.True(result.IsSuccess, result.Error?.Message);
        }

        // assert - partitions are switched and files are same
        Assert.Equal(newStart1,
            PartitionGeometry.GetStartOffset(await ReadPartitionBlock(testCommandHelper, path)));
        Assert.Equal(start, PartitionGeometry.GetStartOffset(await ReadPartitionBlock(testCommandHelper, path, 2)));
        Assert.Equal(data1, await ReadFile(testCommandHelper, path, "file1"));
        Assert.Equal(data2, await ReadFile(testCommandHelper, path, "file2", 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_CheckingPartitionOnly_Then_PartitionIsNotMovedAndFileSystemErrorsAreReturned(bool damage)
    {
        // arrange - disk with formatted partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 30.MB(), "DOS3", true, 10.MB());
        var partitionBlock = await ReadPartitionBlock(testCommandHelper, path);

        // arrange - overwrite root block in middle of partition
        if (damage)
        {
            using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
            var stream = MediaHelper.GetStreamFromMedia(media);
            stream.Seek(PartitionGeometry.GetStartOffset(partitionBlock) +
                PartitionGeometry.GetSize(partitionBlock) / 2 - 64 * 1024, SeekOrigin.Begin);
            await stream.WriteAsync(CreateFileData(128 * 1024));
        }

        // act - check partition
        var result = await Move(testCommandHelper, path, 1, partitionBlock.LowCyl + 5, true);

        // assert - partition isn't moved
        Assert.Equal(!damage, result.IsSuccess);
        Assert.Equal(partitionBlock.LowCyl, (await ReadPartitionBlock(testCommandHelper, path)).LowCyl);
    }

    [Fact]
    public async Task When_MovingSmartFileSystemPartition_Then_PositionInRootBlockIsUpdated()
    {
        // arrange - disk with smart file system formatted partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 30.MB(), "SFS0", true, 10.MB());
        var startCylinder = (await ReadPartitionBlock(testCommandHelper, path)).LowCyl + 5;

        // act - move partition
        var result = await Move(testCommandHelper, path, 1, startCylinder);

        // assert - first byte at offset 0x20 in root block is start offset of moved partition
        Assert.True(result.IsSuccess, result.Error?.Message);
        var startOffset = PartitionGeometry.GetStartOffset(await ReadPartitionBlock(testCommandHelper, path));
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        stream.Seek(startOffset + 0x20, SeekOrigin.Begin);
        Assert.Equal(startOffset, BinaryPrimitives.ReadInt64BigEndian(await stream.ReadBytes(8)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task When_MovingPartitionBeyond4Gb_Then_DataIsSame(bool format)
    {
        // arrange - disk with partition 2 starting after 4gb
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 6.GB(), "PFS3", false, 5.GB(), 10.MB());
        var partitionBlock = await ReadPartitionBlock(testCommandHelper, path, 2);
        Assert.True(PartitionGeometry.GetStartOffset(partitionBlock) > uint.MaxValue);

        // arrange - write file to formatted partition or data to partition not formatted
        var data = CreateFileData(1024 * 1024);
        if (format)
        {
            using (var media = (await testCommandHelper.GetWritableFileMedia(path)).Value)
            {
                await FormatPartition(MediaHelper.GetStreamFromMedia(media), partitionBlock);
            }

            await WriteFile(testCommandHelper, path, "file1", data, 2);
        }
        else
        {
            using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
            var stream = MediaHelper.GetStreamFromMedia(media);
            stream.Seek(PartitionGeometry.GetStartOffset(partitionBlock), SeekOrigin.Begin);
            await stream.WriteAsync(data);
        }

        // act - move partition 2
        var startCylinder = partitionBlock.LowCyl + 5;
        var result = await Move(testCommandHelper, path, 2, startCylinder);

        // assert - partition is moved
        Assert.True(result.IsSuccess, result.Error?.Message);
        var movedPartitionBlock = await ReadPartitionBlock(testCommandHelper, path, 2);
        Assert.Equal(startCylinder, movedPartitionBlock.LowCyl);

        // assert - data is same
        if (format)
        {
            Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1", 2));
            return;
        }

        using var movedMedia = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var movedStream = MediaHelper.GetStreamFromMedia(movedMedia);
        movedStream.Seek(PartitionGeometry.GetStartOffset(movedPartitionBlock), SeekOrigin.Begin);
        Assert.Equal(data, await movedStream.ReadBytes(data.Length));
    }
}

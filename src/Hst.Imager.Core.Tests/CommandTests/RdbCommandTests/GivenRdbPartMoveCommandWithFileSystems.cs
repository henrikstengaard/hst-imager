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
        uint startCylinder) =>
        new RdbPartMoveCommand(new NullLogger<RdbPartMoveCommand>(), testCommandHelper, [], path, partitionNumber,
            startCylinder).Execute(CancellationToken.None);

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

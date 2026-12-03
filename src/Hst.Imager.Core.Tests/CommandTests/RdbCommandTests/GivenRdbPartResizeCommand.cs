using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RdbCommandTests;

public class GivenRdbPartResizeCommand : RdbPartitionTestBase
{
    private static Task<Result> Resize(TestCommandHelper testCommandHelper, string path, Size size,
        int partitionNumber = 1, uint? startCylinder = null, bool useExperimental = false, bool dryRun = false,
        CancellationToken token = default) =>
        new RdbPartResizeCommand(new NullLogger<RdbPartResizeCommand>(), testCommandHelper, [], path,
            partitionNumber, size, startCylinder, useExperimental, dryRun).Execute(token);

    private static Size Bytes(long size) => new(size, Unit.Bytes);

    [Theory]
    [InlineData("PFS3")]
    [InlineData("PDS3")]
    [InlineData("DOS3")]
    [InlineData("DOS7")]
    [InlineData("SFS0")]
    public async Task When_ExpandingPartition_Then_FileSystemIsExpandedAndFilesAreKept(string dosType)
    {
        // arrange - disk with formatted partition and file
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 60.MB(), dosType, true, 10.MB());
        var data = CreateFileData(2 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data);
        var before = await ReadPartitionBlock(testCommandHelper, path);

        // act - expand partition
        var result = await Resize(testCommandHelper, path, Bytes(40.MB()));

        // assert - partition is expanded and keeps start cylinder
        Assert.True(result.IsSuccess, result.Error?.Message);
        var after = await ReadPartitionBlock(testCommandHelper, path);
        Assert.Equal(before.LowCyl, after.LowCyl);
        Assert.True(PartitionGeometry.GetSize(after) >= 40.MB());

        // assert - file system uses new size and file is same
        Assert.True(await ReadVolumeSize(testCommandHelper, path) > 35.MB());
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1"));

        // assert - file larger than old size can be written
        var largeData = CreateFileData(20 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, "file2", largeData);
        Assert.Equal(largeData, await ReadFile(testCommandHelper, path, "file2"));
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1"));
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("DOS7")]
    [InlineData("SFS0")]
    public async Task When_ShrinkingPartitionWithFileInAreaCutOff_Then_FileIsRelocated(string dosType)
    {
        // arrange - disk with formatted partition and file placed after a deleted file
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 60.MB(), dosType, true, 40.MB());
        await WriteFile(testCommandHelper, path, "filler", CreateFileData(25 * 1024 * 1024));
        var data = CreateFileData(3 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data);
        await DeleteFile(testCommandHelper, path, "filler");

        // act - shrink partition
        var result = await Resize(testCommandHelper, path, Bytes(10.MB()));

        // assert - partition is shrunk and file is same
        Assert.True(result.IsSuccess, result.Error?.Message);
        var after = await ReadPartitionBlock(testCommandHelper, path);
        Assert.True(PartitionGeometry.GetSize(after) < 11.MB());
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1"));
    }

    [Fact]
    public async Task When_ResizingWithSizeZero_Then_PartitionUsesSpaceUpToNextPartition()
    {
        // arrange - disk with 3 partitions, where partition 2 is deleted
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 60.MB(), "PFS3", true, 10.MB(), 10.MB(), 10.MB());
        var data = CreateFileData(1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data, 3);
        using (var media = (await testCommandHelper.GetWritableFileMedia(path)).Value)
        {
            var rigidDiskBlock = await MediaHelper.ReadRigidDiskBlockFromMedia(media);
            rigidDiskBlock.PartitionBlocks = rigidDiskBlock.PartitionBlocks.Where(x => x.DriveName != "DH1").ToList();
            await MediaHelper.WriteRigidDiskBlockToMedia(media, rigidDiskBlock);
        }

        // act - resize partition 1 to all space available
        var result = await Resize(testCommandHelper, path, new Size());

        // assert - partition 1 ends before next partition, which isn't changed
        Assert.True(result.IsSuccess, result.Error?.Message);
        var next = await ReadPartitionBlock(testCommandHelper, path, 2);
        Assert.Equal("DH2", next.DriveName);
        Assert.Equal(next.LowCyl - 1, (await ReadPartitionBlock(testCommandHelper, path)).HighCyl);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1", 2));
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("SFS0")]
    public async Task When_ResizingWithStartCylinder_Then_PartitionIsMovedAndResized(string dosType)
    {
        // arrange - disk with formatted partition and file
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 60.MB(), dosType, true, 10.MB());
        var data = CreateFileData(2 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data);
        var startCylinder = (await ReadPartitionBlock(testCommandHelper, path)).LowCyl + 5;

        // act - resize partition with new start cylinder
        var result = await Resize(testCommandHelper, path, Bytes(20.MB()), startCylinder: startCylinder);

        // assert - partition is moved and expanded and file is same
        Assert.True(result.IsSuccess, result.Error?.Message);
        var after = await ReadPartitionBlock(testCommandHelper, path);
        Assert.Equal(startCylinder, after.LowCyl);
        Assert.True(PartitionGeometry.GetSize(after) >= 20.MB());
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1"));
    }

    [Fact]
    public async Task When_ResizingPartitionInPiStormRdb_Then_PartitionIsShrunk()
    {
        // arrange - pistorm rdb disk with pfs3 formatted partition
        var path = $"{Guid.NewGuid()}.vhd";
        using var testCommandHelper = new TestCommandHelper();
        await PiStormRdbTestHelper.CreatePiStormRdbDisk(testCommandHelper, path);
        var piStormPath = Path.Combine(path, "mbr", "2");

        // act - shrink partition in pistorm rdb
        var result = await Resize(testCommandHelper, piStormPath, Bytes(20.MB()));

        // assert - partition in pistorm rdb is shrunk
        Assert.True(result.IsSuccess, result.Error?.Message);
        var mediaResult = await testCommandHelper.GetReadableMedia([], piStormPath);
        using var media = MediaHelper.GetMediaWithPiStormRdbSupport(testCommandHelper, mediaResult.Value, piStormPath);
        var rigidDiskBlock = await MediaHelper.ReadRigidDiskBlockFromMedia(media);
        var size = PartitionGeometry.GetSize(rigidDiskBlock.PartitionBlocks.First());
        Assert.InRange(size, 20.MB(), 21.MB());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task When_DryRunOrCancelled_Then_DiskIsNotChanged(bool dryRun)
    {
        // arrange - disk with formatted partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 30.MB(), "PFS3", true, 10.MB());
        var before = await testCommandHelper.ReadMediaData(path);

        // act - dry run or cancelled resize
        if (dryRun)
        {
            var result = await Resize(testCommandHelper, path, Bytes(20.MB()), dryRun: true);
            Assert.True(result.IsSuccess, result.Error?.Message);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Resize(testCommandHelper, path, Bytes(20.MB()), token: new CancellationToken(true)));
        }

        // assert - disk is not changed
        Assert.True(Enumerable.SequenceEqual(before, await testCommandHelper.ReadMediaData(path)));
    }

    [Theory]
    [InlineData(1, 15, "are not available")] // overlaps next partition
    [InlineData(1, 100, "are not available")] // larger than disk
    [InlineData(1, 4, "fit")] // smaller than files
    [InlineData(0, 5, "Invalid partition number")]
    [InlineData(3, 5, "Invalid partition number")]
    public async Task When_ResizeIsNotPossible_Then_ErrorIsReturnedAndDiskIsNotChanged(int partitionNumber,
        int sizeInMb, string error)
    {
        // arrange - disk with 2 formatted partitions and file in partition 1
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 30.MB(), "PFS3", true, 10.MB(), 10.MB());
        await WriteFile(testCommandHelper, path, "file1", CreateFileData(5 * 1024 * 1024));
        var before = await testCommandHelper.ReadMediaData(path);

        // act - resize partition
        var result = await Resize(testCommandHelper, path, Bytes(sizeInMb.MB()), partitionNumber);

        // assert - error is returned and disk is not changed
        Assert.True(result.IsFaulted);
        Assert.Contains(error, result.Error.Message);
        Assert.True(Enumerable.SequenceEqual(before, await testCommandHelper.ReadMediaData(path)));
    }

    [Theory]
    [InlineData("PFS3", "not formatted")]
    [InlineData("SFS2", "unsupported file system")]
    public async Task When_PartitionIsNotFormattedOrUnsupported_Then_ErrorIsReturned(string dosType, string error)
    {
        // arrange - disk with partition not formatted
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 30.MB(), dosType, false, 10.MB());

        // act - resize partition
        var result = await Resize(testCommandHelper, path, Bytes(20.MB()));

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains(error, result.Error.Message);
    }

    [Fact]
    public async Task When_ExpandingPfs3ToExperimentalSizeWithoutUseExperimental_Then_ErrorIsReturned()
    {
        // arrange - disk larger than pfs3 max partition size
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 120.GB(), "PFS3", true, 10.MB());

        // act - resize partition to all space available
        var result = await Resize(testCommandHelper, path, new Size());

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains("experimental", result.Error.Message);
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RdbCommandTests;

public class GivenRdbPartMinSizeCommand : RdbPartitionTestBase
{
    private static RdbPartMinSizeCommand CreateCommand(TestCommandHelper testCommandHelper, string path,
        int partitionNumber = 1) =>
        new(new NullLogger<RdbPartMinSizeCommand>(), testCommandHelper, [], path, partitionNumber);

    private static Task<Result> Resize(TestCommandHelper testCommandHelper, string path, long size) =>
        new RdbPartResizeCommand(new NullLogger<RdbPartResizeCommand>(), testCommandHelper, [], path, 1,
            new Size(size, Unit.Bytes), null, false, false).Execute(CancellationToken.None);

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("DOS7")]
    [InlineData("SFS0")]
    public async Task When_CalculatingMinSize_Then_PartitionCanBeResizedToMinSizeAndNotSmaller(string dosType)
    {
        // arrange - disk with formatted partition and file
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 60.MB(), dosType, true, 40.MB());
        var data = CreateFileData(5 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data);
        var before = await testCommandHelper.ReadMediaData(path);

        // act - calculate min size
        var command = CreateCommand(testCommandHelper, path);
        var result = await command.Execute(CancellationToken.None);

        // assert - min size is calculated and disk is not changed
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.InRange(command.MinSize, data.Length, 20.MB());
        Assert.True(Enumerable.SequenceEqual(before, await testCommandHelper.ReadMediaData(path)));

        // assert - partition can't be resized to 1 cylinder less and error has min size
        var cylinderSize = PartitionGeometry.GetCylinderSize(await ReadPartitionBlock(testCommandHelper, path));
        result = await Resize(testCommandHelper, path, command.MinSize - cylinderSize);
        Assert.True(result.IsFaulted);
        Assert.Contains($"({command.MinSize} bytes)", result.Error.Message);

        // assert - partition can be resized to min size
        result = await Resize(testCommandHelper, path, command.MinSize);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(command.MinSize, PartitionGeometry.GetSize(await ReadPartitionBlock(testCommandHelper, path)));
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1"));
    }

    [Theory]
    [InlineData("PFS3", 1, "not formatted")]
    [InlineData("SFS2", 1, "unsupported file system")]
    [InlineData("PFS3", 2, "Invalid partition number")]
    public async Task When_MinSizeCanNotBeCalculated_Then_ErrorIsReturned(string dosType, int partitionNumber,
        string error)
    {
        // arrange - disk with partition not formatted
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 30.MB(), dosType, false, 10.MB());

        // act - calculate min size
        var result = await CreateCommand(testCommandHelper, path, partitionNumber).Execute(CancellationToken.None);

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains(error, result.Error.Message);
    }
}

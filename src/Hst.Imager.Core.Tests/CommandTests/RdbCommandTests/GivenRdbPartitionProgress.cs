using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RdbCommandTests;

public class GivenRdbPartitionProgress : RdbPartitionTestBase
{
    private static CommandBase CreateCommand(TestCommandHelper testCommandHelper, string path, bool resize,
        uint startCylinder) => resize
        ? new RdbPartResizeCommand(new NullLogger<RdbPartResizeCommand>(), testCommandHelper, [], path, 1,
            new Size(20.MB(), Unit.Bytes), startCylinder, false, false)
        : new RdbPartMoveCommand(new NullLogger<RdbPartMoveCommand>(), testCommandHelper, [], path, 1, startCylinder);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task When_DataIsMoved_Then_DataProcessedIsReported(bool resize)
    {
        // arrange - disk with formatted partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 60.MB(), "PFS3", true, 10.MB());
        var partitionBlock = await ReadPartitionBlock(testCommandHelper, path);
        var size = PartitionGeometry.GetSize(partitionBlock);

        // arrange - command with events
        var command = CreateCommand(testCommandHelper, path, resize, partitionBlock.LowCyl + 5);
        var dataProcessed = new List<DataProcessedEventArgs>();
        var messages = new List<string>();
        command.DataProcessed += (_, args) => dataProcessed.Add(args);
        command.InformationMessage += (_, message) => messages.Add(message);

        // act - move data in partition
        var result = await command.Execute(CancellationToken.None);

        // assert - data processed is reported from start to end and stages are reported
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.All(dataProcessed, x => Assert.Equal(size, x.BytesTotal));
        Assert.Equal(0, dataProcessed[0].BytesProcessed);
        Assert.Equal(size, dataProcessed[^1].BytesProcessed);
        Assert.Equal(100, dataProcessed[^1].PercentComplete);
        Assert.Single(dataProcessed, x => x.PercentComplete >= 100);
        Assert.Contains("Moving data", messages);
        Assert.Contains("Checking changed file system", messages);
    }

    [Fact]
    public async Task When_ReportingProgressFails_Then_PartitionIsStillMoved()
    {
        // arrange - disk with formatted partition and file
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 60.MB(), "PFS3", true, 10.MB());
        var data = CreateFileData(1024 * 1024);
        await WriteFile(testCommandHelper, path, "file1", data);
        var startCylinder = (await ReadPartitionBlock(testCommandHelper, path)).LowCyl + 5;

        // arrange - command with data processed event throwing exception
        var command = CreateCommand(testCommandHelper, path, false, startCylinder);
        command.DataProcessed += (_, _) => throw new InvalidOperationException();

        // act - move partition
        var result = await command.Execute(CancellationToken.None);

        // assert - partition is moved and file is same
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(startCylinder, (await ReadPartitionBlock(testCommandHelper, path)).LowCyl);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1"));
    }
}

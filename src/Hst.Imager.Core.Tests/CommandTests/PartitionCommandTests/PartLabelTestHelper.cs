using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

/// <summary>
/// Helper for tests changing volume name of partitions.
/// </summary>
internal static class PartLabelTestHelper
{
    public static Task<Result> ChangeLabel(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, string name, int partitionNumber = 1) =>
        new PartLabelCommand(new NullLogger<PartLabelCommand>(), testCommandHelper, [], tableType, path,
            partitionNumber, name).Execute(CancellationToken.None);

    /// <summary>
    /// Read partition from disk info, which partition page uses.
    /// </summary>
    public static async Task<PartInfo> ReadPart(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var diskInfo = await testCommandHelper.ReadDiskInfo(media);
        var part = tableType switch
        {
            PartitionTableType.MasterBootRecord => diskInfo.MbrPartitionTablePart,
            PartitionTableType.GuidPartitionTable => diskInfo.GptPartitionTablePart,
            _ => diskInfo.RdbPartitionTablePart
        };
        return part.Parts.Single(x => x.PartType == PartType.Partition && x.PartitionNumber == partitionNumber);
    }

    public static async Task AssertVolumeName(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, string name, int partitionNumber = 1)
    {
        var part = await ReadPart(testCommandHelper, path, tableType, partitionNumber);
        Assert.Equal(name, part.VolumeName);
    }

    /// <summary>
    /// Assert changing volume name fails without changing disk.
    /// </summary>
    public static async Task AssertChangeLabelFails(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, string name, string error, int partitionNumber = 1)
    {
        var before = await testCommandHelper.ReadMediaData(path);

        var result = await ChangeLabel(testCommandHelper, path, tableType, name, partitionNumber);

        Assert.True(result.IsFaulted);
        Assert.Contains(error, result.Error.Message);
        Assert.True(Enumerable.SequenceEqual(before, await testCommandHelper.ReadMediaData(path)));
    }
}

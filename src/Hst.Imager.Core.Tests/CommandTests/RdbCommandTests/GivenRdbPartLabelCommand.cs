using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RdbCommands;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Volumes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RdbCommandTests;

public class GivenRdbPartLabelCommand : RdbPartitionTestBase
{
    private static Task<Result> ChangeLabel(TestCommandHelper testCommandHelper, string path, string name,
        int partitionNumber = 1) =>
        new RdbPartLabelCommand(new NullLogger<RdbPartLabelCommand>(), testCommandHelper, [], path, partitionNumber,
            name).Execute(CancellationToken.None);

    private static async Task<string> ReadMountedName(TestCommandHelper testCommandHelper, string path,
        int partitionNumber)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var result = await new VolumeMounter().MountRdbFileSystemVolume(media, partitionNumber.ToString());
        Assert.True(result.IsSuccess, result.Error?.Message);
        await using var volume = result.Value.Item2;
        return volume.Name;
    }

    private static async Task<string[]> ReadVolumeNames(TestCommandHelper testCommandHelper, string path)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var diskInfo = await testCommandHelper.ReadDiskInfo(media);
        return diskInfo.RdbPartitionTablePart.Parts.Where(x => x.PartType == PartType.Partition)
            .Select(x => x.VolumeName).ToArray();
    }

    [Theory]
    [InlineData("DOS1")]
    [InlineData("DOS3")]
    [InlineData("DOS5")]
    [InlineData("DOS7")]
    [InlineData("PFS3")]
    [InlineData("PDS3")]
    [InlineData("SFS0")]
    public async Task When_ChangingVolumeName_Then_OnlyPartitionIsRenamedAndFilesAreKept(string dosType)
    {
        // arrange - disk with 2 formatted partitions and files in second partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 60.MB(), dosType, true, 20.MB(), 30.MB());
        var data = CreateFileData(500000);
        await WriteFile(testCommandHelper, path, "file1", data, 2);
        Assert.Equal(new[] { "Work", "Work" }, await ReadVolumeNames(testCommandHelper, path));

        // act & assert - change volume name to longer, max length and shorter names
        foreach (var name in new[] { "Mine Spil æøå", new string('x', 30), "A" })
        {
            var result = await ChangeLabel(testCommandHelper, path, name, 2);
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.Equal(new[] { "Work", name }, await ReadVolumeNames(testCommandHelper, path));
            Assert.Equal(name, await ReadMountedName(testCommandHelper, path, 2));
            Assert.Equal(data, await ReadFile(testCommandHelper, path, "file1", 2));
        }

        // assert - file system can still be written and has no errors
        await WriteFile(testCommandHelper, path, "file2", data, 2);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, "file2", 2));
        Assert.Equal("A", await ReadMountedName(testCommandHelper, path, 2));
        var minSizeResult = await new RdbPartMinSizeCommand(new NullLogger<RdbPartMinSizeCommand>(),
            testCommandHelper, [], path, 2).Execute(CancellationToken.None);
        Assert.True(minSizeResult.IsSuccess, minSizeResult.Error?.Message);
    }

    [Theory]
    [InlineData("DOS3", true, "", 1, "required")]
    [InlineData("DOS3", true, "a:b", 1, "can't contain")]
    [InlineData("PFS3", true, "a/b", 1, "can't contain")]
    [InlineData("SFS0", true, "1234567890123456789012345678901", 1, "longer than 30")]
    [InlineData("PFS3", false, "New", 1, "not formatted")]
    [InlineData("SFS2", false, "New", 1, "DOS type")]
    [InlineData("PFS3", true, "New", 2, "Invalid partition number")]
    public async Task When_VolumeNameCanNotBeChanged_Then_ErrorIsReturnedAndDiskIsNotChanged(string dosType,
        bool format, string name, int partitionNumber, string error)
    {
        // arrange - disk with partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateRdbDisk(testCommandHelper, path, 30.MB(), dosType, format, 20.MB());
        var before = await testCommandHelper.ReadMediaData(path);

        // act - change volume name
        var result = await ChangeLabel(testCommandHelper, path, name, partitionNumber);

        // assert - error is returned and disk isn't changed
        Assert.True(result.IsFaulted);
        Assert.Contains(error, result.Error.Message);
        Assert.True(Enumerable.SequenceEqual(before, await testCommandHelper.ReadMediaData(path)));

        // assert - volume name is only read from formatted partitions
        Assert.Equal(new[] { format ? "Work" : null }, await ReadVolumeNames(testCommandHelper, path));
    }
}

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.FsCommands;
using Hst.Imager.Core.UaeMetadatas;
using Hst.Imager.Core.Volumes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.VolumeTests;

/// <summary>
/// Media files are created on disk, as media manager only reuses opened media for files on disk and not for test medias.
/// </summary>
public sealed class GivenVolumeFactoryWithVolumesInSameMedia : IDisposable
{
    private readonly string _mediaPath = $"{Guid.NewGuid()}.vhd";
    private readonly TestCommandHelper _testCommandHelper = new();
    private readonly TestAppCache _appCache = new();

    public void Dispose()
    {
        _testCommandHelper.ClearActiveMedias();
        _testCommandHelper.Dispose();
        _appCache.Dispose();
        TestHelper.DeletePaths(_mediaPath);
    }

    [Theory]
    [InlineData("rdb", "dh0", "dh1")]
    [InlineData("mbr", "1", "2")]
    public async Task When_WritingToTwoPartitions_Then_FilesAreWrittenToBoth(string partitionTable,
        string partition1, string partition2)
    {
        // arrange - disk with two formatted partitions
        await CreateDisk(partitionTable);
        var path1 = Path.Combine(_mediaPath, partitionTable, partition1);
        var path2 = Path.Combine(_mediaPath, partitionTable, partition2);

        // act - write a file to each partition
        using (var factory = CreateFactory())
        {
            await WriteFile(factory, path1, "file1");
            await WriteFile(factory, path2, "file2");
            await WriteFile(factory, path1, "file3");
        }

        // assert - files are written to both partitions
        Assert.Equal(["file1", "file3"], await ListFiles(path1));
        Assert.Equal(["file2"], await ListFiles(path2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_WritingToMbrPartitionAndPiStormRdbPartition_Then_FilesAreWrittenToBoth(
        bool openPiStormRdbFirst)
    {
        // arrange - disk with fat16 and pistorm rdb partitions
        using (var testCommandHelper = new TestCommandHelper())
        {
            await MbrTestHelper.CreateMbrDiskWithFat16AndPiStormRdbPartitions(testCommandHelper, _mediaPath);
            await MbrTestHelper.FatFormatMbrPartition(testCommandHelper, _mediaPath, 0);

            var stream = testCommandHelper.GetTestMedia(_mediaPath).Stream;
            stream.Position = 0;
            await using var fileStream = File.Create(_mediaPath);
            await stream.CopyToAsync(fileStream);
        }

        var fatPath = Path.Combine(_mediaPath, "mbr", "1");
        var piStormPath = Path.Combine(_mediaPath, "mbr", "2", "rdb", "dh0");

        // act - write a file to each partition
        using (var factory = CreateFactory())
        {
            string[] paths = openPiStormRdbFirst ? [piStormPath, fatPath] : [fatPath, piStormPath];
            await WriteFile(factory, paths[0], "file1");
            await WriteFile(factory, paths[1], "file2");
            await WriteFile(factory, paths[0], "file3");
        }

        // assert - files are written to both partitions
        Assert.Equal(["file1", "file3"], await ListFiles(openPiStormRdbFirst ? piStormPath : fatPath));
        Assert.Equal(["file2"], await ListFiles(openPiStormRdbFirst ? fatPath : piStormPath));
    }

    [Fact]
    public async Task When_OpeningPartitionFails_Then_VolumeOpenedInSameMediaIsStillUsable()
    {
        // arrange - disk with two formatted partitions
        await CreateDisk("rdb");
        var path = Path.Combine(_mediaPath, "rdb", "dh0");

        // act - write files before and after opening a partition, that doesn't exist
        using (var factory = CreateFactory())
        {
            await WriteFile(factory, path, "file1");
            var result = await factory.Open(Path.Combine(_mediaPath, "rdb", "dh9"), VolumeAccess.Write);
            Assert.True(result.IsFaulted);
            await WriteFile(factory, path, "file2");
        }

        // assert - both files are written
        Assert.Equal(["file1", "file2"], await ListFiles(path));
    }

    [Fact]
    public async Task When_OpeningPartitionFails_Then_MediaIsClosed()
    {
        // arrange - disk with two formatted partitions
        await CreateDisk("rdb");

        // act - open a partition, that doesn't exist
        using var factory = CreateFactory();
        var result = await factory.Open(Path.Combine(_mediaPath, "rdb", "dh9"), VolumeAccess.Write);

        // assert - media file can be opened exclusively
        Assert.True(result.IsFaulted);
        await using var stream = File.Open(_mediaPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task When_FactoryIsDisposed_Then_MediaIsClosed()
    {
        // arrange - disk with two formatted partitions
        await CreateDisk("rdb");

        // act - write to both partitions
        using (var factory = CreateFactory())
        {
            await WriteFile(factory, Path.Combine(_mediaPath, "rdb", "dh0"), "file1");
            await WriteFile(factory, Path.Combine(_mediaPath, "rdb", "dh1"), "file2");
        }

        // assert - media file can be opened exclusively
        await using var stream = File.Open(_mediaPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_CopyingOrMovingBetweenPartitions_Then_FileIsInDestination(bool move)
    {
        // arrange - disk with two formatted partitions and a file in first partition
        await CreateDisk("rdb");
        var srcPath = Path.Combine(_mediaPath, "rdb", "dh0");
        var destPath = Path.Combine(_mediaPath, "rdb", "dh1");
        using (var factory = CreateFactory())
        {
            await WriteFile(factory, srcPath, "file1");
        }

        // act - copy or move file to second partition
        CommandBase command = move
            ? new FsMoveCommand(new NullLogger<FsMoveCommand>(), _testCommandHelper, [],
                Path.Combine(srcPath, "file1"), destPath)
            : new FsCopyCommand(new NullLogger<FsCopyCommand>(), _testCommandHelper, [],
                Path.Combine(srcPath, "file1"), destPath, false, false, true);
        var result = await command.Execute(CancellationToken.None);

        // assert - file is in destination and only in source, if copied
        Assert.True(result.IsSuccess, result.IsFaulted ? result.Error.ToString() : null);
        Assert.Equal(["file1"], await ListFiles(destPath));
        Assert.Equal(move ? [] : ["file1"], await ListFiles(srcPath));
    }

    private VolumeFactory CreateFactory() => new(_testCommandHelper, [], new UaeMetadataHelper(_appCache));

    private async Task CreateDisk(string partitionTable)
    {
        if (partitionTable == "mbr")
        {
            await MbrTestHelper.CreateMbrDisk(_testCommandHelper, _mediaPath, 100.MB());
            await MbrTestHelper.AddMbrPartition(_testCommandHelper, _mediaPath, 63, 60000);
            await MbrTestHelper.AddMbrPartition(_testCommandHelper, _mediaPath, 60001, 120000);
            await MbrTestHelper.FatFormatMbrPartition(_testCommandHelper, _mediaPath, 0);
            await MbrTestHelper.FatFormatMbrPartition(_testCommandHelper, _mediaPath, 1);
            return;
        }

        await TestHelper.CreateRdbDisk(_testCommandHelper, _mediaPath, 100.MB());
        await RdbTestHelper.AddPfs3RdbPartition(_testCommandHelper, _mediaPath, "DH0", 40.MB());
        await RdbTestHelper.AddPfs3RdbPartition(_testCommandHelper, _mediaPath, "DH1", 40.MB());
        await RdbTestHelper.Pfs3FormatRdbPartition(_testCommandHelper, _mediaPath, 0);
        await RdbTestHelper.Pfs3FormatRdbPartition(_testCommandHelper, _mediaPath, 1);
    }

    private static async Task WriteFile(VolumeFactory factory, string path, string name)
    {
        var result = await factory.Open(path, VolumeAccess.Write);
        Assert.True(result.IsSuccess, result.IsFaulted ? result.Error.ToString() : null);
        await VolumeTestContext.WriteFile(result.Value.Volume, [name], name);
    }

    /// <summary>
    /// List names of files with the content written to them.
    /// </summary>
    private async Task<string[]> ListFiles(string path)
    {
        using var factory = CreateFactory();
        var result = await factory.Open(path, VolumeAccess.Read);
        Assert.True(result.IsSuccess, result.IsFaulted ? result.Error.ToString() : null);

        var volume = result.Value.Volume;
        var names = (await volume.ListEntries([])).Value.Select(x => x.Name).Order().ToArray();
        foreach (var name in names)
        {
            Assert.Equal(name, await VolumeTestContext.ReadFile(volume, [name]), ignoreCase: true);
        }

        return names.Select(x => x.ToLowerInvariant()).ToArray();
    }
}

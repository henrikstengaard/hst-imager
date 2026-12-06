using System;
using System.Linq;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartResizeCommandWithFat32 : Fat32PartitionTestBase
{
    private const long StartSector = 2048;

    private static Task<Result> Resize(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long size, int partitionNumber = 1, long? startSector = null,
        bool dryRun = false) =>
        new PartResizeCommand(new NullLogger<PartResizeCommand>(), testCommandHelper, [], tableType, path,
            partitionNumber, new Size(size, Unit.Bytes), startSector, dryRun).Execute(default);

    /// <summary>
    /// Write files after a filler file, which is deleted, so files are placed at end of file system.
    /// </summary>
    private static async Task<(string Name, byte[] Data)[]> WriteFilesAtEnd(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType, int fillerSize)
    {
        await WriteFile(testCommandHelper, path, tableType, "filler.bin", new byte[fillerSize]);
        var files = await WriteFiles(testCommandHelper, path, tableType);
        await DeleteFile(testCommandHelper, path, tableType, "filler.bin");
        return files;
    }

    private static async Task<(string Name, byte[] Data)[]> WriteFiles(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType)
    {
        var files = GetFileNames(12).Select((name, i) => (name, CreateFileData(50000 + i * 12345, i))).ToArray();
        foreach (var (name, data) in files)
        {
            await WriteFile(testCommandHelper, path, tableType, name, data);
        }

        return files;
    }

    private static async Task AssertFiles(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, (string Name, byte[] Data)[] files)
    {
        await CheckFileSystem(testCommandHelper, path, tableType);
        foreach (var (name, data) in files)
        {
            Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, name));
        }
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ShrinkingPartitionWithFilesAtEnd_Then_FilesAreRelocatedAndKept(
        PartitionTableType tableType)
    {
        // arrange - disk with 64 MB fat32 partition and files at end of it
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 44 * 1024 * 1024);

        // act - shrink partition to 40 MB
        var result = await Resize(testCommandHelper, path, tableType, 40.MB());

        // assert - partition and file system are shrunk
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + 40.MB() / SectorSize - 1, endSector);
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        Assert.Equal(40.MB() / SectorSize, layout.TotalSectors);

        // assert - files are kept
        await AssertFiles(testCommandHelper, path, tableType, files);

        // assert - new file can be written using free space
        var data = CreateFileData(20 * 1024 * 1024, 100);
        await WriteFile(testCommandHelper, path, tableType, "new.bin", data);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "new.bin"));
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, 512)]
    [InlineData(PartitionTableType.GuidPartitionTable, 512)]
    [InlineData(PartitionTableType.MasterBootRecord, 1024)]
    [InlineData(PartitionTableType.GuidPartitionTable, 4096)]
    public async Task When_ExpandingPartitionRequiringLargerFat_Then_FileSystemIsExpandedAndFilesAreKept(
        PartitionTableType tableType, int clusterSize)
    {
        // arrange - disk with fat32 partition and files at start of it
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var size = clusterSize * 70000L;
        await CreateDisk(testCommandHelper, path, size * 3, tableType, clusterSize, (StartSector, size / SectorSize));
        var files = await WriteFiles(testCommandHelper, path, tableType);
        var before = await ReadLayout(testCommandHelper, path, tableType);

        // act - expand partition to double size
        var result = await Resize(testCommandHelper, path, tableType, size * 2);

        // assert - partition and file system are expanded with larger file allocation table
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + size * 2 / SectorSize - 1, endSector);
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        Assert.Equal(size * 2 / SectorSize, layout.TotalSectors);
        Assert.True(layout.FatSize > before.FatSize);

        // assert - files are kept
        await AssertFiles(testCommandHelper, path, tableType, files);

        // assert - free space is larger than old size and new file can be written
        Assert.True(await ReadAvailableSpace(testCommandHelper, path, tableType) > size);
        var data = CreateFileData((int)Math.Min(size, 40 * 1024 * 1024), 100);
        await WriteFile(testCommandHelper, path, tableType, "large.bin", data);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "large.bin"));
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ExpandingPartitionWithinFatCapacity_Then_FatSizeIsKept()
    {
        // arrange - disk with fat32 partition and files
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFiles(testCommandHelper, path, tableType);
        var before = await ReadLayout(testCommandHelper, path, tableType);
        var newSize = before.Size + (before.FatCapacity - before.ClusterCount) * 512;

        // act - expand partition to size, which file allocation table has room for
        var result = await Resize(testCommandHelper, path, tableType, newSize);

        // assert - file system is expanded with same file allocation table size
        Assert.True(result.IsSuccess, result.Error?.Message);
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        Assert.Equal(before.FatSize, layout.FatSize);
        Assert.Equal(newSize / SectorSize, layout.TotalSectors);
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ShrinkingPartitionBelowMinSize_Then_ErrorWithMinSizeIsReturnedAndPartitionIsUnchanged()
    {
        // arrange - disk with fat32 partition and 30 MB of files
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var data = CreateFileData(30 * 1024 * 1024, 1);
        await WriteFile(testCommandHelper, path, tableType, "file.bin", data);

        // act - shrink partition to 34 MB
        var result = await Resize(testCommandHelper, path, tableType, 34.MB());

        // assert - resize fails with min size and partition is unchanged
        Assert.True(result.IsFaulted);
        Assert.Contains("Min size", result.Error.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file.bin"));
    }

    [Fact]
    public async Task When_ShrinkingPartitionToMinSize_Then_PartitionIsShrunkAndFilesAreKept()
    {
        // arrange - disk with fat32 partition and files at end of it
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 30 * 1024 * 1024);
        await WriteFile(testCommandHelper, path, tableType, "dir1\\large.bin", CreateFileData(10 * 1024 * 1024, 2));

        // arrange - calculate min size
        var minSizeCommand = new PartMinSizeCommand(new NullLogger<PartMinSizeCommand>(), testCommandHelper, [],
            tableType, path, 1);
        var minSizeResult = await minSizeCommand.Execute(default);
        Assert.True(minSizeResult.IsSuccess, minSizeResult.Error?.Message);
        Assert.True(minSizeCommand.MinSize < 64.MB());

        // act - shrink partition to min size
        var result = await Resize(testCommandHelper, path, tableType, minSizeCommand.MinSize);

        // assert - partition is shrunk to min size and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(minSizeCommand.MinSize / SectorSize, endSector - startSector + 1);
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, 80)]
    [InlineData(PartitionTableType.MasterBootRecord, 40)]
    [InlineData(PartitionTableType.GuidPartitionTable, 80)]
    [InlineData(PartitionTableType.GuidPartitionTable, 40)]
    public async Task When_ResizingPartitionWithNewStartSector_Then_PartitionIsMovedAndResized(
        PartitionTableType tableType, int sizeMb)
    {
        // arrange - disk with fat32 partition and files at end of it
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 44 * 1024 * 1024);
        var newStartSector = StartSector + 10.MB() / SectorSize;

        // act - resize and move partition, which overlaps its old position
        var result = await Resize(testCommandHelper, path, tableType, sizeMb * 1024L * 1024,
            startSector: newStartSector);

        // assert - partition is moved and resized
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(newStartSector, startSector);
        Assert.Equal(newStartSector + sizeMb * 1024L * 1024 / SectorSize - 1, endSector);
        Assert.Equal((uint)newStartSector, await ReadHiddenSectors(testCommandHelper, path, tableType));
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        Assert.Equal(sizeMb * 1024L * 1024 / SectorSize, layout.TotalSectors);

        // assert - files are kept
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ResizingPartitionToAllAvailableSpace_Then_PartitionIsExpandedToNextPartition()
    {
        // arrange - disk with two fat32 partitions with space between them
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var secondStartSector = StartSector + 100.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize),
            (secondStartSector, 40.MB() / SectorSize));
        var files = await WriteFiles(testCommandHelper, path, tableType);

        // act - resize first partition with size 0 using all space up to second partition
        var result = await Resize(testCommandHelper, path, tableType, 0);

        // assert - first partition ends before second partition
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(secondStartSector - 1, endSector);
        await AssertFiles(testCommandHelper, path, tableType, files);
        await CheckFileSystem(testCommandHelper, path, tableType, 2);
    }

    [Fact]
    public async Task When_ResizingPartitionOverlappingOtherPartition_Then_ErrorIsReturned()
    {
        // arrange - disk with two fat32 partitions
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize),
            (StartSector + 70.MB() / SectorSize, 40.MB() / SectorSize));

        // act - expand first partition into second partition
        var result = await Resize(testCommandHelper, path, tableType, 80.MB());

        // assert - resize fails and partition is unchanged
        Assert.True(result.IsFaulted);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
    }

    [Fact]
    public async Task When_DryRunResizingPartition_Then_PartitionIsUnchanged()
    {
        // arrange - disk with fat32 partition
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 44 * 1024 * 1024);

        // act - dry run shrinking partition
        var result = await Resize(testCommandHelper, path, tableType, 40.MB(), dryRun: true);

        // assert - partition and file system are unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        Assert.Equal(64.MB() / SectorSize, layout.TotalSectors);
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ResizingPartitionWithoutFat32_Then_ErrorIsReturned()
    {
        // arrange - disk with partition, which isn't formatted
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512);
        using (var media = (await testCommandHelper.GetWritableFileMedia(path)).Value)
        {
            var disk = await Helpers.MediaHelper.ResolveVirtualDisk(media);
            new DiscUtils.Partitions.BiosPartitionTable(disk).CreatePrimaryBySector(StartSector,
                StartSector + 64.MB() / SectorSize - 1, DiscUtils.Partitions.BiosPartitionTypes.Fat32Lba, false);
        }

        // act - resize partition
        var result = await Resize(testCommandHelper, path, tableType, 40.MB());

        // assert - resize fails
        Assert.True(result.IsFaulted);
        Assert.Contains("FAT32", result.Error.Message);
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.FileSystems.Ntfs;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartResizeCommandWithNtfs : NtfsPartitionTestBase
{
    private const long StartSector = 2048;

    private static Task<Result> Resize(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long size, long? startSector = null, bool dryRun = false,
        int partitionNumber = 1) =>
        new PartResizeCommand(new NullLogger<PartResizeCommand>(), testCommandHelper, [], tableType, path,
            partitionNumber, new Size(size, Unit.Bytes), startSector, dryRun).Execute(default);

    private static async Task<long> GetMinSizeWithCommand(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType)
    {
        var command = new PartMinSizeCommand(new NullLogger<PartMinSizeCommand>(), testCommandHelper, [], tableType,
            path, 1);
        var result = await command.Execute(default);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return command.MinSize;
    }

    private static Dictionary<string, byte[]> CreateFiles(int count, int size, int seed = 0) =>
        Enumerable.Range(1, count).ToDictionary(i => i % 3 == 0 ? $"dir{i % 4}\\file{i}.bin" : $"file{i}.bin",
            i => CreateFileData(size, seed + i));

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ExpandingPartition_Then_FileSystemIsExpandedAndFilesAreKept(PartitionTableType tableType)
    {
        // arrange - disk with 32 MB ntfs partition with files
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, (StartSector, 32.MB() / SectorSize));
        var files = CreateFiles(20, 200_000);
        await WriteFiles(testCommandHelper, path, tableType, files);
        var availableSpace = await ReadAvailableSpace(testCommandHelper, path, tableType);

        // act - expand partition to 48 MB
        var result = await Resize(testCommandHelper, path, tableType, 48.MB());

        // assert - partition and file system are expanded and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + 48.MB() / SectorSize - 1, endSector);
        await AssertFileSystem(testCommandHelper, path, tableType, files);
        Assert.True(await ReadAvailableSpace(testCommandHelper, path, tableType) > availableSpace + 15.MB());

        // assert - new file can be written using new space
        var newFiles = new Dictionary<string, byte[]> { ["new.bin"] = CreateFileData(25 * 1024 * 1024, 100) };
        await WriteFiles(testCommandHelper, path, tableType, newFiles);
        await AssertFileSystem(testCommandHelper, path, tableType, files.Concat(newFiles).ToDictionary());
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ExpandingPartitionRequiringLargerClusterBitmap_Then_FileSystemIsExpanded(
        PartitionTableType tableType)
    {
        // arrange - disk with 16 MB ntfs partition with files, which has cluster bitmap in one cluster
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 600.MB(), tableType, (StartSector, 16.MB() / SectorSize));
        var files = CreateFiles(10, 100_000);
        await WriteFiles(testCommandHelper, path, tableType, files);

        // act - expand partition to 500 mb, which requires cluster bitmap with multiple clusters
        var result = await Resize(testCommandHelper, path, tableType, 500.MB());

        // assert - file system is expanded and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        await AssertFileSystem(testCommandHelper, path, tableType, files);
        Assert.True(await ReadAvailableSpace(testCommandHelper, path, tableType) > 450.MB());

        // assert - large file can be written
        var newFiles = new Dictionary<string, byte[]> { ["new.bin"] = CreateFileData(200 * 1024 * 1024, 100) };
        await WriteFiles(testCommandHelper, path, tableType, newFiles);
        await AssertFileSystem(testCommandHelper, path, tableType, files.Concat(newFiles).ToDictionary());
    }

    [Fact]
    public async Task When_ResizingPartitionToAllAvailableSpace_Then_PartitionIsExpandedToNextPartition()
    {
        // arrange - disk with 2 ntfs partitions with space between them
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        const long secondStartSector = 200000;
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, (StartSector, 32.MB() / SectorSize),
            (secondStartSector, 32.MB() / SectorSize));
        var files = CreateFiles(5, 100_000);
        await WriteFiles(testCommandHelper, path, tableType, files);

        // act - resize partition with size 0
        var result = await Resize(testCommandHelper, path, tableType, 0);

        // assert - partition ends before second partition
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(secondStartSector - 1, endSector);
        await AssertFileSystem(testCommandHelper, path, tableType, files);
        await AssertFileSystem(testCommandHelper, path, tableType, new Dictionary<string, byte[]>(), 2);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ShrinkingPartitionWithFilesAtEnd_Then_FilesAreRelocatedAndKept(
        PartitionTableType tableType)
    {
        // arrange - disk with 64 MB ntfs partition and files at end of it
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 50 * 1024 * 1024);
        Assert.True(await GetClustersRelocated(testCommandHelper, path, tableType, 40.MB()) > 0);

        // act - shrink partition to 40 MB
        var result = await Resize(testCommandHelper, path, tableType, 40.MB());

        // assert - partition and file system are shrunk and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + 40.MB() / SectorSize - 1, endSector);
        await AssertFileSystem(testCommandHelper, path, tableType, files);

        // assert - new file can be written using free space
        var newFiles = new Dictionary<string, byte[]> { ["new.bin"] = CreateFileData(5 * 1024 * 1024, 100) };
        await WriteFiles(testCommandHelper, path, tableType, newFiles);
        await AssertFileSystem(testCommandHelper, path, tableType, files.Concat(newFiles).ToDictionary());
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ShrinkingPartitionWithFragmentedFiles_Then_FilesAreRelocatedAndKept(
        PartitionTableType tableType)
    {
        // arrange - disk with 64 MB ntfs partition with fragmented files, where every other file is deleted
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 64.MB() / SectorSize));
        var files = CreateFiles(6, 8 * 1024 * 1024);
        await WriteFiles(testCommandHelper, path, tableType, files, fragmented: true);
        var deleted = files.Keys.Where((_, i) => i % 2 == 0).ToList();
        await DeleteFiles(testCommandHelper, path, tableType, deleted);
        foreach (var name in deleted)
        {
            files.Remove(name);
        }

        Assert.True(await GetClustersRelocated(testCommandHelper, path, tableType, 32.MB()) > 0);

        // act - shrink partition to 32 MB
        var result = await Resize(testCommandHelper, path, tableType, 32.MB());

        // assert - partition is shrunk and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        await AssertFileSystem(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ShrinkingPartitionWithLargeFileSpanningNewEnd_Then_FileIsRelocatedAndKept()
    {
        // arrange - disk with 64 MB ntfs partition with a large file after a deleted file
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 64.MB() / SectorSize));
        await WriteFiles(testCommandHelper, path, tableType,
            new Dictionary<string, byte[]> { ["first.bin"] = CreateFileData(24 * 1024 * 1024, 1) });
        var files = new Dictionary<string, byte[]> { ["large.bin"] = CreateFileData(30 * 1024 * 1024, 2) };
        await WriteFiles(testCommandHelper, path, tableType, files);
        await DeleteFiles(testCommandHelper, path, tableType, ["first.bin"]);
        Assert.True(await GetClustersRelocated(testCommandHelper, path, tableType, 40.MB()) > 0);

        // act - shrink partition to 40 MB
        var result = await Resize(testCommandHelper, path, tableType, 40.MB());

        // assert - partition is shrunk and file is kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        await AssertFileSystem(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ShrinkingPartitionBeforeMft_Then_MftIsRelocatedAndFilesAreKept()
    {
        // arrange - disk with 256 MB ntfs partition with many files, which has mft and mft mirror after 16 MB
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 300.MB(), tableType, (StartSector, 256.MB() / SectorSize));
        var files = Enumerable.Range(1, 1000)
            .ToDictionary(i => $"dir{i % 10}\\file{i}.txt", i => CreateFileData(100 + i % 3000, i));
        await WriteFiles(testCommandHelper, path, tableType, files);
        var newSize = 16.MB();
        const int sectorsPerCluster = 8;
        var newClusters = (newSize / SectorSize - 1) / sectorsPerCluster;
        var (bootSector, _) = await ReadBootSectors(testCommandHelper, path, tableType);
        var mftLcn = BinaryPrimitives.ReadInt64LittleEndian(bootSector.AsSpan(0x30));
        var mftMirrorLcn = BinaryPrimitives.ReadInt64LittleEndian(bootSector.AsSpan(0x38));
        Assert.True(mftLcn >= newClusters, "$MFT doesn't start after new end");
        Assert.True(mftMirrorLcn >= newClusters, "$MFTMirr doesn't start after new end");

        // act - shrink partition to 16 MB
        var result = await Resize(testCommandHelper, path, tableType, newSize);

        // assert - partition is shrunk, mft and mft mirror are relocated and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        (bootSector, _) = await ReadBootSectors(testCommandHelper, path, tableType);
        Assert.True(BinaryPrimitives.ReadInt64LittleEndian(bootSector.AsSpan(0x30)) < newClusters);
        Assert.True(BinaryPrimitives.ReadInt64LittleEndian(bootSector.AsSpan(0x38)) < newClusters);
        Assert.True(await GetMftLastCluster(testCommandHelper, path, tableType) < newClusters);
        await AssertFileSystem(testCommandHelper, path, tableType, files);

        // assert - new files can be written
        var newFiles = Enumerable.Range(1, 200)
            .ToDictionary(i => $"new\\file{i}.txt", i => CreateFileData(2000, 10000 + i));
        await WriteFiles(testCommandHelper, path, tableType, newFiles);
        await AssertFileSystem(testCommandHelper, path, tableType, files.Concat(newFiles).ToDictionary());
    }

    [Fact]
    public async Task When_ShrinkingPartitionBelowMinSize_Then_ErrorWithMinSizeIsReturnedAndPartitionIsUnchanged()
    {
        // arrange - disk with 64 MB ntfs partition with 30 MB files
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 64.MB() / SectorSize));
        var files = CreateFiles(30, 1024 * 1024);
        await WriteFiles(testCommandHelper, path, tableType, files);
        var before = await ReadBootSectors(testCommandHelper, path, tableType);

        // act - shrink partition to 20 MB
        var result = await Resize(testCommandHelper, path, tableType, 20.MB());

        // assert - resize fails with min size and partition is unchanged
        Assert.True(result.IsFaulted);
        Assert.Contains("Min size", result.Error.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
        var after = await ReadBootSectors(testCommandHelper, path, tableType);
        Assert.Equal(before.BootSector, after.BootSector);
        await AssertFileSystem(testCommandHelper, path, tableType, files);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ShrinkingPartitionToMinSize_Then_PartitionIsShrunkAndFilesAreKept(
        PartitionTableType tableType)
    {
        // arrange - disk with 64 MB ntfs partition and files at end of it
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 40 * 1024 * 1024);
        var minSize = await GetMinSizeWithCommand(testCommandHelper, path, tableType);
        Assert.True(minSize < 64.MB());

        // act - shrink partition to min size
        var result = await Resize(testCommandHelper, path, tableType, minSize);

        // assert - partition is shrunk to min size and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(minSize, (endSector - startSector + 1) * SectorSize);
        await AssertFileSystem(testCommandHelper, path, tableType, files);

        // assert - shrinking further fails
        var shrinkResult = await Resize(testCommandHelper, path, tableType, minSize - 4096);
        Assert.True(shrinkResult.IsFaulted);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, 80)]
    [InlineData(PartitionTableType.MasterBootRecord, 40)]
    [InlineData(PartitionTableType.GuidPartitionTable, 80)]
    [InlineData(PartitionTableType.GuidPartitionTable, 40)]
    public async Task When_ResizingPartitionWithNewStartSector_Then_PartitionIsMovedAndResized(
        PartitionTableType tableType, int sizeMb)
    {
        // arrange - disk with 64 MB ntfs partition and files at end of it
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 40 * 1024 * 1024);
        const long newStartSector = 10240;

        // act - resize and move partition
        var result = await Resize(testCommandHelper, path, tableType, sizeMb.MB(), newStartSector);

        // assert - partition is moved and resized and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(newStartSector, startSector);
        Assert.Equal(newStartSector + sizeMb.MB() / SectorSize - 1, endSector);
        await AssertFileSystem(testCommandHelper, path, tableType, files);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(80)]
    public async Task When_DryRunResizingPartition_Then_PartitionIsUnchanged(int sizeMb)
    {
        // arrange - disk with 64 MB ntfs partition with files at end
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 40 * 1024 * 1024);
        var before = await testCommandHelper.ReadMediaData(path);

        // act - dry run resize
        var result = await Resize(testCommandHelper, path, tableType, sizeMb.MB(), dryRun: true);

        // assert - disk is unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(before, await testCommandHelper.ReadMediaData(path));
        await AssertFileSystem(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ResizingDirtyFileSystem_Then_ErrorIsReturnedAndPartitionIsUnchanged()
    {
        // arrange - disk with ntfs partition marked dirty
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 32.MB() / SectorSize));
        await UpdateRecord(testCommandHelper, path, tableType, NtfsSystemFile.Volume, record =>
        {
            var information = record.GetAttribute(NtfsAttributeType.VolumeInformation);
            record.Bytes[information.Offset + information.ValueOffset + 0x0a] |= 0x01;
        });
        var before = await testCommandHelper.ReadMediaData(path);

        // act - expand partition
        var result = await Resize(testCommandHelper, path, tableType, 48.MB());

        // assert - resize fails and disk is unchanged
        Assert.True(result.IsFaulted);
        Assert.Contains("dirty", result.Error.Message);
        Assert.Equal(before, await testCommandHelper.ReadMediaData(path));
    }

    [Fact]
    public async Task When_ResizingHibernatedFileSystem_Then_ErrorIsReturnedAndPartitionIsUnchanged()
    {
        // arrange - disk with ntfs partition with active hibernation file
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 32.MB() / SectorSize));
        var hibernationFile = new byte[64 * 1024];
        Encoding.ASCII.GetBytes("HIBR").CopyTo(hibernationFile, 0);
        await WriteFiles(testCommandHelper, path, tableType,
            new Dictionary<string, byte[]> { ["hiberfil.sys"] = hibernationFile });
        var before = await testCommandHelper.ReadMediaData(path);

        // act - shrink partition
        var result = await Resize(testCommandHelper, path, tableType, 24.MB());

        // assert - resize fails and disk is unchanged
        Assert.True(result.IsFaulted);
        Assert.Contains("hibernated", result.Error.Message);
        Assert.Equal(before, await testCommandHelper.ReadMediaData(path));
    }

    [Fact]
    public async Task When_ResizingFileSystemWithUncleanLogFile_Then_ErrorIsReturned()
    {
        // arrange - disk with ntfs partition with log file restart area having a client in use
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, (StartSector, 32.MB() / SectorSize));
        using (var media = (await testCommandHelper.GetWritableFileMedia(path)).Value)
        {
            var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
            var volume = (await NtfsVolume.Open(stream, StartSector * SectorSize, default)).Value;
            var logFile = (await volume.ReadRecord(NtfsSystemFile.LogFile, default)).Value
                .GetAttribute(NtfsAttributeType.Data);
            var page = new byte[512];
            Encoding.ASCII.GetBytes("RSTR").CopyTo(page, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(0x18), 0x30);
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(0x30 + 0x0c), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(0x30 + 0x0e), 0);
            await volume.WriteData(logFile.Runs, 0, page, 0, page.Length);
            await stream.FlushAsync();
        }

        // act - expand partition
        var result = await Resize(testCommandHelper, path, tableType, 48.MB());

        // assert - resize fails
        Assert.True(result.IsFaulted);
        Assert.Contains("cleanly", result.Error.Message);
    }
}

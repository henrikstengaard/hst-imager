using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.FileSystems.ExFat;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartResizeCommandWithExFat : ExFatPartitionTestBase
{
    private const long StartSector = 2048;

    private static Task<Result> Resize(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long size, int partitionNumber = 1, long? startSector = null,
        bool dryRun = false, bool checkOnly = false) =>
        new PartResizeCommand(new NullLogger<PartResizeCommand>(), testCommandHelper, [], tableType, path,
            partitionNumber, new Size(size, Unit.Bytes), startSector, dryRun, checkOnly).Execute(default);

    /// <summary>
    /// Read root directory by following its cluster chain in file allocation table.
    /// </summary>
    private static async Task<byte[]> ReadRootDirectory(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        var bootSector = await ReadBootSector(testCommandHelper, path, tableType);
        var layout = bootSector.Layout;
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var offset = startSector * SectorSize;

        var cluster = bootSector.RootCluster;
        using var rootDirectory = new MemoryStream();
        while (cluster != 0xFFFFFFFF)
        {
            var data = new byte[layout.BytesPerCluster];
            stream.Seek(layout.GetClusterOffset(offset, cluster), SeekOrigin.Begin);
            await stream.ReadExactlyAsync(data);
            rootDirectory.Write(data);

            var entry = new byte[4];
            stream.Seek(offset + (long)layout.FatOffset * SectorSize + cluster * 4L, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(entry);
            cluster = BinaryPrimitives.ReadUInt32LittleEndian(entry);
        }

        return rootDirectory.ToArray();
    }

    /// <summary>
    /// Read first cluster of allocation bitmap from its directory entry in root directory.
    /// </summary>
    private static async Task<uint> ReadAllocationBitmapFirstCluster(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType)
    {
        var entries = await ReadRootDirectory(testCommandHelper, path, tableType);
        var offset = Enumerable.Range(0, entries.Length / 32).First(i => entries[i * 32] == 0x81) * 32;
        return BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(offset + 20));
    }

    /// <summary>
    /// Mark free clusters from first cluster as bad clusters in file allocation table and allocated in allocation
    /// bitmap, which is contiguous.
    /// </summary>
    private static async Task MarkFreeClustersBad(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, uint firstCluster, int count)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        var layout = (await ReadBootSector(testCommandHelper, path, tableType)).Layout;
        var bitmapFirstCluster = await ReadAllocationBitmapFirstCluster(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var offset = startSector * SectorSize;

        var fatOffset = offset + (long)layout.FatOffset * SectorSize;
        var fat = new byte[layout.FatLength * SectorSize];
        stream.Seek(fatOffset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(fat);

        var bitmapOffset = layout.GetClusterOffset(offset, bitmapFirstCluster);
        var bitmap = new byte[(layout.ClusterCount + 7) / 8];
        stream.Seek(bitmapOffset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bitmap);

        var marked = 0;
        for (var cluster = firstCluster; marked < count; cluster++)
        {
            var index = cluster - 2;
            if ((bitmap[index / 8] & (1 << (int)(index % 8))) != 0)
            {
                continue;
            }

            bitmap[index / 8] |= (byte)(1 << (int)(index % 8));
            BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan((int)cluster * 4), 0xFFFFFFF7);
            marked++;
        }

        stream.Seek(fatOffset, SeekOrigin.Begin);
        await stream.WriteAsync(fat);
        stream.Seek(bitmapOffset, SeekOrigin.Begin);
        await stream.WriteAsync(bitmap);
    }

    /// <summary>
    /// Read general secondary flags and first cluster of stream extension directory entry for file in root
    /// directory.
    /// </summary>
    private static async Task<(byte Flags, uint FirstCluster)> ReadStreamExtension(
        TestCommandHelper testCommandHelper, string path, PartitionTableType tableType, string name)
    {
        var entries = await ReadRootDirectory(testCommandHelper, path, tableType);
        for (var i = 0; i < entries.Length; i += 32)
        {
            if (entries[i] != 0x85)
            {
                continue;
            }

            var secondaryCount = entries[i + 1];
            var nameLength = entries[i + 32 + 3];
            var entryName = new StringBuilder();
            for (var j = 2; j <= secondaryCount; j++)
            {
                entryName.Append(Encoding.Unicode.GetString(entries, i + j * 32 + 2, 30));
            }

            if (entryName.ToString()[..nameLength] == name)
            {
                return (entries[i + 32 + 1], BinaryPrimitives.ReadUInt32LittleEndian(entries.AsSpan(i + 32 + 20)));
            }
        }

        throw new IOException($"File '{name}' not found");
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, 4096)]
    [InlineData(PartitionTableType.GuidPartitionTable, 4096)]
    [InlineData(PartitionTableType.MasterBootRecord, 512)]
    [InlineData(PartitionTableType.GuidPartitionTable, 32768)]
    public async Task When_ShrinkingPartitionWithFilesAtEnd_Then_FilesAreRelocatedAndKept(
        PartitionTableType tableType, int clusterSize)
    {
        // arrange - disk with 64 MB exfat partition and files at end of it
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, clusterSize,
            (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 44 * 1024 * 1024);

        // act - shrink partition to 40 MB
        var result = await Resize(testCommandHelper, path, tableType, 40.MB());

        // assert - partition and file system are shrunk
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + 40.MB() / SectorSize - 1, endSector);
        var layout = (await ReadBootSector(testCommandHelper, path, tableType)).Layout;
        Assert.Equal((ulong)(40.MB() / SectorSize), layout.VolumeLength);

        // assert - files are kept
        await AssertFiles(testCommandHelper, path, tableType, files);

        // assert - new file can be written using free space
        var data = CreateFileData(20 * 1024 * 1024, 100);
        await WriteFile(testCommandHelper, path, tableType, "new.bin", data);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "new.bin"));
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ShrinkingPartitionWithContiguousFileAtEnd_Then_FileGetsFatChainAndIsKept()
    {
        // arrange - disk with 64 MB exfat partition and contiguous file written after filler file, which is
        // deleted, so file starts before new end and ends after it
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize));
        await WriteFile(testCommandHelper, path, tableType, "filler.bin", new byte[30 * 1024 * 1024]);
        var data = CreateFileData(20 * 1024 * 1024, 1);
        await WriteFile(testCommandHelper, path, tableType, "large.bin", data);
        await DeleteFile(testCommandHelper, path, tableType, "filler.bin");
        var before = await ReadStreamExtension(testCommandHelper, path, tableType, "large.bin");

        // act - shrink partition to 40 MB
        var result = await Resize(testCommandHelper, path, tableType, 40.MB());

        // assert - file is kept and only has a fat chain, if it was contiguous before it was relocated
        Assert.True(result.IsSuccess, result.Error?.Message);
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "large.bin"));
        var after = await ReadStreamExtension(testCommandHelper, path, tableType, "large.bin");
        Assert.Equal(before.FirstCluster, after.FirstCluster);
        Assert.Equal(0, after.Flags & 0x2);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, 512)]
    [InlineData(PartitionTableType.GuidPartitionTable, 512)]
    [InlineData(PartitionTableType.MasterBootRecord, 4096)]
    [InlineData(PartitionTableType.GuidPartitionTable, 32768)]
    public async Task When_ExpandingPartitionRequiringLargerFat_Then_FileSystemIsExpandedAndFilesAreKept(
        PartitionTableType tableType, int clusterSize)
    {
        // arrange - disk with exfat partition and files
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var size = Math.Max(clusterSize * 4000L, 16.MB());
        await CreateDisk(testCommandHelper, path, size * 5, tableType, clusterSize, (StartSector, size / SectorSize));
        var files = await WriteFiles(testCommandHelper, path, tableType);
        var before = (await ReadBootSector(testCommandHelper, path, tableType)).Layout;

        // act - expand partition to 4 times size
        var result = await Resize(testCommandHelper, path, tableType, size * 4);

        // assert - partition and file system are expanded with larger file allocation table
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + size * 4 / SectorSize - 1, endSector);
        var layout = (await ReadBootSector(testCommandHelper, path, tableType)).Layout;
        Assert.Equal((ulong)(size * 4 / SectorSize), layout.VolumeLength);
        Assert.True(layout.FatLength > before.FatLength);
        Assert.True(layout.ClusterHeapOffset > before.ClusterHeapOffset);

        // assert - allocation bitmap keeps first cluster at start of cluster heap
        Assert.Equal(2U, await ReadAllocationBitmapFirstCluster(testCommandHelper, path, tableType));

        // assert - files are kept
        await AssertFiles(testCommandHelper, path, tableType, files);

        // assert - free space is larger than old size and new file can be written
        Assert.True(await ReadAvailableSpace(testCommandHelper, path, tableType) > size);
        var data = CreateFileData((int)Math.Min(size * 2, 40 * 1024 * 1024), 100);
        await WriteFile(testCommandHelper, path, tableType, "large.bin", data);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "large.bin"));
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ExpandingPartitionWithinFatCapacity_Then_FatIsKept()
    {
        // arrange - disk with exfat partition and files
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFiles(testCommandHelper, path, tableType);
        var before = (await ReadBootSector(testCommandHelper, path, tableType)).Layout;
        var fatCapacity = before.FatLength * (long)SectorSize / 4 - 2;
        Assert.True(fatCapacity > before.ClusterCount);
        var newSize = (before.ClusterHeapOffset + fatCapacity * before.SectorsPerCluster) * SectorSize;

        // act - expand partition to size, which file allocation table has room for
        var result = await Resize(testCommandHelper, path, tableType, newSize);

        // assert - file system is expanded with same file allocation table
        Assert.True(result.IsSuccess, result.Error?.Message);
        var layout = (await ReadBootSector(testCommandHelper, path, tableType)).Layout;
        Assert.Equal(before.FatLength, layout.FatLength);
        Assert.Equal(before.ClusterHeapOffset, layout.ClusterHeapOffset);
        Assert.Equal((uint)fatCapacity, layout.ClusterCount);
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ExpandingPartitionRequiringLargerAllocationBitmap_Then_FilesAreKept()
    {
        // arrange - disk with exfat partition with 512 bytes clusters, so allocation bitmap uses many clusters
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 16.MB() / SectorSize));
        var files = await WriteFiles(testCommandHelper, path, tableType);

        // act - expand partition to 128 MB
        var result = await Resize(testCommandHelper, path, tableType, 128.MB());

        // assert - allocation bitmap keeps first cluster and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(2U, await ReadAllocationBitmapFirstCluster(testCommandHelper, path, tableType));
        await AssertFiles(testCommandHelper, path, tableType, files);

        // assert - free space can be used
        var data = CreateFileData(100 * 1024 * 1024, 100);
        await WriteFile(testCommandHelper, path, tableType, "large.bin", data);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "large.bin"));
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ShrinkingPartitionBelowMinSize_Then_ErrorWithMinSizeIsReturnedAndPartitionIsUnchanged()
    {
        // arrange - disk with exfat partition and 30 MB of files
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize));
        var data = CreateFileData(30 * 1024 * 1024, 1);
        await WriteFile(testCommandHelper, path, tableType, "file.bin", data);

        // act - shrink partition to 29 MB
        var result = await Resize(testCommandHelper, path, tableType, 29.MB());

        // assert - resize fails with min size and partition is unchanged
        Assert.True(result.IsFaulted);
        Assert.Contains("Min size", result.Error.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file.bin"));
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public async Task When_ShrinkingPartitionToMinSize_Then_PartitionIsShrunkAndFilesAreKept(int clusterSize)
    {
        // arrange - disk with exfat partition and files at end of it
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, clusterSize,
            (StartSector, 64.MB() / SectorSize));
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

        // assert - partition can't be shrunk further
        Assert.True((await Resize(testCommandHelper, path, tableType, minSizeCommand.MinSize - clusterSize))
            .IsFaulted);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, 80)]
    [InlineData(PartitionTableType.MasterBootRecord, 40)]
    [InlineData(PartitionTableType.GuidPartitionTable, 80)]
    [InlineData(PartitionTableType.GuidPartitionTable, 40)]
    public async Task When_ResizingPartitionWithNewStartSector_Then_PartitionIsMovedAndResized(
        PartitionTableType tableType, int sizeMb)
    {
        // arrange - disk with exfat partition and files at end of it
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize));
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
        var bootSector = await ReadBootSector(testCommandHelper, path, tableType);
        Assert.Equal((ulong)newStartSector, bootSector.PartitionOffset);
        Assert.Equal((ulong)(sizeMb * 1024L * 1024 / SectorSize), bootSector.Layout.VolumeLength);

        // assert - files are kept
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ResizingPartitionToAllAvailableSpace_Then_PartitionIsExpandedToNextPartition()
    {
        // arrange - disk with two exfat partitions with space between them
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var secondStartSector = StartSector + 100.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize),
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
    public async Task When_DryRunResizingPartition_Then_PartitionIsUnchanged()
    {
        // arrange - disk with exfat partition
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize));
        var files = await WriteFilesAtEnd(testCommandHelper, path, tableType, 44 * 1024 * 1024);
        var before = await ReadBootRegions(testCommandHelper, path, tableType);

        // act - dry run shrinking partition
        var result = await Resize(testCommandHelper, path, tableType, 40.MB(), dryRun: true);

        // assert - partition and file system are unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
        var after = await ReadBootRegions(testCommandHelper, path, tableType);
        Assert.Equal(before.Main, after.Main);
        Assert.Equal(before.Backup, after.Backup);
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_CheckingExpandIntoSpaceUsedByOtherPartition_Then_CheckSucceedsAndPartitionIsUnchanged()
    {
        // arrange - disk with two exfat partitions next to each other
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize),
            (StartSector + 64.MB() / SectorSize, 40.MB() / SectorSize));

        // act - check expanding first partition into second partition, which can be deleted before expanding
        var result = await Resize(testCommandHelper, path, tableType, 100.MB(), checkOnly: true);

        // assert - check succeeds and partition and file system are unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
        var layout = (await ReadBootSector(testCommandHelper, path, tableType)).Layout;
        Assert.Equal((ulong)(64.MB() / SectorSize), layout.VolumeLength);
    }

    [Fact]
    public async Task When_ResizingDirtyFileSystem_Then_ErrorIsReturnedAndPartitionIsUnchanged()
    {
        // arrange - disk with exfat partition marked dirty
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize));
        await SetVolumeDirty(testCommandHelper, path, tableType);

        // act - shrink partition
        var result = await Resize(testCommandHelper, path, tableType, 40.MB());

        // assert - resize fails and partition is unchanged
        Assert.True(result.IsFaulted);
        Assert.Contains("dirty", result.Error.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
    }

    [Fact]
    public async Task When_ShrinkingPartitionWithManyFilesInDirectory_Then_DirectoryIsRelocatedAndFilesAreKept()
    {
        // arrange - disk with exfat partition with 512 bytes clusters and directory using many clusters at end of
        // file system
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        await WriteFile(testCommandHelper, path, tableType, "filler.bin", new byte[44 * 1024 * 1024]);
        var files = Enumerable.Range(1, 100)
            .Select(i => ($"directory\\File with a long name number {i}.bin", CreateFileData(1000 + i * 100, i)))
            .ToArray();
        foreach (var (name, data) in files)
        {
            await WriteFile(testCommandHelper, path, tableType, name, data);
        }

        await DeleteFile(testCommandHelper, path, tableType, "filler.bin");

        // act - shrink partition to 40 MB
        var result = await Resize(testCommandHelper, path, tableType, 40.MB());

        // assert - files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        await AssertFiles(testCommandHelper, path, tableType, files);
    }

    [Fact]
    public async Task When_ShrinkingPartitionWithBadClustersToMinSize_Then_PartitionIsShrunkAndFilesAreKept()
    {
        // arrange - disk with exfat partition, large file at end of it and bad clusters in free space before it
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 4096, (StartSector, 64.MB() / SectorSize));
        await WriteFile(testCommandHelper, path, tableType, "filler.bin", new byte[20 * 1024 * 1024]);
        var data = CreateFileData(36 * 1024 * 1024, 3);
        await WriteFile(testCommandHelper, path, tableType, "large.bin", data);
        await DeleteFile(testCommandHelper, path, tableType, "filler.bin");
        await MarkFreeClustersBad(testCommandHelper, path, tableType, 100, 1000);

        // arrange - calculate min size
        var minSizeCommand = new PartMinSizeCommand(new NullLogger<PartMinSizeCommand>(), testCommandHelper, [],
            tableType, path, 1);
        var minSizeResult = await minSizeCommand.Execute(default);
        Assert.True(minSizeResult.IsSuccess, minSizeResult.Error?.Message);

        // act - shrink partition to min size
        var result = await Resize(testCommandHelper, path, tableType, minSizeCommand.MinSize);

        // assert - partition is shrunk to min size, bad clusters are kept and file is kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + minSizeCommand.MinSize / SectorSize - 1, endSector);
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "large.bin"));
        Assert.True(await ReadAvailableSpace(testCommandHelper, path, tableType) < 1000L * 4096);
    }

    [Fact]
    public async Task When_GettingMaxSize_Then_FileSystemCanBeExpandedToMaxSizeButNotLarger()
    {
        // arrange - disk with exfat partition with 512 bytes clusters
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var offset = StartSector * SectorSize;

        // act - get max size
        var maxSizeResult = await ExFatResizer.GetMaxSize(stream, offset, default);

        // assert - file system can be expanded to max size, but not one sector more
        Assert.True(maxSizeResult.IsSuccess, maxSizeResult.Error?.Message);
        Assert.True(maxSizeResult.Value > 64.MB());
        Assert.True((await ExFatResizer.Resize(stream, offset, maxSizeResult.Value, true, null, default)).IsSuccess);
        Assert.True((await ExFatResizer.Resize(stream, offset, maxSizeResult.Value + SectorSize, true, null,
            default)).IsFaulted);
    }
}

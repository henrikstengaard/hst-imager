using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.FileSystems.Fat32;
using Hst.Imager.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartResizeCommandWithFat32 : Fat32PartitionTestBase
{
    private const long StartSector = 2048;

    private static Task<Result> Resize(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long size, int partitionNumber = 1, long? startSector = null,
        bool dryRun = false, bool checkOnly = false) =>
        new PartResizeCommand(new NullLogger<PartResizeCommand>(), testCommandHelper, [], tableType, path,
            partitionNumber, new Size(size, Unit.Bytes), startSector, dryRun, checkOnly).Execute(default);

    /// <summary>
    /// Add extended partition in second master boot record partition entry with a logical partition formatted with
    /// FAT32 file system. Logical partition starts 2048 sectors after extended boot record at start of extended
    /// partition.
    /// </summary>
    private static async Task AddExtendedPartition(TestCommandHelper testCommandHelper, string path,
        long extendedStartSector, long extendedSectors, long logicalSectors)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);

        var mbr = new byte[SectorSize];
        stream.Seek(0, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(mbr);
        mbr[0x1ce + 4] = 0x0f;
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(0x1ce + 8), (uint)extendedStartSector);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr.AsSpan(0x1ce + 12), (uint)extendedSectors);
        stream.Seek(0, SeekOrigin.Begin);
        await stream.WriteAsync(mbr);

        var ebr = new byte[SectorSize];
        ebr[0x1be + 4] = 0x0c;
        BinaryPrimitives.WriteUInt32LittleEndian(ebr.AsSpan(0x1be + 8), 2048);
        BinaryPrimitives.WriteUInt32LittleEndian(ebr.AsSpan(0x1be + 12), (uint)logicalSectors);
        ebr[0x1fe] = 0x55;
        ebr[0x1ff] = 0xaa;
        stream.Seek(extendedStartSector * SectorSize, SeekOrigin.Begin);
        await stream.WriteAsync(ebr);

        await Fat32Formatter.FormatPartition(stream, (extendedStartSector + 2048) * SectorSize,
            logicalSectors * SectorSize, SectorSize, 63, 255, "LOGICAL", 512);
    }

    /// <summary>
    /// Mark free clusters from first cluster as bad clusters in all file allocation tables.
    /// </summary>
    private static async Task MarkFreeClustersBad(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, uint firstCluster, int count)
    {
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var fat = new byte[layout.FatSize * layout.BytesPerSector];
        stream.Seek(startSector * SectorSize + layout.GetFatOffset(0), SeekOrigin.Begin);
        await stream.ReadExactlyAsync(fat);

        var marked = 0;
        for (var cluster = firstCluster; marked < count; cluster++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan((int)cluster * 4)) != 0)
            {
                continue;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan((int)cluster * 4), 0x0ffffff7);
            marked++;
        }

        for (var fatNumber = 0; fatNumber < layout.NumberOfFats; fatNumber++)
        {
            stream.Seek(startSector * SectorSize + layout.GetFatOffset(fatNumber), SeekOrigin.Begin);
            await stream.WriteAsync(fat);
        }
    }

    /// <summary>
    /// Read entries of first file allocation table.
    /// </summary>
    private static async Task<uint[]> ReadFat(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType)
    {
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var fat = new byte[layout.FatSize * layout.BytesPerSector];
        stream.Seek(startSector * SectorSize + layout.GetFatOffset(0), SeekOrigin.Begin);
        await stream.ReadExactlyAsync(fat);
        var entries = new uint[layout.MaxCluster + 1];
        for (var cluster = 0; cluster < entries.Length; cluster++)
        {
            entries[cluster] = BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan(cluster * 4));
        }

        return entries;
    }

    /// <summary>
    /// Set reserved upper 4 bits of used entries in file allocation tables.
    /// </summary>
    private static async Task SetReservedBits(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, uint reservedBits)
    {
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var fat = new byte[layout.FatSize * layout.BytesPerSector];
        stream.Seek(startSector * SectorSize + layout.GetFatOffset(0), SeekOrigin.Begin);
        await stream.ReadExactlyAsync(fat);

        for (var cluster = 2; cluster <= layout.MaxCluster; cluster++)
        {
            var entry = BinaryPrimitives.ReadUInt32LittleEndian(fat.AsSpan(cluster * 4));
            if ((entry & 0x0FFFFFFF) != 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(fat.AsSpan(cluster * 4), reservedBits | entry);
            }
        }

        for (var fatNumber = 0; fatNumber < layout.NumberOfFats; fatNumber++)
        {
            stream.Seek(startSector * SectorSize + layout.GetFatOffset(fatNumber), SeekOrigin.Begin);
            await stream.WriteAsync(fat);
        }
    }

    private static async Task<byte[]> ReadSector(TestCommandHelper testCommandHelper, string path, long sector)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var bytes = new byte[SectorSize];
        stream.Seek(sector * SectorSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bytes);
        return bytes;
    }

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

    [Fact]
    public async Task When_ResizingPartitionBeforeExtendedPartitionToAllAvailableSpace_Then_PartitionEndsBeforeExtendedPartition()
    {
        // arrange - disk with fat32 primary partition followed by extended partition with logical partition
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var extendedStartSector = StartSector + 100.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        await AddExtendedPartition(testCommandHelper, path, extendedStartSector, 90.MB() / SectorSize,
            40.MB() / SectorSize);
        var ebr = await ReadSector(testCommandHelper, path, extendedStartSector);
        var files = await WriteFiles(testCommandHelper, path, tableType);

        // act - resize primary partition with size 0 using all space up to extended partition
        var result = await Resize(testCommandHelper, path, tableType, 0);

        // assert - primary partition ends before extended partition, which is unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(extendedStartSector - 1, endSector);
        Assert.Equal(ebr, await ReadSector(testCommandHelper, path, extendedStartSector));
        await AssertFiles(testCommandHelper, path, tableType, files);
        await CheckFileSystem(testCommandHelper, path, tableType, 2);
    }

    [Fact]
    public async Task When_ResizingPartitionOverlappingExtendedPartition_Then_ErrorIsReturned()
    {
        // arrange - disk with fat32 primary partition followed by extended partition with logical partition
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var extendedStartSector = StartSector + 70.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        await AddExtendedPartition(testCommandHelper, path, extendedStartSector, 90.MB() / SectorSize,
            40.MB() / SectorSize);
        var ebr = await ReadSector(testCommandHelper, path, extendedStartSector);

        // act - expand primary partition over extended boot record before logical partition
        var result = await Resize(testCommandHelper, path, tableType, 71.MB());

        // assert - resize fails and primary partition and extended boot record are unchanged
        Assert.True(result.IsFaulted);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
        Assert.Equal(ebr, await ReadSector(testCommandHelper, path, extendedStartSector));
    }

    [Fact]
    public async Task When_CheckingExpandIntoSpaceUsedByOtherPartition_Then_CheckSucceedsAndPartitionIsUnchanged()
    {
        // arrange - disk with two fat32 partitions next to each other
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize),
            (StartSector + 64.MB() / SectorSize, 40.MB() / SectorSize));

        // act - check expanding first partition into second partition, which can be deleted before expanding
        var result = await Resize(testCommandHelper, path, tableType, 100.MB(), checkOnly: true);

        // assert - check succeeds and partition and file system are unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + 64.MB() / SectorSize - 1, endSector);
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        Assert.Equal(64.MB() / SectorSize, layout.TotalSectors);
    }

    [Fact]
    public async Task When_CheckingExpandLargerThanFat32Supports_Then_ErrorIsReturned()
    {
        // arrange - disk with fat32 partition
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));

        // act - check expanding partition to 3 TB, which is larger than FAT32 supports
        var result = await Resize(testCommandHelper, path, tableType, 3L * 1024 * 1024 * 1024 * 1024,
            checkOnly: true);

        // assert - check fails
        Assert.True(result.IsFaulted);
        Assert.Contains("FAT32", result.Error.Message);
    }

    [Fact]
    public async Task When_ShrinkingPartitionWithBadClustersToMinSize_Then_PartitionIsShrunkAndFilesAreKept()
    {
        // arrange - disk with fat32 partition, large file at end of it and bad clusters in free space before it
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        await WriteFile(testCommandHelper, path, tableType, "filler.bin", new byte[20 * 1024 * 1024]);
        var data = CreateFileData(36 * 1024 * 1024, 3);
        await WriteFile(testCommandHelper, path, tableType, "large.bin", data);
        await DeleteFile(testCommandHelper, path, tableType, "filler.bin");
        await MarkFreeClustersBad(testCommandHelper, path, tableType, 3, 10000);

        // arrange - calculate min size
        var minSizeCommand = new PartMinSizeCommand(new NullLogger<PartMinSizeCommand>(), testCommandHelper, [],
            tableType, path, 1);
        var minSizeResult = await minSizeCommand.Execute(default);
        Assert.True(minSizeResult.IsSuccess, minSizeResult.Error?.Message);

        // act - shrink partition to min size
        var result = await Resize(testCommandHelper, path, tableType, minSizeCommand.MinSize);

        // assert - partition is shrunk to min size and file is kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (_, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector + minSizeCommand.MinSize / SectorSize - 1, endSector);
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "large.bin"));
    }

    [Fact]
    public async Task When_GettingMaxSize_Then_FileSystemCanBeExpandedToMaxSizeButNotLarger()
    {
        // arrange - disk with fat32 partition with 512 bytes clusters, which max size is limited by max clusters
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var offset = StartSector * SectorSize;

        // act - get max size
        var maxSizeResult = await Fat32Resizer.GetMaxSize(stream, offset, default);

        // assert - file system can be expanded to max size, but not one cluster more
        Assert.True(maxSizeResult.IsSuccess, maxSizeResult.Error?.Message);
        Assert.True(maxSizeResult.Value > 64.MB());
        Assert.True(maxSizeResult.Value <= ((long)uint.MaxValue + 1) * SectorSize);
        Assert.True((await Fat32Resizer.Resize(stream, offset, maxSizeResult.Value, true, null, default)).IsSuccess);
        Assert.True((await Fat32Resizer.Resize(stream, offset, maxSizeResult.Value + 512, true, null, default))
            .IsFaulted);
    }

    [Fact]
    public async Task When_CheckingResizeToAllAvailableSpaceLargerThanFat32Supports_Then_SizeIsLimitedToMaxSize()
    {
        // arrange - 200 GB disk with fat32 partition with 512 bytes clusters, which supports max 128 GB
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 200L * 1024 * 1024 * 1024, tableType, 512,
            (StartSector, 64.MB() / SectorSize));

        // act - check resizing partition with size 0 using all available space
        var result = await Resize(testCommandHelper, path, tableType, 0, checkOnly: true);

        // assert - check succeeds, as size is limited to max size of fat32 file system
        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(128)]
    public async Task When_ResizingFileSystemWithReservedBitsInFatEntries_Then_ReservedBitsAreKept(int sizeMb)
    {
        // arrange - disk with fat32 partition with a file and reserved bits set in used file allocation table
        // entries. shrinking to 40 MB keeps file allocation table, expanding to 128 MB enlarges it
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var data = CreateFileData(1024 * 1024, 3);
        await WriteFile(testCommandHelper, path, tableType, "file.bin", data);
        await SetReservedBits(testCommandHelper, path, tableType, 0x50000000);

        // act - resize partition
        var result = await Resize(testCommandHelper, path, tableType, sizeMb * 1024L * 1024);

        // assert - used entries keep their reserved bits and file is kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var usedEntries = (await ReadFat(testCommandHelper, path, tableType))
            .Skip(2)
            .Where(x => (x & 0x0FFFFFFF) != 0)
            .ToList();
        Assert.True(usedEntries.Count > 1024 * 1024 / 512);
        Assert.All(usedEntries, x => Assert.Equal(0x50000000U, x & 0xF0000000));
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file.bin"));
    }
}

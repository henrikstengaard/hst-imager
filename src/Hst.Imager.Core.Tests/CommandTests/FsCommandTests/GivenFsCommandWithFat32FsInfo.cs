using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.FsCommands;
using Hst.Imager.Core.FileSystems.Fat32;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;
using Hst.Imager.Core.UaeMetadatas;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.FsCommandTests;

/// <summary>
/// Tests free cluster count and next free cluster in FAT32 file system info sector are updated, when files are
/// written or deleted with fs commands.
/// </summary>
public class GivenFsCommandWithFat32FsInfo : Fat32PartitionTestBase
{
    private const long DiskSize = 80 * 1024 * 1024;
    private const long PartitionStartSector = 2048;
    private const long PartitionSectors = 64 * 1024 * 1024 / SectorSize;
    private const int ClusterSize = 512;

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, "mbr")]
    [InlineData(PartitionTableType.GuidPartitionTable, "gpt")]
    public async Task WhenCopyingFilesThenFreeClustersInFsInfoAreUpdated(PartitionTableType tableType,
        string tableName)
    {
        // arrange - paths
        var diskPath = $"{Guid.NewGuid()}.img";
        var srcPath = $"{Guid.NewGuid()}";

        try
        {
            // arrange - create disk with fat32 formatted partition
            using var testCommandHelper = new TestCommandHelper();
            await CreateDisk(testCommandHelper, diskPath, DiskSize, tableType, ClusterSize,
                (PartitionStartSector, PartitionSectors));
            var (formattedFreeClusters, _) = await ReadFsInfo(testCommandHelper, diskPath, tableType);

            // arrange - create local directory with files
            CreateLocalFiles(srcPath);

            // act - copy files to partition
            var command = new FsCopyCommand(new NullLogger<FsCopyCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(), srcPath, Path.Combine(diskPath, tableName, "1"), true, false, true);
            var result = await command.Execute(CancellationToken.None);
            testCommandHelper.ClearActiveMedias();

            // assert - files are copied
            Assert.True(result.IsSuccess, result.Error?.ToString());

            // assert - free clusters in fs info are equal to free clusters in file allocation table and less than
            // free clusters after format
            var (freeClusters, nextFree) = await ReadFsInfo(testCommandHelper, diskPath, tableType);
            var (expectedFreeClusters, expectedNextFree) =
                await CountFreeClusters(testCommandHelper, diskPath, tableType);
            Assert.Equal(expectedFreeClusters, freeClusters);
            Assert.Equal(expectedNextFree, nextFree);
            Assert.True(freeClusters < formattedFreeClusters);
        }
        finally
        {
            DeletePaths(diskPath, srcPath);
        }
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, "mbr")]
    [InlineData(PartitionTableType.GuidPartitionTable, "gpt")]
    public async Task WhenDeletingFilesThenFreeClustersInFsInfoAreUpdated(PartitionTableType tableType,
        string tableName)
    {
        // arrange - paths
        var diskPath = $"{Guid.NewGuid()}.img";
        var srcPath = $"{Guid.NewGuid()}";

        try
        {
            // arrange - create disk with fat32 formatted partition and copy files to it
            using var testCommandHelper = new TestCommandHelper();
            await CreateDisk(testCommandHelper, diskPath, DiskSize, tableType, ClusterSize,
                (PartitionStartSector, PartitionSectors));
            CreateLocalFiles(srcPath);
            var copyCommand = new FsCopyCommand(new NullLogger<FsCopyCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(), srcPath, Path.Combine(diskPath, tableName, "1"), true, false, true);
            Assert.True((await copyCommand.Execute(CancellationToken.None)).IsSuccess);
            testCommandHelper.ClearActiveMedias();
            var (copiedFreeClusters, _) = await ReadFsInfo(testCommandHelper, diskPath, tableType);

            // act - delete directory with files from partition
            var command = new FsDelCommand(testCommandHelper, new List<IPhysicalDrive>(),
                Path.Combine(diskPath, tableName, "1", "dir1"));
            var result = await command.Execute(CancellationToken.None);
            testCommandHelper.ClearActiveMedias();

            // assert - directory is deleted
            Assert.True(result.IsSuccess, result.Error?.ToString());

            // assert - free clusters in fs info are equal to free clusters in file allocation table and more than
            // free clusters before delete
            var (freeClusters, nextFree) = await ReadFsInfo(testCommandHelper, diskPath, tableType);
            var (expectedFreeClusters, expectedNextFree) =
                await CountFreeClusters(testCommandHelper, diskPath, tableType);
            Assert.Equal(expectedFreeClusters, freeClusters);
            Assert.Equal(expectedNextFree, nextFree);
            Assert.True(freeClusters > copiedFreeClusters);
        }
        finally
        {
            DeletePaths(diskPath, srcPath);
        }
    }

    [Fact]
    public async Task WhenListingDirectoryThenFsInfoIsNotChanged()
    {
        // arrange - paths
        var diskPath = $"{Guid.NewGuid()}.img";
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;

        try
        {
            // arrange - create disk with fat32 formatted partition and fs info with free clusters not updated
            using var testCommandHelper = new TestCommandHelper();
            await CreateDisk(testCommandHelper, diskPath, DiskSize, tableType, ClusterSize,
                (PartitionStartSector, PartitionSectors));
            await WriteFsInfo(testCommandHelper, diskPath, tableType, 1234, 5678);

            // act - list directory in partition
            var command = new FsDirCommand(new NullLogger<FsDirCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(), Path.Combine(diskPath, "mbr", "1"), true);
            var result = await command.Execute(CancellationToken.None);
            testCommandHelper.ClearActiveMedias();

            // assert - directory is listed
            Assert.True(result.IsSuccess, result.Error?.ToString());

            // assert - fs info is not changed, as nothing is written to file system
            var (freeClusters, nextFree) = await ReadFsInfo(testCommandHelper, diskPath, tableType);
            Assert.Equal(1234U, freeClusters);
            Assert.Equal(5678U, nextFree);
        }
        finally
        {
            DeletePaths(diskPath);
        }
    }

    private static void CreateLocalFiles(string path)
    {
        for (var dir = 1; dir <= 2; dir++)
        {
            var dirPath = Path.Combine(path, $"dir{dir}");
            Directory.CreateDirectory(dirPath);
            for (var file = 1; file <= 5; file++)
            {
                File.WriteAllBytes(Path.Combine(dirPath, $"file with long name {file}.bin"),
                    CreateFileData(file * 10000, dir * 10 + file));
            }
        }
    }

    private static async Task<(uint FreeClusters, uint NextFree)> ReadFsInfo(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType)
    {
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var fsInfo = new byte[SectorSize];
        stream.Seek((startSector + layout.FsInfoSector) * SectorSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(fsInfo);
        return (BitConverter.ToUInt32(fsInfo, 0x1e8), BitConverter.ToUInt32(fsInfo, 0x1ec));
    }

    private static async Task WriteFsInfo(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, uint freeClusters, uint nextFree)
    {
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var position = (startSector + layout.FsInfoSector) * SectorSize;
        var fsInfo = new byte[SectorSize];
        stream.Seek(position, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(fsInfo);
        BitConverter.GetBytes(freeClusters).CopyTo(fsInfo, 0x1e8);
        BitConverter.GetBytes(nextFree).CopyTo(fsInfo, 0x1ec);
        stream.Seek(position, SeekOrigin.Begin);
        await stream.WriteAsync(fsInfo);
    }

    /// <summary>
    /// Count free clusters and first free cluster in file allocation table.
    /// </summary>
    private static async Task<(uint FreeClusters, uint NextFree)> CountFreeClusters(
        TestCommandHelper testCommandHelper, string path, PartitionTableType tableType)
    {
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var fat = new byte[layout.FatSize * layout.BytesPerSector];
        stream.Seek(startSector * SectorSize + layout.GetFatOffset(0), SeekOrigin.Begin);
        await stream.ReadExactlyAsync(fat);

        uint freeClusters = 0;
        var nextFree = uint.MaxValue;
        for (var cluster = 2U; cluster <= layout.MaxCluster; cluster++)
        {
            if ((BitConverter.ToUInt32(fat, (int)cluster * 4) & 0x0FFFFFFF) != 0)
            {
                continue;
            }

            freeClusters++;
            nextFree = Math.Min(nextFree, cluster);
        }

        return (freeClusters, nextFree);
    }

    private static void DeletePaths(params string[] paths)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }

            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}

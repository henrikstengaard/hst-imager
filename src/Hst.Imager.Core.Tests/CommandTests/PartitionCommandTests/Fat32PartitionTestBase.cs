using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.FileSystems.Fat32;
using Hst.Imager.Core.Helpers;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

/// <summary>
/// Base for tests moving and resizing master boot record and guid partition table partitions with FAT32 file system.
/// </summary>
public abstract class Fat32PartitionTestBase
{
    protected const int SectorSize = 512;

    /// <summary>
    /// Create disk with partitions formatted with FAT32 file system. Partitions are defined by start sector and
    /// number of sectors.
    /// </summary>
    protected static async Task CreateDisk(TestCommandHelper testCommandHelper, string path, long diskSize,
        PartitionTableType tableType, int clusterSize, params (long StartSector, long Sectors)[] partitions)
    {
        testCommandHelper.AddTestMedia(path, diskSize);

        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var disk = await MediaHelper.ResolveVirtualDisk(media);

        if (tableType == PartitionTableType.MasterBootRecord)
        {
            var biosPartitionTable = BiosPartitionTable.Initialize(disk);
            foreach (var (startSector, sectors) in partitions)
            {
                biosPartitionTable.CreatePrimaryBySector(startSector, startSector + sectors - 1,
                    BiosPartitionTypes.Fat32Lba, false);
            }
        }
        else
        {
            var guidPartitionTable = GuidPartitionTable.Initialize(disk);
            foreach (var (startSector, sectors) in partitions)
            {
                guidPartitionTable.Create(startSector, startSector + sectors - 1,
                    GuidPartitionTypes.WindowsBasicData, 0, "Data");
            }
        }

        foreach (var (startSector, sectors) in partitions)
        {
            await Fat32Formatter.FormatPartition(disk.Content, startSector * SectorSize, sectors * SectorSize,
                SectorSize, 63, 255, "TEST", clusterSize);
        }
    }

    protected static async Task<(long StartSector, long EndSector)> ReadPartition(
        TestCommandHelper testCommandHelper, string path, PartitionTableType tableType, int partitionNumber = 1)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var disk = await MediaHelper.ResolveVirtualDisk(media);
        var partition = GetPartitionTable(disk, tableType).Partitions[partitionNumber - 1];
        return (partition.FirstSector, partition.LastSector);
    }

    protected static async Task<Fat32Layout> ReadLayout(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        return (await Fat32Layout.Read(stream, startSector * SectorSize, CancellationToken.None)).Value;
    }

    protected static async Task<uint> ReadHiddenSectors(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var bootSector = new byte[SectorSize];
        stream.Seek(startSector * SectorSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bootSector);
        return BitConverter.ToUInt32(bootSector, 0x1c);
    }

    /// <summary>
    /// Check file system with min size calculation, which reads all directories and file allocation table.
    /// </summary>
    protected static async Task<long> CheckFileSystem(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var result = await Fat32Resizer.GetMinSize(stream, startSector * SectorSize, CancellationToken.None);
        if (result.IsFaulted)
        {
            throw new IOException(result.Error.Message);
        }

        return result.Value;
    }

    protected static byte[] CreateFileData(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    protected static async Task WriteFile(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, string name, byte[] data, int partitionNumber = 1)
    {
        await UseFileSystem(testCommandHelper, path, tableType, partitionNumber, true, fileSystem =>
        {
            // file system paths use backslash as separator on all platforms, so directory isn't found with
            // Path.GetDirectoryName, which only uses backslash as separator on Windows
            var separatorIndex = name.LastIndexOf('\\');
            if (separatorIndex > 0)
            {
                fileSystem.CreateDirectory(name[..separatorIndex]);
            }

            using var stream = fileSystem.OpenFile(name, FileMode.Create, FileAccess.ReadWrite);
            stream.Write(data);
        });
    }

    protected static Task DeleteFile(TestCommandHelper testCommandHelper, string path, PartitionTableType tableType,
        string name, int partitionNumber = 1) =>
        UseFileSystem(testCommandHelper, path, tableType, partitionNumber, true,
            fileSystem => fileSystem.DeleteFile(name));

    protected static async Task<byte[]> ReadFile(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, string name, int partitionNumber = 1)
    {
        byte[] data = null;
        await UseFileSystem(testCommandHelper, path, tableType, partitionNumber, false, fileSystem =>
        {
            using var stream = fileSystem.OpenFile(name, FileMode.Open, FileAccess.Read);
            using var memoryStream = new MemoryStream();
            stream.CopyTo(memoryStream);
            data = memoryStream.ToArray();
        });
        return data;
    }

    protected static async Task<long> ReadAvailableSpace(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        long availableSpace = 0;
        await UseFileSystem(testCommandHelper, path, tableType, partitionNumber, false,
            fileSystem => availableSpace = fileSystem.AvailableSpace);
        return availableSpace;
    }

    private static async Task UseFileSystem(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber, bool writable, Action<FatFileSystem> action)
    {
        using var media = writable
            ? (await testCommandHelper.GetWritableFileMedia(path)).Value
            : (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var disk = await MediaHelper.ResolveVirtualDisk(media);
        var partition = GetPartitionTable(disk, tableType).Partitions[partitionNumber - 1];
        using var partitionStream = partition.Open();
        using var fileSystem = new FatFileSystem(partitionStream);
        Assert.Equal(FatType.Fat32, fileSystem.FatVariant);
        action(fileSystem);
    }

    private static PartitionTable GetPartitionTable(VirtualDisk disk, PartitionTableType tableType) =>
        tableType == PartitionTableType.MasterBootRecord
            ? new BiosPartitionTable(disk)
            : new GuidPartitionTable(disk);

    protected static string[] GetFileNames(int count) =>
        Enumerable.Range(1, count).Select(i => i % 3 == 0
            ? $"dir{i % 4}\\Long file name number {i}.bin"
            : $"file{i}.bin").ToArray();
}

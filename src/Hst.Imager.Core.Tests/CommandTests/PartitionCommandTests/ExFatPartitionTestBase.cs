using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.ExFat;
using DiscUtils.Partitions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.FileSystems.ExFat;
using Hst.Imager.Core.Helpers;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

/// <summary>
/// Base for tests moving and resizing master boot record and guid partition table partitions with exFAT file system.
/// </summary>
public abstract class ExFatPartitionTestBase
{
    protected const int SectorSize = 512;

    /// <summary>
    /// Open media as readable and assert it's opened, so an error opening it is reported instead of a null media.
    /// </summary>
    protected static async Task<Models.Media> OpenReadableMedia(TestCommandHelper testCommandHelper, string path)
    {
        var mediaResult = await testCommandHelper.GetReadableFileMedia(path);
        Assert.True(mediaResult.IsSuccess, $"Failed to open '{path}' as readable: {mediaResult.Error}");
        return mediaResult.Value;
    }

    /// <summary>
    /// Open media as writable and assert it's opened, so an error opening it is reported instead of a null media.
    /// </summary>
    protected static async Task<Models.Media> OpenWritableMedia(TestCommandHelper testCommandHelper, string path)
    {
        var mediaResult = await testCommandHelper.GetWritableFileMedia(path);
        Assert.True(mediaResult.IsSuccess, $"Failed to open '{path}' as writable: {mediaResult.Error}");
        return mediaResult.Value;
    }

    /// <summary>
    /// Create disk with partitions formatted with exFAT file system. Partitions are defined by start sector and
    /// number of sectors.
    /// </summary>
    protected static async Task CreateDisk(TestCommandHelper testCommandHelper, string path, long diskSize,
        PartitionTableType tableType, int clusterSize, params (long StartSector, long Sectors)[] partitions)
    {
        testCommandHelper.AddTestMedia(path, diskSize);

        using var media = await OpenWritableMedia(testCommandHelper, path);
        var disk = await MediaHelper.ResolveVirtualDisk(media);

        if (tableType == PartitionTableType.MasterBootRecord)
        {
            var biosPartitionTable = BiosPartitionTable.Initialize(disk);
            foreach (var (startSector, sectors) in partitions)
            {
                biosPartitionTable.CreatePrimaryBySector(startSector, startSector + sectors - 1,
                    BiosPartitionTypes.Ntfs, false);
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
            await ExFatFormatter.FormatPartition(disk.Content, startSector * SectorSize, sectors * SectorSize,
                SectorSize, "TEST", clusterSize);
        }
    }

    protected static async Task<(long StartSector, long EndSector)> ReadPartition(
        TestCommandHelper testCommandHelper, string path, PartitionTableType tableType, int partitionNumber = 1)
    {
        using var media = await OpenReadableMedia(testCommandHelper, path);
        var disk = await MediaHelper.ResolveVirtualDisk(media);
        var partition = GetPartitionTable(disk, tableType).Partitions[partitionNumber - 1];
        return (partition.FirstSector, partition.LastSector);
    }

    protected static async Task<ExFatBootSector> ReadBootSector(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = await OpenReadableMedia(testCommandHelper, path);
        var stream = MediaHelper.GetStreamFromMedia(media);
        return (await ExFatBootSector.Read(stream, startSector * SectorSize, CancellationToken.None)).Value;
    }

    /// <summary>
    /// Read main and backup boot regions.
    /// </summary>
    protected static async Task<(byte[] Main, byte[] Backup)> ReadBootRegions(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = await OpenReadableMedia(testCommandHelper, path);
        var stream = MediaHelper.GetStreamFromMedia(media);
        var main = new byte[12 * SectorSize];
        var backup = new byte[12 * SectorSize];
        stream.Seek(startSector * SectorSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(main);
        await stream.ReadExactlyAsync(backup);
        return (main, backup);
    }

    /// <summary>
    /// Check file system with min size calculation, which reads all directories, file allocation table and
    /// allocation bitmap. Boot regions are checked to have valid boot checksums and be equal, and volume length is
    /// checked to match partition size.
    /// </summary>
    protected static async Task<long> CheckFileSystem(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        var (main, backup) = await ReadBootRegions(testCommandHelper, path, tableType, partitionNumber);
        AssertBootChecksum(main);
        AssertBootChecksum(backup);
        Assert.Equal(main, backup);

        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        var bootSector = ExFatBootSector.Parse(main).Value;
        var layout = bootSector.Layout;
        Assert.Equal((ulong)(endSector - startSector + 1), layout.VolumeLength);
        Assert.Equal((ulong)startSector, bootSector.PartitionOffset);
        Assert.Equal((layout.VolumeLength - layout.ClusterHeapOffset) / (ulong)layout.SectorsPerCluster,
            layout.ClusterCount);
        Assert.True((ulong)layout.FatLength * (ulong)SectorSize >= (layout.ClusterCount + 2UL) * 4);
        Assert.True(layout.FatOffset + layout.FatLength <= layout.ClusterHeapOffset);

        using var media = await OpenReadableMedia(testCommandHelper, path);
        var stream = MediaHelper.GetStreamFromMedia(media);
        var result = await ExFatResizer.GetMinSize(stream, startSector * SectorSize, CancellationToken.None);
        if (result.IsFaulted)
        {
            throw new IOException(result.Error.Message);
        }

        return result.Value;
    }

    private static void AssertBootChecksum(byte[] bootRegion)
    {
        var checksum = ExFatFormatter.CalculateBootChecksum(bootRegion, SectorSize);
        for (var offset = 11 * SectorSize; offset < 12 * SectorSize; offset += 4)
        {
            Assert.Equal(checksum, BinaryPrimitives.ReadUInt32LittleEndian(bootRegion.AsSpan(offset)));
        }
    }

    /// <summary>
    /// Set volume dirty flag in main boot region.
    /// </summary>
    protected static async Task SetVolumeDirty(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        using var media = await OpenWritableMedia(testCommandHelper, path);
        var stream = MediaHelper.GetStreamFromMedia(media);
        var bootSector = new byte[SectorSize];
        stream.Seek(startSector * SectorSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bootSector);
        bootSector[106] |= 0x2;
        stream.Seek(startSector * SectorSize, SeekOrigin.Begin);
        await stream.WriteAsync(bootSector);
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
            var fileSystemPath = ToFileSystemPath(name);
            var separatorIndex = fileSystemPath.LastIndexOf(Path.DirectorySeparatorChar);
            if (separatorIndex > 0)
            {
                fileSystem.CreateDirectory(fileSystemPath[..separatorIndex]);
            }

            using var stream = fileSystem.OpenFile(fileSystemPath, FileMode.Create, FileAccess.ReadWrite);
            stream.Write(data);
        });
    }

    protected static Task DeleteFile(TestCommandHelper testCommandHelper, string path, PartitionTableType tableType,
        string name, int partitionNumber = 1) =>
        UseFileSystem(testCommandHelper, path, tableType, partitionNumber, true,
            fileSystem => fileSystem.DeleteFile(ToFileSystemPath(name)));

    protected static async Task<byte[]> ReadFile(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, string name, int partitionNumber = 1)
    {
        byte[] data = null;
        await UseFileSystem(testCommandHelper, path, tableType, partitionNumber, false, fileSystem =>
        {
            using var stream = fileSystem.OpenFile(ToFileSystemPath(name), FileMode.Open, FileAccess.Read);
            using var memoryStream = new MemoryStream();
            stream.CopyTo(memoryStream);
            data = memoryStream.ToArray();
        });
        return data;
    }

    /// <summary>
    /// Read all files in file system including files in sub directories. File names use backslash separators.
    /// </summary>
    protected static async Task<Dictionary<string, byte[]>> ReadFiles(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType, int partitionNumber = 1)
    {
        var files = new Dictionary<string, byte[]>();
        await UseFileSystem(testCommandHelper, path, tableType, partitionNumber, false, fileSystem =>
        {
            foreach (var name in fileSystem.GetFiles("", "*", SearchOption.AllDirectories))
            {
                using var stream = fileSystem.OpenFile(name, FileMode.Open, FileAccess.Read);
                using var memoryStream = new MemoryStream();
                stream.CopyTo(memoryStream);
                files[name.Replace(Path.DirectorySeparatorChar, '\\')] = memoryStream.ToArray();
            }
        });
        return files;
    }

    /// <summary>
    /// Convert path with backslash separators to path used by DiscUtils exFAT file system, which splits paths with
    /// directory separator char of current operating system.
    /// </summary>
    private static string ToFileSystemPath(string name) => name.Replace('\\', Path.DirectorySeparatorChar);

    protected static async Task<long> ReadAvailableSpace(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        long availableSpace = 0;
        await UseFileSystem(testCommandHelper, path, tableType, partitionNumber, false,
            fileSystem => availableSpace = fileSystem.AvailableSpace);
        return availableSpace;
    }

    private static async Task UseFileSystem(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber, bool writable, Action<ExFatFileSystem> action)
    {
        using var media = writable
            ? await OpenWritableMedia(testCommandHelper, path)
            : await OpenReadableMedia(testCommandHelper, path);
        var disk = await MediaHelper.ResolveVirtualDisk(media);
        var partition = GetPartitionTable(disk, tableType).Partitions[partitionNumber - 1];
        using var partitionStream = partition.Open();
        using var fileSystem = new ExFatFileSystem(partitionStream);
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

    /// <summary>
    /// Write files after a filler file, which is deleted, so files are placed at end of file system.
    /// </summary>
    protected static async Task<(string Name, byte[] Data)[]> WriteFilesAtEnd(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType, int fillerSize)
    {
        await WriteFile(testCommandHelper, path, tableType, "filler.bin", new byte[fillerSize]);
        var files = await WriteFiles(testCommandHelper, path, tableType);
        await DeleteFile(testCommandHelper, path, tableType, "filler.bin");
        return files;
    }

    protected static async Task<(string Name, byte[] Data)[]> WriteFiles(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType)
    {
        var files = GetFileNames(12).Select((name, i) => (name, CreateFileData(50000 + i * 12345, i))).ToArray();
        foreach (var (name, data) in files)
        {
            await WriteFile(testCommandHelper, path, tableType, name, data);
        }

        return files;
    }

    protected static async Task AssertFiles(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, (string Name, byte[] Data)[] files)
    {
        await CheckFileSystem(testCommandHelper, path, tableType);
        foreach (var (name, data) in files)
        {
            Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, name));
        }
    }

    protected static Task AssertFiles(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, IDictionary<string, byte[]> files) =>
        AssertFiles(testCommandHelper, path, tableType, files.Select(x => (x.Key, x.Value)).ToArray());
}

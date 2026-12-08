using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Ntfs;
using DiscUtils.Partitions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.FileSystems.Ntfs;
using Hst.Imager.Core.Helpers;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

/// <summary>
/// Base for tests moving and resizing master boot record and guid partition table partitions with NTFS file system.
/// </summary>
public abstract class NtfsPartitionTestBase
{
    protected const int SectorSize = 512;

    /// <summary>
    /// Create disk with partitions formatted with NTFS file system. Partitions are defined by start sector and
    /// number of sectors.
    /// </summary>
    protected static async Task CreateDisk(TestCommandHelper testCommandHelper, string path, long diskSize,
        PartitionTableType tableType, params (long StartSector, long Sectors)[] partitions)
    {
        testCommandHelper.AddTestMedia(path, diskSize);

        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var disk = await MediaHelper.ResolveVirtualDisk(media);

        PartitionTable partitionTable;
        if (tableType == PartitionTableType.MasterBootRecord)
        {
            var biosPartitionTable = BiosPartitionTable.Initialize(disk);
            foreach (var (startSector, sectors) in partitions)
            {
                biosPartitionTable.CreatePrimaryBySector(startSector, startSector + sectors - 1,
                    BiosPartitionTypes.Ntfs, false);
            }

            partitionTable = biosPartitionTable;
        }
        else
        {
            var guidPartitionTable = GuidPartitionTable.Initialize(disk);
            foreach (var (startSector, sectors) in partitions)
            {
                guidPartitionTable.Create(startSector, startSector + sectors - 1,
                    GuidPartitionTypes.WindowsBasicData, 0, "Data");
            }

            partitionTable = guidPartitionTable;
        }

        for (var i = 0; i < partitions.Length; i++)
        {
            var (startSector, sectors) = partitions[i];
            using var partitionStream = partitionTable.Partitions[i].Open();
            using var fileSystem = NtfsFileSystem.Format(partitionStream, "TEST",
                Geometry.FromCapacity(sectors * SectorSize), startSector, sectors);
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

    /// <summary>
    /// Read boot sector and backup boot sector of NTFS file system in partition.
    /// </summary>
    protected static async Task<(byte[] BootSector, byte[] BackupBootSector)> ReadBootSectors(
        TestCommandHelper testCommandHelper, string path, PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var bootSector = new byte[SectorSize];
        stream.Seek(startSector * SectorSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bootSector);
        var totalSectors = BinaryPrimitives.ReadInt64LittleEndian(bootSector.AsSpan(0x28));
        var backupBootSector = new byte[SectorSize];
        stream.Seek((startSector + totalSectors) * SectorSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(backupBootSector);
        return (bootSector, backupBootSector);
    }

    /// <summary>
    /// Assert NTFS file system in partition: boot sector uses all sectors of partition except last, which has a
    /// backup boot sector equal to boot sector with hidden sectors equal to start sector of partition, file system
    /// is consistent according to DiscUtils checker and resizer check, and files are kept.
    /// </summary>
    protected static async Task AssertFileSystem(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, IDictionary<string, byte[]> files, int partitionNumber = 1)
    {
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        var (bootSector, backupBootSector) =
            await ReadBootSectors(testCommandHelper, path, tableType, partitionNumber);
        Assert.Equal(endSector - startSector, BinaryPrimitives.ReadInt64LittleEndian(bootSector.AsSpan(0x28)));
        Assert.Equal((uint)startSector, BinaryPrimitives.ReadUInt32LittleEndian(bootSector.AsSpan(0x1c)));
        Assert.Equal(bootSector, backupBootSector);

        await CheckFileSystem(testCommandHelper, path, tableType, partitionNumber);

        await UseFileSystem(testCommandHelper, path, tableType, partitionNumber, false, fileSystem =>
        {
            foreach (var (name, data) in files)
            {
                using var stream = fileSystem.OpenFile(name, FileMode.Open, FileAccess.Read);
                using var memoryStream = new MemoryStream();
                stream.CopyTo(memoryStream);
                Assert.True(data.AsSpan().SequenceEqual(memoryStream.ToArray()), $"File '{name}' is changed");
            }
        });
    }

    /// <summary>
    /// Check file system with DiscUtils checker and resizer check, which checks clusters used by attributes
    /// against cluster bitmap.
    /// </summary>
    protected static async Task CheckFileSystem(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using (var media = (await testCommandHelper.GetReadableFileMedia(path)).Value)
        {
            var stream = MediaHelper.GetStreamFromMedia(media);
            var checkResult = await NtfsResizer.Check(stream, startSector * SectorSize, CancellationToken.None);
            Assert.True(checkResult.IsSuccess, checkResult.Error?.Message);
        }

        using (var media = (await testCommandHelper.GetReadableFileMedia(path)).Value)
        {
            var disk = await MediaHelper.ResolveVirtualDisk(media);
            var partition = GetPartitionTable(disk, tableType).Partitions[partitionNumber - 1];
            using var partitionStream = partition.Open();
            var report = new StringWriter();
            var isValid = new NtfsFileSystemChecker(partitionStream).Check(report, ReportLevels.Errors);
            Assert.True(isValid, report.ToString());
        }
    }

    protected static async Task<long> GetMinSize(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var result = await NtfsResizer.GetMinSize(stream, startSector * SectorSize, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    /// <summary>
    /// Get number of clusters relocated by resizing NTFS file system in partition to new size with a dry run.
    /// </summary>
    protected static async Task<long> GetClustersRelocated(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long newSize, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var result = await NtfsResizer.Resize(stream, startSector * SectorSize, newSize, true, null,
            CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value.ClustersRelocated;
    }

    /// <summary>
    /// Get last cluster used by $MFT data of NTFS file system in partition.
    /// </summary>
    protected static async Task<long> GetMftLastCluster(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var volume = (await NtfsVolume.Open(stream, startSector * SectorSize, CancellationToken.None)).Value;
        return volume.MftRuns.Where(x => !x.IsSparse).Max(x => x.Lcn.Value + x.Length - 1);
    }

    /// <summary>
    /// Read MFT record of NTFS file system in partition.
    /// </summary>
    protected static async Task<NtfsFileRecord> ReadRecord(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long recordNumber, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var volume = (await NtfsVolume.Open(stream, startSector * SectorSize, CancellationToken.None)).Value;
        var result = await volume.ReadRecord(recordNumber, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    /// <summary>
    /// Read all files in file system.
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
                files[name] = memoryStream.ToArray();
            }
        });
        return files;
    }

    protected static byte[] CreateFileData(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>
    /// Write files to file system. Files are written in chunks one file at a time in turn, when fragmented, so their
    /// clusters are interleaved.
    /// </summary>
    protected static Task WriteFiles(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, IDictionary<string, byte[]> files, bool fragmented = false,
        int partitionNumber = 1) =>
        UseFileSystem(testCommandHelper, path, tableType, partitionNumber, true, fileSystem =>
        {
            foreach (var name in files.Keys)
            {
                var separatorIndex = name.LastIndexOf('\\');
                if (separatorIndex > 0)
                {
                    fileSystem.CreateDirectory(name[..separatorIndex]);
                }
            }

            if (!fragmented)
            {
                foreach (var (name, data) in files)
                {
                    using var stream = fileSystem.OpenFile(name, FileMode.Create, FileAccess.ReadWrite);
                    stream.Write(data);
                }

                return;
            }

            const int chunkSize = 16 * 1024;
            var streams = files.ToDictionary(x => x.Key,
                x => fileSystem.OpenFile(x.Key, FileMode.Create, FileAccess.ReadWrite));
            try
            {
                for (var position = 0; position < files.Values.Max(x => x.Length); position += chunkSize)
                {
                    foreach (var (name, data) in files.Where(x => x.Value.Length > position))
                    {
                        streams[name].Write(data, position, Math.Min(chunkSize, data.Length - position));
                        streams[name].Flush();
                    }
                }
            }
            finally
            {
                foreach (var stream in streams.Values)
                {
                    stream.Dispose();
                }
            }
        });

    protected static Task DeleteFiles(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, IEnumerable<string> names, int partitionNumber = 1) =>
        UseFileSystem(testCommandHelper, path, tableType, partitionNumber, true, fileSystem =>
        {
            foreach (var name in names)
            {
                fileSystem.DeleteFile(name);
            }
        });

    /// <summary>
    /// Write files filling file system and delete first half of them, so remaining files are at end of file system.
    /// </summary>
    protected static async Task<Dictionary<string, byte[]>> WriteFilesAtEnd(TestCommandHelper testCommandHelper,
        string path, PartitionTableType tableType, int totalSize, int fileSize = 1024 * 1024)
    {
        var files = Enumerable.Range(1, totalSize / fileSize)
            .ToDictionary(i => $"file{i}.bin", i => CreateFileData(fileSize, i));
        await WriteFiles(testCommandHelper, path, tableType, files);
        var deleted = files.Keys.Take(files.Count / 2).ToList();
        await DeleteFiles(testCommandHelper, path, tableType, deleted);
        foreach (var name in deleted)
        {
            files.Remove(name);
        }

        return files;
    }

    protected static async Task<long> ReadAvailableSpace(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber = 1)
    {
        long availableSpace = 0;
        await UseFileSystem(testCommandHelper, path, tableType, partitionNumber, false,
            fileSystem => availableSpace = fileSystem.AvailableSpace);
        return availableSpace;
    }

    /// <summary>
    /// Update MFT record of NTFS file system in partition.
    /// </summary>
    protected static async Task UpdateRecord(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, long recordNumber, Action<NtfsFileRecord> update, int partitionNumber = 1)
    {
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType, partitionNumber);
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var volume = (await NtfsVolume.Open(stream, startSector * SectorSize, CancellationToken.None)).Value;
        var record = (await volume.ReadRecord(recordNumber, CancellationToken.None)).Value;
        update(record);
        await volume.WriteRecord(record);
        await stream.FlushAsync();
    }

    protected static async Task UseFileSystem(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType, int partitionNumber, bool writable, Action<NtfsFileSystem> action)
    {
        using var media = writable
            ? (await testCommandHelper.GetWritableFileMedia(path)).Value
            : (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var disk = await MediaHelper.ResolveVirtualDisk(media);
        var partition = GetPartitionTable(disk, tableType).Partitions[partitionNumber - 1];
        using var partitionStream = partition.Open();
        using var fileSystem = new NtfsFileSystem(partitionStream);
        action(fileSystem);
    }

    private static PartitionTable GetPartitionTable(VirtualDisk disk, PartitionTableType tableType) =>
        tableType == PartitionTableType.MasterBootRecord
            ? new BiosPartitionTable(disk)
            : new GuidPartitionTable(disk);
}

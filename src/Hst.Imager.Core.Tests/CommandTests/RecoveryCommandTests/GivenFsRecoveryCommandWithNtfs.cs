using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils.Ntfs;
using Hst.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Hst.Imager.Core.FileSystems.Ntfs;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;
using Hst.Imager.Core.Tests.FileSystemTests.Ntfs;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RecoveryCommandTests;

public class GivenFsRecoveryCommandWithNtfs : NtfsPartitionTestBase, IDisposable
{
    private const long DiskSize = 80 * 1024 * 1024;
    private const long PartitionStartSector = 2048;
    private const long PartitionSectors = 64 * 1024 * 1024 / SectorSize;
    private const long PartitionOffset = PartitionStartSector * SectorSize;

    /// <summary>
    /// Number of files created by DiscUtils format: System Volume Information\MountPointManagerRemoteDatabase.
    /// </summary>
    private const int SystemFiles = 1;

    private readonly string _logPath = $"recovery_{Guid.NewGuid()}.log";
    private readonly List<string> _paths = [];

    private static readonly Dictionary<string, byte[]> Files = new()
    {
        { "file1.bin", CreateFileData(5000, 1) },
        { "file2.bin", CreateFileData(120000, 2) },
        { "small.txt", CreateFileData(100, 3) },
        { "Directory with long name\\Long file name.bin", CreateFileData(3000, 4) }
    };

    public void Dispose()
    {
        foreach (var path in _paths.Append(_logPath))
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ScanningValidFileSystem_Then_FileSystemIsValid(PartitionTableType tableType)
    {
        // arrange - create disk with ntfs partition and files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);

        // act - scan file system
        var (result, report) = await Scan(testCommandHelper, GetPartitionPath(diskPath, tableType));

        // assert - file system is valid, directories and files are found and nothing is written. directories and
        // files include system volume information created by DiscUtils
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.Equal(0, report.IssuesFound);
        Assert.Equal("NTFS", report.TargetType);
        Assert.Equal(2, report.DirectoriesFound);
        Assert.Equal(Files.Count + SystemFiles, report.FilesFound);
        Assert.False(report.Written);
    }

    [Fact]
    public async Task When_RepairingValidFileSystem_Then_NothingIsWritten()
    {
        // arrange - create disk with ntfs partition and files
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);

        // act - repair file system
        var (result, report) = await Repair(testCommandHelper, GetPartitionPath(diskPath, tableType));

        // assert - file system is valid, nothing is written and volume isn't marked dirty
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.False(report.Written);
        Assert.False(await IsVolumeDirty(testCommandHelper, diskPath, tableType));
    }

    [Fact]
    public async Task When_ScanningUnsupportedFileSystem_Then_ErrorIsReturned()
    {
        // arrange - create disk with ntfs partition and destroy boot sector and backup boot sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var (_, endSector) = await ReadPartition(testCommandHelper, diskPath, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset, new byte[SectorSize]);
        await WriteRaw(testCommandHelper, diskPath, endSector * SectorSize, new byte[SectorSize]);

        // act - scan file system
        var (result, _) = await Scan(testCommandHelper, GetPartitionPath(diskPath, tableType));

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains("is not supported", result.Error.Message);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_BootSectorIsDamaged_Then_ScanReportsErrorAndRepairRestoresBootSector(
        PartitionTableType tableType)
    {
        // arrange - create disk with ntfs partition and files and damage boot sector
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset, new byte[SectorSize]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (scanResult, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan reports damaged boot sector and repair restores it
        Assert.True(scanResult.IsSuccess, scanResult.Error?.Message);
        Assert.False(scanReport.IsValid);
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("BootSector:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        Assert.True(repairReport.Written);

        // assert - boot sector is equal to backup boot sector, files are intact and file system is valid
        var (bootSector, backupBootSector) = await ReadBootSectors(testCommandHelper, diskPath, tableType);
        Assert.Equal(backupBootSector, bootSector);
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_RepairWritesChanges_Then_LogFileIsResetAndVolumeIsMarkedDirty()
    {
        // arrange - create disk with ntfs partition and files and damage backup boot sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var (_, endSector) = await ReadPartition(testCommandHelper, diskPath, tableType);
        await WriteRaw(testCommandHelper, diskPath, endSector * SectorSize, new byte[SectorSize]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan, repair and scan file system again
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);
        var (_, rescanReport) = await Scan(testCommandHelper, partitionPath);

        // assert - backup boot sector is reported and repaired
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("BackupBootSector:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        Assert.True(repairReport.Written);

        // assert - log file is reset, volume is marked dirty and rescan reports dirty volume as information
        Assert.True(await IsVolumeDirty(testCommandHelper, diskPath, tableType));
        Assert.All(await ReadLogFile(testCommandHelper, diskPath, tableType), x => Assert.Equal(0xff, x));
        Assert.True(rescanReport.IsValid, string.Join(", ", rescanReport.Issues));
        Assert.Equal(0, rescanReport.IssuesFound);
        Assert.Contains(rescanReport.Issues,
            x => x.Level == RecoveryIssueLevel.Info && x.Message.StartsWith("VolumeDirty:"));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_MftMirrorRecordIsDifferent_Then_RepairWritesMftRecordToMirror()
    {
        // arrange - create disk with ntfs partition and files and change log sequence number of mirror record 2
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await UseVolume(testCommandHelper, diskPath, true, async volume =>
        {
            var bytes = await volume.ReadMirrorRecordBytes(NtfsSystemFile.LogFile, CancellationToken.None);
            bytes[0x08] ^= 0xff;
            await volume.WriteRecordBytes(NtfsSystemFile.LogFile, bytes, true);
        });
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - mft mirror is reported and repaired
        Assert.False(scanReport.IsValid);
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("MftMirror:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_MftRecordIsDamaged_Then_RepairRestoresRecordFromMftMirror()
    {
        // arrange - create disk with ntfs partition and files and damage update sequence number at end of first
        // sector of mft record 0
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        long mftOffset = 0;
        await UseVolume(testCommandHelper, diskPath, false,
            volume => Task.FromResult(mftOffset = volume.GetClusterOffset(volume.BootSector.MftLcn)));
        await WriteRaw(testCommandHelper, diskPath, mftOffset + 510, [0xde, 0xad]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan, salvage and repair file system
        var (scanResult, scanReport) = await Scan(testCommandHelper, partitionPath);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");
        var (salvageResult, _) = await Salvage(testCommandHelper, partitionPath, outputPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - damaged mft record is reported, files are salvaged using mft mirror and repair restores record
        Assert.True(scanResult.IsSuccess, scanResult.Error?.Message);
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("MftMirror:") && x.Block == 0);
        Assert.True(salvageResult.IsSuccess, salvageResult.Error?.Message);
        AssertSalvagedFiles(outputPath, Files);
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_ClustersInUseAreMarkedFree_Then_RepairMarksClustersInUse()
    {
        // arrange - create disk with ntfs partition and files and mark clusters of file free in cluster bitmap
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var runs = await GetDataRuns(testCommandHelper, diskPath, tableType, "file2.bin");
        await ModifyClusterBitmap(testCommandHelper, diskPath, bitmap =>
        {
            foreach (var run in runs)
            {
                bitmap.Set(run.Lcn.Value, run.Length, false);
            }
        });
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - clusters marked free are reported as error and repaired
        Assert.False(scanReport.IsValid);
        Assert.Contains(scanReport.Issues,
            x => x.Level == RecoveryIssueLevel.Error && x.Message.StartsWith("ClusterBitmap:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_FreeClustersAreMarkedInUse_Then_ScanReportsWarningAndRepairMarksClustersFree()
    {
        // arrange - create disk with ntfs partition and files and mark free clusters in use in cluster bitmap
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        long freeCluster = 0;
        await ModifyClusterBitmap(testCommandHelper, diskPath, bitmap =>
        {
            freeCluster = bitmap.EnumerateFreeExtents(bitmap.Length).First(x => x.Length >= 10).Start;
            bitmap.Set(freeCluster, 10, true);
        });
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);
        var (_, rescanReport) = await Scan(testCommandHelper, partitionPath);

        // assert - free clusters marked in use are reported as warning and repaired
        Assert.True(scanReport.IsValid, string.Join(", ", scanReport.Issues));
        Assert.Contains(scanReport.Issues, x => x.Level == RecoveryIssueLevel.Warning &&
                                                x.Message.StartsWith("ClusterBitmap:") && x.Block == freeCluster);
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.Contains(repairReport.Issues, x => x.Message.StartsWith("ClusterBitmap:") && x.Fixed);
        Assert.Equal(0, rescanReport.IssuesFound);
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_MftRecordInUseIsMarkedFreeInMftBitmap_Then_RepairMarksRecordInUse()
    {
        // arrange - create disk with ntfs partition and files and clear bit of file record in mft bitmap
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var recordNumber = await GetRecordNumber(testCommandHelper, diskPath, tableType, "file1.bin");
        await ModifyMftBitmap(testCommandHelper, diskPath, bitmap => bitmap.Set(recordNumber, false));
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - mft bitmap is reported and repaired
        Assert.False(scanReport.IsValid);
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("MftBitmap:") && x.Block == recordNumber);
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_IndexEntryReferencesFreeRecord_Then_ErrorIsReportedAndIndexIsNotChanged()
    {
        // arrange - create disk with ntfs partition and files and mark record of file free, which is still listed
        // in root directory index
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var recordNumber = await GetRecordNumber(testCommandHelper, diskPath, tableType, "file1.bin");
        await UpdateRecord(testCommandHelper, diskPath, tableType, recordNumber, record =>
            BinaryPrimitives.WriteUInt16LittleEndian(record.Bytes.AsSpan(0x16),
                (ushort)(record.Flags & ~NtfsFileRecord.FlagInUse)));
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan, repair and scan file system again
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);
        var (_, rescanReport) = await Scan(testCommandHelper, partitionPath);

        // assert - dangling index entry is reported, not repaired and still found after repair
        Assert.False(scanReport.IsValid);
        Assert.Contains(scanReport.Issues,
            x => x.Message.StartsWith("DanglingIndexEntry:") && x.Path == "/file1.bin");
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.False(repairReport.IsValid);
        Assert.Contains(repairReport.Issues, x => x.Message.StartsWith("DanglingIndexEntry:") && !x.Fixed);
        Assert.Contains(rescanReport.Issues, x => x.Message.StartsWith("DanglingIndexEntry:"));
    }

    [Fact]
    public async Task When_IndexBlockIsDamaged_Then_ScanReportsErrorAndSalvageFindsAllFiles()
    {
        // arrange - create disk with ntfs partition and directory with many files, which uses index blocks, and
        // overwrite first index block of directory
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var files = Enumerable.Range(1, 40).ToDictionary(i => $"many\\file{i:D2}.bin", i => CreateFileData(1000, i));
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType, files);
        var directoryNumber = await GetRecordNumber(testCommandHelper, diskPath, tableType, "many");
        var directory = await ReadRecord(testCommandHelper, diskPath, tableType, directoryNumber);
        var allocation = directory.GetAttribute(NtfsAttributeType.IndexAllocation, "$I30");
        Assert.NotNull(allocation);
        long indexBlockOffset = 0;
        await UseVolume(testCommandHelper, diskPath, false,
            volume => Task.FromResult(indexBlockOffset = volume.GetClusterOffset(allocation.Runs[0].Lcn.Value)));
        await WriteRaw(testCommandHelper, diskPath, indexBlockOffset, new byte[4096]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and salvage file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");
        var (salvageResult, salvageReport) = await Salvage(testCommandHelper, partitionPath, outputPath);

        // assert - damaged index block is reported and all files are salvaged from mft records
        Assert.False(scanReport.IsValid);
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("Index:") && x.Path == "/many");
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("OrphanRecord:"));
        Assert.True(salvageResult.IsSuccess, salvageResult.Error?.Message);
        Assert.Equal(Files.Count + files.Count + SystemFiles, salvageReport.Salvage.Files);
        AssertSalvagedFiles(outputPath, Files.Concat(files));
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_SalvagingFileSystem_Then_DirectoriesAndFilesAreSalvaged(PartitionTableType tableType)
    {
        // arrange - create disk with ntfs partition and fragmented files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var fragmentedFiles = new Dictionary<string, byte[]>
        {
            { "fragmented\\file1.bin", CreateFileData(200000, 10) },
            { "fragmented\\file2.bin", CreateFileData(150000, 11) }
        };
        await WriteFiles(testCommandHelper, diskPath, tableType, fragmentedFiles, true);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - directories and files are salvaged and no lost directory is created
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.Salvage.RootBlockFound);
        Assert.Equal(Files.Count + fragmentedFiles.Count + SystemFiles, report.Salvage.Files);
        Assert.Equal(0, report.Salvage.PartialFiles);
        Assert.Equal(0, report.Salvage.Errors);
        AssertSalvagedFiles(outputPath, Files.Concat(fragmentedFiles));
        Assert.False(Directory.Exists(Path.Combine(outputPath, "Lost+Found")));
    }

    [Fact]
    public async Task When_SalvagingFileSystemWithCompressedFile_Then_FileIsDecompressed()
    {
        // arrange - create disk with ntfs partition and file with 3 compression units, which is changed to a
        // compressed file with first unit compressed, second unit sparse and last unit stored uncompressed
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        const int unitSize = 16 * 4096;
        var text = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(1, 20000).Select(i => $"line {i % 100} ")))
            .Take(unitSize);
        var data = text.Concat(new byte[unitSize]).Concat(CreateFileData(unitSize - 1000, 5)).ToArray();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType,
            new Dictionary<string, byte[]> { { "compressed.bin", data } });
        var recordNumber = await GetRecordNumber(testCommandHelper, diskPath, tableType, "compressed.bin");
        await CompressFile(testCommandHelper, diskPath, tableType, recordNumber, data, unitSize);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - file is salvaged decompressed
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(0, report.Salvage.Errors);
        Assert.Equal(0, report.Salvage.PartialFiles);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(outputPath, "compressed.bin")));
    }

    [Fact]
    public async Task When_SalvagingFileSystemWithDamagedBootSector_Then_BackupBootSectorIsUsed()
    {
        // arrange - create disk with ntfs partition and files and damage boot sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.GuidPartitionTable;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset, new byte[SectorSize]);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - directories and files are salvaged
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.Salvage.RootBlockFound);
        Assert.Equal(Files.Count + SystemFiles, report.Salvage.Files);
        AssertSalvagedFiles(outputPath, Files);
    }

    [Fact]
    public async Task When_ParentDirectoryIsMissing_Then_ScanReportsErrorAndSalvageWritesFileToLostDirectory()
    {
        // arrange - create disk with ntfs partition and files and change parent of file to a record not in use
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var recordNumber = await GetRecordNumber(testCommandHelper, diskPath, tableType, "file1.bin");
        await UpdateRecord(testCommandHelper, diskPath, tableType, recordNumber, record =>
        {
            foreach (var attribute in record.Attributes.Where(x => x.Type == NtfsAttributeType.FileName))
            {
                BinaryPrimitives.WriteUInt64LittleEndian(
                    record.Bytes.AsSpan(attribute.Offset + attribute.ValueOffset), 1000);
            }
        });
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and salvage file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");
        var (salvageResult, salvageReport) = await Salvage(testCommandHelper, partitionPath, outputPath);

        // assert - parent reference is reported and file is salvaged to lost directory
        Assert.False(scanReport.IsValid);
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("ParentReference:") && x.Block == recordNumber);
        Assert.True(salvageResult.IsSuccess, salvageResult.Error?.Message);
        Assert.Equal(Files.Count + SystemFiles, salvageReport.Salvage.Files);
        Assert.Equal(Files["file1.bin"],
            await File.ReadAllBytesAsync(Path.Combine(outputPath, "Lost+Found", "file1.bin")));
        Assert.False(File.Exists(Path.Combine(outputPath, "file1.bin")));
    }

    [Fact]
    public async Task When_ScanningAndSalvagingWindowsFormattedFileSystem_Then_FileSystemIsValid()
    {
        // arrange - windows formatted ntfs vhd with 100 files in directories
        var diskPath = AddCleanupPath($"{Guid.NewGuid()}.vhd");
        using (var zipArchive = ZipFile.OpenRead(Path.Combine("TestData", "mbr",
                   "1gb-mbr-ntfs-windows-formatted-with-data.zip")))
        {
            zipArchive.Entries.Single().ExtractToFile(diskPath);
        }

        using var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and salvage file system
        var (scanResult, scanReport) = await Scan(testCommandHelper, partitionPath);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");
        var (salvageResult, salvageReport) = await Salvage(testCommandHelper, partitionPath, outputPath);

        // assert - file system is valid and all files are salvaged including files in system volume information
        Assert.True(scanResult.IsSuccess, scanResult.Error?.Message);
        Assert.True(scanReport.IsValid, string.Join(", ", scanReport.Issues));
        Assert.Equal(0, scanReport.IssuesFound);
        Assert.Equal(salvageReport.Salvage.Files, scanReport.FilesFound);
        Assert.Equal(files.Count + 2, salvageReport.Salvage.Files);
        Assert.True(salvageResult.IsSuccess, salvageResult.Error?.Message);
        Assert.Equal(0, salvageReport.Salvage.Errors);
        AssertSalvagedFiles(outputPath, files);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, "MBR")]
    [InlineData(PartitionTableType.GuidPartitionTable, "GPT")]
    public async Task When_FullScanningDiskWithNtfsPartition_Then_FileSystemIsScanned(
        PartitionTableType tableType, string name)
    {
        // arrange - create disk with ntfs partition and files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);

        // act - full scan of disk
        var command = new FullScanCommand(new NullLogger<FullScanCommand>(), testCommandHelper, [], diskPath,
            _logPath);
        var (result, report) = await Execute(command);

        // assert - ntfs file system is scanned and valid
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Contains(report.Stats, x => x.Key == $"{name} partition #1 file system" && x.Value == "NTFS");
        Assert.Contains(report.Stats, x => x.Key == $"{name} partition #1 result" && x.Value == "Valid");
    }

    [Fact]
    public async Task When_FullRepairingDiskWithDamagedNtfsPartition_Then_FileSystemIsRepaired()
    {
        // arrange - create disk with ntfs partition and files and damage boot sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset, new byte[SectorSize]);

        // act - full repair of disk
        var command = new FullRepairCommand(new NullLogger<FullRepairCommand>(), testCommandHelper, [], diskPath,
            _logPath);
        var (result, report) = await Execute(command);

        // assert - ntfs file system is repaired
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Contains(report.Stats, x => x.Key == "MBR partition #1 result" && x.Value == "Repaired");
        Assert.Contains(report.Issues, x => x.Message.StartsWith("MBR partition #1: BootSector:") && x.Fixed);
        await AssertValid(testCommandHelper, GetPartitionPath(diskPath, tableType), diskPath, tableType);
    }

    private string AddCleanupPath(string path)
    {
        _paths.Add(path);
        return path;
    }

    private static string GetPartitionPath(string diskPath, PartitionTableType tableType) =>
        Path.Combine(diskPath, tableType == PartitionTableType.MasterBootRecord ? "mbr" : "gpt", "1");

    /// <summary>
    /// Create disk with ntfs partition with files, by default files in root directory and a directory with long
    /// name.
    /// </summary>
    private static async Task<string> CreateDiskWithFiles(TestCommandHelper testCommandHelper,
        PartitionTableType tableType, IDictionary<string, byte[]> extraFiles = null)
    {
        var diskPath = $"ntfs_{Guid.NewGuid()}.img";
        await CreateDisk(testCommandHelper, diskPath, DiskSize, tableType, (PartitionStartSector, PartitionSectors));
        await WriteFiles(testCommandHelper, diskPath, tableType, Files);
        if (extraFiles != null)
        {
            await WriteFiles(testCommandHelper, diskPath, tableType, extraFiles);
        }

        return diskPath;
    }

    private static void AssertSalvagedFiles(string outputPath, IEnumerable<KeyValuePair<string, byte[]>> files)
    {
        foreach (var (name, data) in files)
        {
            var path = Path.Combine(new[] { outputPath }.Concat(name.Split('\\')).ToArray());
            Assert.True(File.Exists(path), $"File '{name}' isn't salvaged");
            Assert.True(data.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"File '{name}' is changed");
        }
    }

    /// <summary>
    /// Assert file system is valid scanning it again and checking it with DiscUtils checker and resizer check. Dirty
    /// flag set by repair is cleared before resizer check, which requires a clean volume.
    /// </summary>
    private async Task AssertValid(TestCommandHelper testCommandHelper, string partitionPath, string diskPath,
        PartitionTableType tableType)
    {
        var (result, report) = await Scan(testCommandHelper, partitionPath);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.Equal(0, report.IssuesFound);

        await UpdateRecord(testCommandHelper, diskPath, tableType, NtfsSystemFile.Volume, record =>
        {
            var information = record.GetAttribute(NtfsAttributeType.VolumeInformation);
            var flagsOffset = information.Offset + information.ValueOffset + 0x0a;
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(record.Bytes.AsSpan(flagsOffset));
            BinaryPrimitives.WriteUInt16LittleEndian(record.Bytes.AsSpan(flagsOffset), (ushort)(flags & ~1));
        });
        await CheckFileSystem(testCommandHelper, diskPath, tableType);

        await UseFileSystem(testCommandHelper, diskPath, tableType, 1, false, fileSystem =>
        {
            foreach (var (name, data) in Files)
            {
                using var stream = fileSystem.OpenFile(name, FileMode.Open, FileAccess.Read);
                using var memoryStream = new MemoryStream();
                stream.CopyTo(memoryStream);
                Assert.True(data.AsSpan().SequenceEqual(memoryStream.ToArray()), $"File '{name}' is changed");
            }
        });
    }

    private static async Task<bool> IsVolumeDirty(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType)
    {
        var record = await ReadRecord(testCommandHelper, diskPath, tableType, NtfsSystemFile.Volume);
        var information = record.GetAttribute(NtfsAttributeType.VolumeInformation);
        return (record.GetResidentValue(information)[0x0a] & 1) != 0;
    }

    private static async Task<byte[]> ReadLogFile(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType)
    {
        var record = await ReadRecord(testCommandHelper, diskPath, tableType, NtfsSystemFile.LogFile);
        var data = record.GetAttribute(NtfsAttributeType.Data);
        var bytes = new byte[data.DataSize];
        await UseVolume(testCommandHelper, diskPath, false,
            volume => volume.ReadData(data.Runs, 0, bytes, 0, bytes.Length, CancellationToken.None));
        return bytes;
    }

    private static async Task<long> GetRecordNumber(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType, string name)
    {
        long fileId = 0;
        await UseFileSystem(testCommandHelper, diskPath, tableType, 1, false,
            fileSystem => fileId = fileSystem.GetFileId(name));
        return fileId & 0xffffffffffff;
    }

    private static async Task<IReadOnlyList<NtfsRun>> GetDataRuns(TestCommandHelper testCommandHelper,
        string diskPath, PartitionTableType tableType, string name)
    {
        var recordNumber = await GetRecordNumber(testCommandHelper, diskPath, tableType, name);
        var record = await ReadRecord(testCommandHelper, diskPath, tableType, recordNumber);
        return record.GetAttribute(NtfsAttributeType.Data).Runs.Where(x => !x.IsSparse).ToList();
    }

    /// <summary>
    /// Change file to a compressed file with compression units of 16 clusters. First unit is compressed with test
    /// compressor and stored in first clusters of unit, second unit must be zeros and is made sparse and remaining
    /// units are stored uncompressed. Attribute header isn't extended with compressed size, which isn't used by
    /// salvage.
    /// </summary>
    private static Task CompressFile(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType, long recordNumber, byte[] data, int unitSize) =>
        UseVolume(testCommandHelper, diskPath, true, async volume =>
        {
            var record = (await volume.ReadRecord(recordNumber, CancellationToken.None)).Value;
            var attribute = record.GetAttribute(NtfsAttributeType.Data);
            var originalRuns = attribute.Runs;
            var unitClusters = unitSize / volume.ClusterSize;
            Assert.All(data.Skip(unitSize).Take(unitSize), x => Assert.Equal(0, x));

            var compressed = Lznt1TestCompressor.Compress(data.Take(unitSize).ToArray());
            var compressedClusters = (compressed.Length + volume.ClusterSize - 1) / volume.ClusterSize;
            Assert.True(compressedClusters < unitClusters);
            var padded = new byte[compressedClusters * volume.ClusterSize];
            compressed.CopyTo(padded, 0);
            await volume.WriteData(originalRuns, 0, padded, 0, padded.Length);

            var clusters = originalRuns[^1].NextVcn;
            var runs = new List<NtfsRun>();
            for (long vcn = 0; vcn < clusters; vcn++)
            {
                var allocated = vcn < unitClusters ? vcn < compressedClusters : vcn >= 2 * unitClusters;
                var run = originalRuns.First(x => vcn >= x.Vcn && vcn < x.NextVcn);
                runs.Add(new NtfsRun(vcn, 1, allocated ? run.Lcn + (vcn - run.Vcn) : null));
            }

            Assert.True(record.ReplaceRuns(attribute.Id, runs).IsSuccess);
            attribute = record.GetAttribute(NtfsAttributeType.Data);
            BinaryPrimitives.WriteUInt16LittleEndian(record.Bytes.AsSpan(attribute.Offset + 0x0c),
                (ushort)(attribute.Flags | NtfsAttribute.FlagCompressed));
            BinaryPrimitives.WriteUInt16LittleEndian(record.Bytes.AsSpan(attribute.Offset + 0x22), 4);
            await volume.WriteRecord(record);
        });

    private static Task ModifyClusterBitmap(TestCommandHelper testCommandHelper, string diskPath,
        Action<NtfsClusterBitmap> modify) =>
        UseVolume(testCommandHelper, diskPath, true, async volume =>
        {
            var (record, bitmap) = (await volume.ReadBitmap(CancellationToken.None)).Value;
            modify(bitmap);
            await volume.WriteData(record.GetAttribute(NtfsAttributeType.Data).Runs, 0, bitmap.Bytes, 0,
                bitmap.Bytes.Length);
        });

    private static Task ModifyMftBitmap(TestCommandHelper testCommandHelper, string diskPath,
        Action<NtfsClusterBitmap> modify) =>
        UseVolume(testCommandHelper, diskPath, true, async volume =>
        {
            var record = (await volume.ReadRecord(NtfsSystemFile.Mft, CancellationToken.None)).Value;
            var attribute = record.GetAttribute(NtfsAttributeType.Bitmap);
            if (attribute.IsNonResident)
            {
                var bytes = new byte[attribute.DataSize];
                await volume.ReadData(attribute.Runs, 0, bytes, 0, bytes.Length, CancellationToken.None);
                modify(new NtfsClusterBitmap(bytes));
                await volume.WriteData(attribute.Runs, 0, bytes, 0, bytes.Length);
                return;
            }

            var value = record.GetResidentValue(attribute).ToArray();
            modify(new NtfsClusterBitmap(value));
            value.CopyTo(record.Bytes, attribute.Offset + attribute.ValueOffset);
            await volume.WriteRecord(record);
        });

    private static async Task UseVolume(TestCommandHelper testCommandHelper, string diskPath, bool writable,
        Func<NtfsVolume, Task> action)
    {
        using var media = writable
            ? (await testCommandHelper.GetWritableFileMedia(diskPath)).Value
            : (await testCommandHelper.GetReadableFileMedia(diskPath)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var volume = (await NtfsVolume.Open(stream, PartitionOffset, CancellationToken.None)).Value;
        await action(volume);
        if (writable)
        {
            await stream.FlushAsync();
        }
    }

    private static async Task WriteRaw(TestCommandHelper testCommandHelper, string diskPath, long offset,
        byte[] data) =>
        await TestHelper.WriteData(testCommandHelper, diskPath, offset, data);

    private async Task<(Result Result, RecoveryReport Report)> Scan(TestCommandHelper testCommandHelper,
        string path) =>
        await Execute(new FsScanCommand(new NullLogger<FsScanCommand>(), testCommandHelper, [], path, _logPath));

    private async Task<(Result Result, RecoveryReport Report)> Repair(TestCommandHelper testCommandHelper,
        string path) =>
        await Execute(new FsRepairCommand(new NullLogger<FsRepairCommand>(), testCommandHelper, [], path,
            _logPath));

    private async Task<(Result Result, RecoveryReport Report)> Salvage(TestCommandHelper testCommandHelper,
        string path, string outputPath) =>
        await Execute(new FsSalvageCommand(new NullLogger<FsSalvageCommand>(), testCommandHelper, [], path,
            outputPath, logPath: _logPath));

    private static async Task<(Result Result, RecoveryReport Report)> Execute(IRecoveryCommand command)
    {
        RecoveryReport report = null;
        command.RecoveryReportRead += (_, args) => report = args.Report;
        var result = await ((CommandBase)command).Execute(CancellationToken.None);
        return (result, report);
    }
}

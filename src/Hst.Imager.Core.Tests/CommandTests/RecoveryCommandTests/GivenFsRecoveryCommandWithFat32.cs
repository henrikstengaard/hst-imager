using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Hst.Imager.Core.FileSystems.Fat32;
using Hst.Imager.Core.FileSystems.Fat32.Doctor;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RecoveryCommandTests;

public class GivenFsRecoveryCommandWithFat32 : Fat32PartitionTestBase, IDisposable
{
    private const long DiskSize = 80 * 1024 * 1024;
    private const long PartitionStartSector = 2048;
    private const long PartitionSectors = 64 * 1024 * 1024 / SectorSize;
    private const int ClusterSize = 512;

    private readonly string _logPath = $"recovery_{Guid.NewGuid()}.log";
    private readonly List<string> _paths = [];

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
        // arrange - create disk with fat32 partition and files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);

        // act - scan file system
        var (result, report) = await Scan(testCommandHelper, GetPartitionPath(diskPath, tableType));

        // assert - file system is valid, directories and files are found and nothing is written
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.Equal(0, report.IssuesFound);
        Assert.Equal("FAT32", report.TargetType);
        Assert.Equal(1, report.DirectoriesFound);
        Assert.Equal(3, report.FilesFound);
        Assert.False(report.Written);
    }

    [Fact]
    public async Task When_RepairingValidFileSystem_Then_NothingIsWritten()
    {
        // arrange - create disk with fat32 partition and files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, PartitionTableType.MasterBootRecord);

        // act - repair file system
        var (result, report) = await Repair(testCommandHelper,
            GetPartitionPath(diskPath, PartitionTableType.MasterBootRecord));

        // assert - file system is valid and nothing is written
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.False(report.Written);
    }

    [Fact]
    public async Task When_ScanningUnsupportedFileSystem_Then_ErrorIsReturned()
    {
        // arrange - create disk with partition without file system
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, PartitionTableType.MasterBootRecord);
        await WriteRaw(testCommandHelper, diskPath, PartitionStartSector * SectorSize, new byte[SectorSize]);
        await WriteRaw(testCommandHelper, diskPath, (PartitionStartSector + 6) * SectorSize, new byte[SectorSize]);

        // act - scan file system
        var (result, _) = await Scan(testCommandHelper,
            GetPartitionPath(diskPath, PartitionTableType.MasterBootRecord));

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
        // arrange - create disk with fat32 partition and files and damage boot sector
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionStartSector * SectorSize, new byte[SectorSize]);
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

        // assert - files can be read and file system is valid
        await AssertFiles(testCommandHelper, diskPath, tableType);
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_FatCopiesAreDifferent_Then_RepairWritesActiveFatToAllCopies()
    {
        // arrange - create disk with fat32 partition and files and change entry in second fat
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var layout = await ReadLayout(testCommandHelper, diskPath, tableType);
        var clusters = await GetClusters(testCommandHelper, diskPath, tableType, "FILE1.BIN");
        await WriteRaw(testCommandHelper, diskPath,
            PartitionStartSector * SectorSize + layout.GetFatOffset(1) + clusters[0] * 4, new byte[4]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - fat mismatch is reported and repaired
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("FatMismatch:"));
        Assert.False(scanReport.IsValid);
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_FatEntryIsInvalid_Then_RepairSetsEndOfChain()
    {
        // arrange - create disk with fat32 partition and files and set invalid value for last cluster of file in
        // all fats
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var layout = await ReadLayout(testCommandHelper, diskPath, tableType);
        var clusters = await GetClusters(testCommandHelper, diskPath, tableType, "FILE1.BIN");
        var invalidValue = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(invalidValue, 1);
        for (var fatNumber = 0; fatNumber < layout.NumberOfFats; fatNumber++)
        {
            await WriteRaw(testCommandHelper, diskPath,
                PartitionStartSector * SectorSize + layout.GetFatOffset(fatNumber) + clusters[^1] * 4, invalidValue);
        }

        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - invalid fat entry is reported and repaired and file is intact
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("InvalidFatEntry:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        await AssertFiles(testCommandHelper, diskPath, tableType);
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_FileSizeIsLargerThanClusterChain_Then_RepairSetsFileSize()
    {
        // arrange - create disk with fat32 partition and files and increase size of file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyEntry(testCommandHelper, diskPath, tableType, "FILE1.BIN", (directory, entry) =>
        {
            var raw = directory.AsSpan(entry.Index * 32, 32);
            Fat32DirectoryEntries.SetSize(raw, entry.Size + 100 * ClusterSize);
        });
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - file size is reported and repaired to size of cluster chain
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("FileSize:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        var clusters = await GetClusters(testCommandHelper, diskPath, tableType, "FILE1.BIN");
        var data = await ReadFile(testCommandHelper, diskPath, tableType, "FILE1.BIN");
        Assert.Equal(clusters.Count * ClusterSize, data.Length);
        Assert.Equal(CreateFileData(5000, 1), data.Take(5000).ToArray());
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_FilesAreCrossLinked_Then_RepairTruncatesFileAndSavesLostChain()
    {
        // arrange - create disk with fat32 partition and files and let second file use first cluster of first file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var clusters = await GetClusters(testCommandHelper, diskPath, tableType, "FILE1.BIN");
        await ModifyEntry(testCommandHelper, diskPath, tableType, "FILE2.BIN",
            (directory, entry) => Fat32DirectoryEntries.SetCluster(directory.AsSpan(entry.Index * 32, 32),
                clusters[0]));
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - cross-linked file and lost chain are reported and repaired
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("InvalidFileCluster:") ||
                                                x.Message.StartsWith("CrossLinkedChain:"));
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("LostChain:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        Assert.Equal(CreateFileData(5000, 1), await ReadFile(testCommandHelper, diskPath, tableType, "FILE1.BIN"));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_ClusterChainIsLost_Then_RepairSavesChainInFoundDirectory()
    {
        // arrange - create disk with fat32 partition and files and delete directory entry of file without freeing
        // its clusters
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyEntry(testCommandHelper, diskPath, tableType, "FILE2.BIN", (directory, entry) =>
        {
            foreach (var index in entry.LongNameIndexes.Append(entry.Index))
            {
                directory[index * 32] = Fat32DirectoryEntries.DeletedMarker;
            }
        });
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - lost chain is reported and saved as file in found directory
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("LostChain:"));
        Assert.False(scanReport.IsValid);
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        var data = await ReadFile(testCommandHelper, diskPath, tableType, "FOUND.000\\FILE0000.CHK");
        Assert.Equal(CreateFileData(12000, 2), data.Take(12000).ToArray());
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_DotDotEntryIsInvalid_Then_RepairFixesDotDotEntry()
    {
        // arrange - create disk with fat32 partition and files and change '..' entry in directory
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var directoryClusters = await GetClusters(testCommandHelper, diskPath, tableType, "Directory with long name");
        await ModifyEntry(testCommandHelper, diskPath, tableType, "..",
            (directory, entry) => Fat32DirectoryEntries.SetCluster(directory.AsSpan(entry.Index * 32, 32), 1234),
            directoryClusters[0]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - '..' entry is reported and repaired
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("DotDotEntry:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_FreeClusterCountIsWrong_Then_ScanReportsWarningAndRepairUpdatesFreeClusterCount()
    {
        // arrange - create disk with fat32 partition and files and change free cluster count
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var layout = await ReadLayout(testCommandHelper, diskPath, tableType);
        var freeCount = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(freeCount, 1234);
        await WriteRaw(testCommandHelper, diskPath,
            (PartitionStartSector + layout.FsInfoSector) * SectorSize + 0x1e8, freeCount);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - free cluster count is reported as warning and repaired
        Assert.True(scanReport.IsValid);
        Assert.Contains(scanReport.Issues, x => x.Level == RecoveryIssueLevel.Warning &&
                                                x.Message.StartsWith("FreeClusterCount:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.Written);
        Assert.All(repairReport.Issues.Where(x => x.Level != RecoveryIssueLevel.Info), x => Assert.True(x.Fixed));
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_SalvagingFileSystem_Then_DirectoriesAndFilesAreSalvagedWithoutUaeMetadata(
        PartitionTableType tableType)
    {
        // arrange - create disk with fat32 partition and files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - directories and files are salvaged as plain files with long names
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.NotNull(report.Salvage);
        Assert.True(report.Salvage.RootBlockFound);
        Assert.Equal(1, report.Salvage.Directories);
        Assert.Equal(3, report.Salvage.Files);
        Assert.Equal(0, report.Salvage.Errors);
        AssertSalvagedFiles(outputPath);
        Assert.Empty(Directory.GetFiles(outputPath, "_UAEFSDB.___", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(outputPath, "*.uaem", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task When_SalvagingFileSystemWithoutUaeMetadata_Then_DirectoriesAndFilesAreSalvaged()
    {
        // arrange - create disk with fat32 partition and files
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system without uae metadata
        var (result, _) = await Execute(new FsSalvageCommand(new NullLogger<FsSalvageCommand>(), testCommandHelper,
            [], GetPartitionPath(diskPath, tableType), outputPath, UaeMetadatas.UaeMetadata.None, true, _logPath));

        // assert - directories and files are salvaged, as fat32 doesn't use uae metadata
        Assert.True(result.IsSuccess, result.Error?.Message);
        AssertSalvagedFiles(outputPath);
    }

    [Fact]
    public async Task When_SalvagingFileSystemWithDamagedBootSector_Then_BackupBootSectorIsUsed()
    {
        // arrange - create disk with fat32 partition and files and damage boot sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionStartSector * SectorSize, new byte[SectorSize]);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - directories and files are salvaged
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.Salvage.RootBlockFound);
        Assert.Equal(3, report.Salvage.Files);
        AssertSalvagedFiles(outputPath);
    }

    [Fact]
    public async Task When_SalvagingFileSystemWithLostChain_Then_LostChainIsSalvagedToLostDirectory()
    {
        // arrange - create disk with fat32 partition and files and delete directory entry of file without freeing
        // its clusters
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyEntry(testCommandHelper, diskPath, tableType, "FILE2.BIN",
            (directory, entry) => directory[entry.Index * 32] = Fat32DirectoryEntries.DeletedMarker);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - lost chain is salvaged to lost directory
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(3, report.Salvage.Files);
        var lostFile = Path.Combine(outputPath, "Lost+Found", "FILE0000.CHK");
        Assert.True(File.Exists(lostFile));
        Assert.Equal(CreateFileData(12000, 2), (await File.ReadAllBytesAsync(lostFile)).Take(12000).ToArray());
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, "MBR")]
    [InlineData(PartitionTableType.GuidPartitionTable, "GPT")]
    public async Task When_FullScanningDiskWithFat32Partition_Then_FileSystemIsScanned(
        PartitionTableType tableType, string name)
    {
        // arrange - create disk with fat32 partition and files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);

        // act - full scan of disk
        var command = new FullScanCommand(new NullLogger<FullScanCommand>(), testCommandHelper, [], diskPath,
            _logPath);
        var (result, report) = await Execute(command);

        // assert - fat32 file system is scanned and valid
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Contains(report.Stats, x => x.Key == $"{name} partition #1 file system" && x.Value == "FAT32");
        Assert.Contains(report.Stats, x => x.Key == $"{name} partition #1 result" && x.Value == "Valid");
    }

    [Fact]
    public async Task When_FullRepairingDiskWithDamagedFat32Partition_Then_FileSystemIsRepaired()
    {
        // arrange - create disk with fat32 partition and files and damage boot sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionStartSector * SectorSize, new byte[SectorSize]);

        // act - full repair of disk
        var command = new FullRepairCommand(new NullLogger<FullRepairCommand>(), testCommandHelper, [], diskPath,
            _logPath);
        var (result, report) = await Execute(command);

        // assert - fat32 file system is repaired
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
    /// Create disk with fat32 partition with files in root directory and a directory with long name. Free cluster
    /// count is updated, as files are written with DiscUtils, which doesn't update it.
    /// </summary>
    private static async Task<string> CreateDiskWithFiles(TestCommandHelper testCommandHelper,
        PartitionTableType tableType)
    {
        var diskPath = $"fat32_{Guid.NewGuid()}.img";
        await CreateDisk(testCommandHelper, diskPath, DiskSize, tableType, ClusterSize,
            (PartitionStartSector, PartitionSectors));
        await WriteFile(testCommandHelper, diskPath, tableType, "FILE1.BIN", CreateFileData(5000, 1));
        await WriteFile(testCommandHelper, diskPath, tableType, "FILE2.BIN", CreateFileData(12000, 2));
        await WriteFile(testCommandHelper, diskPath, tableType, "Directory with long name\\Long file name.bin",
            CreateFileData(3000, 3));

        using var media = (await testCommandHelper.GetWritableFileMedia(diskPath)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var result = await Fat32Resizer.UpdateFreeClusters(stream, PartitionStartSector * SectorSize,
            CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);

        return diskPath;
    }

    private static async Task AssertFiles(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType)
    {
        Assert.Equal(CreateFileData(5000, 1), await ReadFile(testCommandHelper, diskPath, tableType, "FILE1.BIN"));
        Assert.Equal(CreateFileData(12000, 2), await ReadFile(testCommandHelper, diskPath, tableType, "FILE2.BIN"));
        Assert.Equal(CreateFileData(3000, 3), await ReadFile(testCommandHelper, diskPath, tableType,
            "Directory with long name\\Long file name.bin"));
    }

    private static void AssertSalvagedFiles(string outputPath)
    {
        Assert.Equal(CreateFileData(5000, 1), File.ReadAllBytes(Path.Combine(outputPath, "FILE1.BIN")));
        Assert.Equal(CreateFileData(12000, 2), File.ReadAllBytes(Path.Combine(outputPath, "FILE2.BIN")));
        Assert.Equal(CreateFileData(3000, 3),
            File.ReadAllBytes(Path.Combine(outputPath, "Directory with long name", "Long file name.bin")));
    }

    /// <summary>
    /// Assert file system is valid scanning it again and checking it with resizer.
    /// </summary>
    private async Task AssertValid(TestCommandHelper testCommandHelper, string partitionPath, string diskPath,
        PartitionTableType tableType)
    {
        var (result, report) = await Scan(testCommandHelper, partitionPath);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.Equal(0, report.IssuesFound);
        await CheckFileSystem(testCommandHelper, diskPath, tableType);
    }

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

    private static async Task WriteRaw(TestCommandHelper testCommandHelper, string diskPath, long offset,
        byte[] data) =>
        await TestHelper.WriteData(testCommandHelper, diskPath, offset, data);

    private static async Task<Fat32DoctorVolume> OpenVolume(Stream stream) =>
        (await Fat32DoctorVolume.Open(stream, PartitionStartSector * SectorSize, CancellationToken.None)).Value;

    private static List<uint> FollowChain(uint[] fat, uint cluster)
    {
        var clusters = new List<uint>();
        while (cluster >= 2 && cluster < fat.Length)
        {
            clusters.Add(cluster);
            cluster = fat[cluster] & Fat32DoctorVolume.EntryMask;
        }

        return clusters;
    }

    /// <summary>
    /// Get clusters used by file or directory with name in root directory.
    /// </summary>
    private static async Task<List<uint>> GetClusters(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType, string name)
    {
        await ReadPartition(testCommandHelper, diskPath, tableType);
        using var media = (await testCommandHelper.GetReadableFileMedia(diskPath)).Value;
        var volume = await OpenVolume(MediaHelper.GetStreamFromMedia(media));
        var fat = await volume.ReadFat(0, CancellationToken.None);
        var rootClusters = FollowChain(fat, volume.Layout.RootCluster);
        var data = new byte[rootClusters.Count * volume.Layout.ClusterSize];
        await volume.ReadClusters(rootClusters, data, CancellationToken.None);
        var entry = Fat32DirectoryEntries.Read(data).Entries.First(x => x.Name == name);
        return FollowChain(fat, entry.Cluster);
    }

    /// <summary>
    /// Modify entry with name in directory starting at cluster, root directory if cluster isn't set.
    /// </summary>
    private static async Task ModifyEntry(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType, string name, Action<byte[], Fat32DirectoryEntry> modify,
        uint? directoryCluster = null)
    {
        await ReadPartition(testCommandHelper, diskPath, tableType);
        using var media = (await testCommandHelper.GetWritableFileMedia(diskPath)).Value;
        var volume = await OpenVolume(MediaHelper.GetStreamFromMedia(media));
        var fat = await volume.ReadFat(0, CancellationToken.None);
        var clusters = FollowChain(fat, directoryCluster ?? volume.Layout.RootCluster);
        var data = new byte[clusters.Count * volume.Layout.ClusterSize];
        await volume.ReadClusters(clusters, data, CancellationToken.None);
        var entry = Fat32DirectoryEntries.Read(data).Entries.First(x => x.Name == name);
        modify(data, entry);
        await volume.WriteClusters(clusters, data);
    }
}

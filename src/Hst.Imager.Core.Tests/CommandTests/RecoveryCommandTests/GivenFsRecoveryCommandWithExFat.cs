using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Hst.Imager.Core.FileSystems.ExFat;
using Hst.Imager.Core.FileSystems.ExFat.Doctor;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RecoveryCommandTests;

public class GivenFsRecoveryCommandWithExFat : ExFatPartitionTestBase, IDisposable
{
    private const long DiskSize = 80 * 1024 * 1024;
    private const long PartitionStartSector = 2048;
    private const long PartitionSectors = 64 * 1024 * 1024 / SectorSize;
    private const long PartitionOffset = PartitionStartSector * SectorSize;
    private const int ClusterSize = 4096;
    private const string File1 = "FILE1.BIN";
    private const string File2 = "FILE2.BIN";
    private const string DirectoryName = "Directory with long name";
    private const string LongFileName = "Long file name.bin";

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
        // arrange - create disk with exfat partition and files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);

        // act - scan file system
        var (result, report) = await Scan(testCommandHelper, GetPartitionPath(diskPath, tableType));

        // assert - file system is valid, directories and files are found and nothing is written
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.Equal(0, report.IssuesFound);
        Assert.Equal("exFAT", report.TargetType);
        Assert.Equal(1, report.DirectoriesFound);
        Assert.Equal(3, report.FilesFound);
        Assert.False(report.Written);
    }

    [Fact]
    public async Task When_RepairingValidFileSystem_Then_NothingIsWritten()
    {
        // arrange - create disk with exfat partition and files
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
    public async Task When_ScanningWindowsFormattedFileSystem_Then_FileSystemIsValid()
    {
        // arrange - windows formatted exfat vhd with files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = AddCleanupPath($"{Guid.NewGuid()}.vhd");
        using (var zipArchive = ZipFile.OpenRead(Path.Combine("TestData", "mbr",
                   "1gb-mbr-exfat-windows-formatted-with-data.zip")))
        {
            zipArchive.Entries.Single().ExtractToFile(diskPath);
        }

        // act - scan file system
        var (result, report) = await Scan(testCommandHelper,
            GetPartitionPath(diskPath, PartitionTableType.MasterBootRecord));

        // assert - file system is valid
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.Equal(0, report.IssuesFound);
        Assert.True(report.FilesFound >= 100);
    }

    [Fact]
    public async Task When_ScanningPartitionWithoutFileSystem_Then_ErrorIsReturned()
    {
        // arrange - create disk with exfat partition and clear main and backup boot sectors
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, PartitionTableType.MasterBootRecord);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset, new byte[SectorSize]);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset + 12 * SectorSize, new byte[SectorSize]);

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
    public async Task When_MainBootRegionIsDamaged_Then_ScanReportsErrorAndRepairRestoresBootRegion(
        PartitionTableType tableType)
    {
        // arrange - create disk with exfat partition and files and damage main boot sector
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset, new byte[SectorSize]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (scanResult, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan reports damaged boot region and repair restores it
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
    public async Task When_BackupBootRegionIsDamaged_Then_ScanReportsWarningAndRepairRestoresBackupBootRegion()
    {
        // arrange - create disk with exfat partition and files and damage backup boot checksum sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset + 23 * SectorSize, new byte[SectorSize]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan reports warning and repair restores backup boot region
        Assert.Contains(scanReport.Issues,
            x => x.Message.StartsWith("BackupBootRegion:") && x.Level == RecoveryIssueLevel.Warning);
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.Written);
        var (main, backup) = await ReadBootRegions(testCommandHelper, diskPath, tableType);
        Assert.Equal(main, backup);
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_SetChecksumIsInvalid_Then_RepairUpdatesSetChecksum()
    {
        // arrange - create disk with exfat partition and files and change set checksum of file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyEntrySet(testCommandHelper, diskPath, File1, (data, set) =>
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(set.Index * 32 + 2),
                (ushort)(set.StoredChecksum ^ 0x1234)));

        // act and assert - scan reports invalid set checksum and repair fixes it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "SetChecksum:");
        await AssertFiles(testCommandHelper, diskPath, tableType);
    }

    [Fact]
    public async Task When_NameHashIsInvalid_Then_RepairUpdatesNameHash()
    {
        // arrange - create disk with exfat partition and files and change name hash of file with valid set checksum
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyEntrySet(testCommandHelper, diskPath, File2, (data, set) =>
        {
            ExFatDirectoryEntries.WriteNameHash(ExFatDirectoryEntries.GetEntry(data, set.StreamIndex),
                (ushort)(set.NameHash ^ 0x5555));
            ExFatDirectoryEntries.UpdateSetChecksum(data, set.Index);
        });

        // act and assert - scan reports invalid name hash and repair fixes it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "NameHash:");
        await AssertFiles(testCommandHelper, diskPath, tableType);
    }

    [Fact]
    public async Task When_DataLengthIsLargerThanClusters_Then_RepairSetsDataLength()
    {
        // arrange - create disk with exfat partition and files and set data length of file larger than file system
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyEntrySet(testCommandHelper, diskPath, File1, (data, set) =>
        {
            var stream = ExFatDirectoryEntries.GetEntry(data, set.StreamIndex);
            ExFatDirectoryEntries.WriteDataLength(stream, 100UL * 1024 * 1024);
            ExFatDirectoryEntries.WriteValidDataLength(stream, 100UL * 1024 * 1024);
            ExFatDirectoryEntries.UpdateSetChecksum(data, set.Index);
        });

        // act and assert - scan reports data length and repair fixes it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "DataLength:");

        // assert - file starts with its data
        var data = await ReadFile(testCommandHelper, diskPath, tableType, File1);
        Assert.Equal(CreateFileData(5000, 1), data.Take(5000).ToArray());
    }

    [Fact]
    public async Task When_FilesAreCrossLinked_Then_RepairTruncatesFileAndFreesLostClusters()
    {
        // arrange - create disk with exfat partition and files and let file 2 use clusters of file 1
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        ExFatEntrySet file1 = null;
        await ModifyEntrySet(testCommandHelper, diskPath, File1, (_, set) => file1 = set);
        await ModifyEntrySet(testCommandHelper, diskPath, File2, (data, set) =>
        {
            var stream = ExFatDirectoryEntries.GetEntry(data, set.StreamIndex);
            ExFatDirectoryEntries.WriteFirstCluster(stream, file1.FirstCluster);
            stream[1] = file1.StreamFlags;
            ExFatDirectoryEntries.UpdateSetChecksum(data, set.Index);
        });

        // act and assert - scan reports cross-linked file and lost clusters and repair fixes them
        var scanReport = await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "InvalidFileCluster:");
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("LostClusters:"));

        // assert - file 1 is intact and file 2 is truncated
        Assert.Equal(CreateFileData(5000, 1), await ReadFile(testCommandHelper, diskPath, tableType, File1));
        Assert.Empty(await ReadFile(testCommandHelper, diskPath, tableType, File2));
    }

    [Fact]
    public async Task When_FatEntryIsInvalid_Then_RepairSetsEndOfChain()
    {
        // arrange - create disk with exfat partition and files and set invalid fat entry for root directory
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var rootCluster = (await ReadBootSector(testCommandHelper, diskPath, tableType)).RootCluster;
        await ModifyFat(testCommandHelper, diskPath, fat => fat[rootCluster] = 0x7FFFFFFF);

        // act and assert - scan reports invalid fat entry and repair sets end of chain
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "InvalidFatEntry:");
        await ModifyFat(testCommandHelper, diskPath,
            fat => Assert.Equal(ExFatDoctorVolume.EndOfChain, fat[rootCluster]));
        await AssertFiles(testCommandHelper, diskPath, tableType);
    }

    [Fact]
    public async Task When_UsedClusterIsNotAllocated_Then_RepairAllocatesCluster()
    {
        // arrange - create disk with exfat partition and files and free first cluster of file in allocation bitmap
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        ExFatEntrySet file2 = null;
        await ModifyEntrySet(testCommandHelper, diskPath, File2, (_, set) => file2 = set);
        await ModifyBitmap(testCommandHelper, diskPath, bitmap => SetAllocated(bitmap, file2.FirstCluster, false));

        // act and assert - scan reports unallocated cluster and repair allocates it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "UnallocatedClusters:");
        await ModifyBitmap(testCommandHelper, diskPath,
            bitmap => Assert.True(IsAllocated(bitmap, file2.FirstCluster)));
        await AssertFiles(testCommandHelper, diskPath, tableType);
    }

    [Fact]
    public async Task When_ClustersAreLost_Then_RepairFreesLostClusters()
    {
        // arrange - create disk with exfat partition and files and allocate free clusters at end of file system
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        var lastCluster = (await ReadBootSector(testCommandHelper, diskPath, tableType)).Layout.ClusterCount + 1;
        await ModifyBitmap(testCommandHelper, diskPath, bitmap =>
        {
            for (var cluster = lastCluster - 9; cluster <= lastCluster; cluster++)
            {
                SetAllocated(bitmap, cluster, true);
            }
        });

        // act and assert - scan reports lost clusters and repair frees them
        var scanReport = await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "LostClusters:");
        Assert.Contains(scanReport.Stats, x => x.Key == "Lost clusters" && x.Value == "10");
        await ModifyBitmap(testCommandHelper, diskPath, bitmap => Assert.False(IsAllocated(bitmap, lastCluster)));
        await AssertFiles(testCommandHelper, diskPath, tableType);
    }

    [Fact]
    public async Task When_EntrySetDoesNotHaveStreamExtension_Then_RepairRemovesEntrySet()
    {
        // arrange - create disk with exfat partition and files and mark stream extension of file as not in use
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyEntrySet(testCommandHelper, diskPath, File2, (data, set) =>
            data[set.StreamIndex * 32] &= 0x7f);

        // act and assert - scan reports invalid entry set and repair removes it and frees its clusters
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "InvalidEntrySet:");
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        Assert.DoesNotContain(File2, files.Keys);
        Assert.Equal(CreateFileData(5000, 1), files[File1]);
    }

    [Fact]
    public async Task When_UpCaseTableChecksumIsInvalid_Then_RepairWritesRecommendedUpCaseTable()
    {
        // arrange - create disk with exfat partition and files and change up-case table checksum
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyRootDirectory(testCommandHelper, diskPath, data =>
        {
            var index = ExFatDirectoryEntries.Read(data).UpCaseTables.Single();
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(index * 32 + 4), 0x12345678);
        });

        // act and assert - scan reports up-case table and repair writes recommended up-case table
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "UpCaseTable:");
        await AssertFiles(testCommandHelper, diskPath, tableType);
    }

    [Fact]
    public async Task When_PercentInUseIsWrong_Then_ScanReportsWarningAndRepairUpdatesPercentInUse()
    {
        // arrange - create disk with exfat partition and files and set wrong percent in use, which isn't included in
        // boot checksum
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset + 112, [90]);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (_, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan reports warning and repair updates percent in use
        Assert.True(scanReport.IsValid);
        Assert.Contains(scanReport.Issues,
            x => x.Message.StartsWith("PercentInUse:") && x.Level == RecoveryIssueLevel.Warning);
        Assert.True(repairReport.Written);
        Assert.NotEqual(90, (await ReadBootSector(testCommandHelper, diskPath, tableType)).PercentInUse);
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_VolumeIsDirty_Then_ScanReportsInfoAndRepairClearsDirtyFlag()
    {
        // arrange - create disk with exfat partition and files and mark volume dirty
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await SetVolumeDirty(testCommandHelper, diskPath, tableType);
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (_, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan reports dirty volume as info and repair clears dirty flag
        Assert.True(scanReport.IsValid, string.Join(", ", scanReport.Issues));
        Assert.Contains(scanReport.Issues,
            x => x.Message.StartsWith("VolumeDirty:") && x.Level == RecoveryIssueLevel.Info);
        Assert.True(repairReport.Written);
        Assert.Equal(0, (await ReadBootSector(testCommandHelper, diskPath, tableType)).VolumeFlags &
                        ExFatBootSector.VolumeFlagVolumeDirty);
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Fact]
    public async Task When_RepairingTexFatFileSystem_Then_ErrorIsReportedAndNothingIsWritten()
    {
        // arrange - create disk with exfat partition and files and change number of fats to 2 with a copy of fat
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType, 4 * 1024 * 1024);
        var partitionPath = GetPartitionPath(diskPath, tableType);
        await SetTwoFats(testCommandHelper, diskPath);
        var before = await testCommandHelper.ReadMediaData(diskPath);

        // act - scan and repair file system
        var (scanResult, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan uses active fat and repair reports texfat isn't supported without writing anything
        Assert.True(scanResult.IsSuccess, scanResult.Error?.Message);
        Assert.True(scanReport.IsValid, string.Join(", ", scanReport.Issues));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.False(repairReport.IsValid);
        Assert.Contains(repairReport.Issues, x => x.Message.Contains("TexFAT"));
        Assert.False(repairReport.Written);
        Assert.Equal(before, await testCommandHelper.ReadMediaData(diskPath));
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_SalvagingFileSystem_Then_DirectoriesAndFilesAreSalvagedWithoutUaeMetadata(
        PartitionTableType tableType)
    {
        // arrange - create disk with exfat partition and files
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
    public async Task When_SalvagingFileSystemWithDamagedMainBootRegion_Then_BackupBootRegionIsUsed()
    {
        // arrange - create disk with exfat partition and files and damage main boot sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset, new byte[SectorSize]);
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
    public async Task When_SalvagingFileSystemWithLostFile_Then_LostClustersAreSalvagedToLostDirectory()
    {
        // arrange - create disk with exfat partition and files and delete entry set of file without freeing its
        // clusters
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await ModifyEntrySet(testCommandHelper, diskPath, File2,
            (data, set) => ExFatDirectoryEntries.Delete(data, set.Index, set.Entries));
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - lost clusters are salvaged to lost directory
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(3, report.Salvage.Files);
        var lostFile = Path.Combine(outputPath, "Lost+Found", "FILE0000.CHK");
        Assert.True(File.Exists(lostFile));
        Assert.Equal(CreateFileData(12000, 2), (await File.ReadAllBytesAsync(lostFile)).Take(12000).ToArray());
    }

    [Fact]
    public async Task When_SalvagingFileSystemWithLostDirectory_Then_LostDirectoryIsSalvagedToLostDirectory()
    {
        // arrange - create disk with exfat partition and files and delete entry set of directory without freeing its
        // clusters
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        ExFatEntrySet directory = null;
        await ModifyEntrySet(testCommandHelper, diskPath, DirectoryName, (data, set) =>
        {
            directory = set;
            ExFatDirectoryEntries.Delete(data, set.Index, set.Entries);
        });
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - lost directory is salvaged with its file to lost directory
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, report.Salvage.OrphanedDirectories);
        Assert.Equal(CreateFileData(3000, 3), await File.ReadAllBytesAsync(Path.Combine(outputPath, "Lost+Found",
            $"DIR{directory.FirstCluster:D8}", LongFileName)));
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, "MBR")]
    [InlineData(PartitionTableType.GuidPartitionTable, "GPT")]
    public async Task When_FullScanningDiskWithExFatPartition_Then_FileSystemIsScanned(
        PartitionTableType tableType, string name)
    {
        // arrange - create disk with exfat partition and files
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);

        // act - full scan of disk
        var command = new FullScanCommand(new NullLogger<FullScanCommand>(), testCommandHelper, [], diskPath,
            _logPath);
        var (result, report) = await Execute(command);

        // assert - exfat file system is scanned and valid
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Contains(report.Stats, x => x.Key == $"{name} partition #1 file system" && x.Value == "exFAT");
        Assert.Contains(report.Stats, x => x.Key == $"{name} partition #1 result" && x.Value == "Valid");
    }

    [Fact]
    public async Task When_FullRepairingDiskWithDamagedExFatPartition_Then_FileSystemIsRepaired()
    {
        // arrange - create disk with exfat partition and files and damage main boot sector
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateDiskWithFiles(testCommandHelper, tableType);
        await WriteRaw(testCommandHelper, diskPath, PartitionOffset, new byte[SectorSize]);

        // act - full repair of disk
        var command = new FullRepairCommand(new NullLogger<FullRepairCommand>(), testCommandHelper, [], diskPath,
            _logPath);
        var (result, report) = await Execute(command);

        // assert - exfat file system is repaired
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
    /// Create disk with exfat partition with files in root directory and a directory with long name.
    /// </summary>
    private static async Task<string> CreateDiskWithFiles(TestCommandHelper testCommandHelper,
        PartitionTableType tableType, int clusterSize = ClusterSize)
    {
        var diskPath = $"exfat_{Guid.NewGuid()}.img";
        await CreateDisk(testCommandHelper, diskPath, DiskSize, tableType, clusterSize,
            (PartitionStartSector, PartitionSectors));
        await WriteFile(testCommandHelper, diskPath, tableType, File1, CreateFileData(5000, 1));
        await WriteFile(testCommandHelper, diskPath, tableType, File2, CreateFileData(12000, 2));
        await WriteFile(testCommandHelper, diskPath, tableType, $"{DirectoryName}\\{LongFileName}",
            CreateFileData(3000, 3));
        return diskPath;
    }

    private static async Task AssertFiles(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType)
    {
        Assert.Equal(CreateFileData(5000, 1), await ReadFile(testCommandHelper, diskPath, tableType, File1));
        Assert.Equal(CreateFileData(12000, 2), await ReadFile(testCommandHelper, diskPath, tableType, File2));
        Assert.Equal(CreateFileData(3000, 3), await ReadFile(testCommandHelper, diskPath, tableType,
            $"{DirectoryName}\\{LongFileName}"));
    }

    private static void AssertSalvagedFiles(string outputPath)
    {
        Assert.Equal(CreateFileData(5000, 1), File.ReadAllBytes(Path.Combine(outputPath, File1)));
        Assert.Equal(CreateFileData(12000, 2), File.ReadAllBytes(Path.Combine(outputPath, File2)));
        Assert.Equal(CreateFileData(3000, 3),
            File.ReadAllBytes(Path.Combine(outputPath, DirectoryName, LongFileName)));
    }

    /// <summary>
    /// Scan file system and assert issue is found, then repair file system and assert it's repaired and valid.
    /// Returns scan report.
    /// </summary>
    private async Task<RecoveryReport> AssertScanAndRepair(TestCommandHelper testCommandHelper, string diskPath,
        PartitionTableType tableType, string issuePrefix)
    {
        var partitionPath = GetPartitionPath(diskPath, tableType);
        var (scanResult, scanReport) = await Scan(testCommandHelper, partitionPath);
        Assert.True(scanResult.IsSuccess, scanResult.Error?.Message);
        Assert.False(scanReport.IsValid);
        Assert.False(scanReport.Written);
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith(issuePrefix));

        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.IsValid, string.Join(", ", repairReport.Issues));
        Assert.True(repairReport.Written);
        Assert.Contains(repairReport.Issues, x => x.Message.StartsWith(issuePrefix) && x.Fixed);

        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
        return scanReport;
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

    private static async Task<ExFatDoctorVolume> OpenVolume(Stream stream)
    {
        var result = await ExFatDoctorVolume.Open(stream, PartitionOffset, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    private static List<uint> FollowChain(uint[] fat, uint cluster)
    {
        var clusters = new List<uint>();
        while (cluster >= 2 && cluster < fat.Length && !clusters.Contains(cluster))
        {
            clusters.Add(cluster);
            cluster = fat[cluster];
        }

        return clusters;
    }

    /// <summary>
    /// Read root directory, modify it and write it back.
    /// </summary>
    private static async Task ModifyRootDirectory(TestCommandHelper testCommandHelper, string diskPath,
        Action<byte[]> modify)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(diskPath)).Value;
        var volume = await OpenVolume(MediaHelper.GetStreamFromMedia(media));
        var fat = await volume.ReadFat(0, CancellationToken.None);
        var clusters = FollowChain(fat, volume.BootSector.RootCluster);
        var data = new byte[clusters.Count * volume.ClusterSize];
        await volume.ReadClusters(clusters, data, CancellationToken.None);
        modify(data);
        await volume.WriteClusters(clusters, data);
    }

    /// <summary>
    /// Modify entry set with name in root directory.
    /// </summary>
    private static Task ModifyEntrySet(TestCommandHelper testCommandHelper, string diskPath, string name,
        Action<byte[], ExFatEntrySet> modify) =>
        ModifyRootDirectory(testCommandHelper, diskPath, data =>
            modify(data, ExFatDirectoryEntries.Read(data).Sets.First(x => x.Name == name)));

    private static async Task ModifyFat(TestCommandHelper testCommandHelper, string diskPath, Action<uint[]> modify)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(diskPath)).Value;
        var volume = await OpenVolume(MediaHelper.GetStreamFromMedia(media));
        var fat = await volume.ReadFat(0, CancellationToken.None);
        modify(fat);
        await volume.WriteFat(0, fat);
    }

    /// <summary>
    /// Read allocation bitmap, modify it and write it back.
    /// </summary>
    private static async Task ModifyBitmap(TestCommandHelper testCommandHelper, string diskPath,
        Action<byte[]> modify)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(diskPath)).Value;
        var volume = await OpenVolume(MediaHelper.GetStreamFromMedia(media));
        var fat = await volume.ReadFat(0, CancellationToken.None);
        var rootClusters = FollowChain(fat, volume.BootSector.RootCluster);
        var root = new byte[rootClusters.Count * volume.ClusterSize];
        await volume.ReadClusters(rootClusters, root, CancellationToken.None);
        var entry = ExFatDirectoryEntries.GetEntry(root, ExFatDirectoryEntries.Read(root).AllocationBitmaps.Single());
        var firstCluster = ExFatDirectoryEntries.ReadFirstCluster(entry);
        var count = (int)((ExFatDirectoryEntries.ReadDataLength(entry) + (ulong)volume.ClusterSize - 1) /
                          (ulong)volume.ClusterSize);
        var clusters = fat[firstCluster] == 0
            ? Enumerable.Range(0, count).Select(i => firstCluster + (uint)i).ToList()
            : FollowChain(fat, firstCluster);
        var data = new byte[clusters.Count * volume.ClusterSize];
        await volume.ReadClusters(clusters, data, CancellationToken.None);
        modify(data);
        await volume.WriteClusters(clusters, data);
    }

    private static bool IsAllocated(byte[] bitmap, uint cluster) =>
        (bitmap[(cluster - 2) / 8] & (1 << (int)((cluster - 2) % 8))) != 0;

    private static void SetAllocated(byte[] bitmap, uint cluster, bool allocated)
    {
        var mask = (byte)(1 << (int)((cluster - 2) % 8));
        if (allocated)
        {
            bitmap[(cluster - 2) / 8] |= mask;
        }
        else
        {
            bitmap[(cluster - 2) / 8] &= (byte)~mask;
        }
    }

    /// <summary>
    /// Change number of fats to 2 and write a copy of fat as second fat. Fat length, which is aligned to cluster size,
    /// is halved, so second fat fits before cluster heap.
    /// </summary>
    private static async Task SetTwoFats(TestCommandHelper testCommandHelper, string diskPath)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(diskPath)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var volume = await OpenVolume(stream);
        var layout = volume.Layout;
        var fatLength = layout.FatLength / 2;
        Assert.True((ulong)fatLength * SectorSize >= (layout.ClusterCount + 2UL) * 4, "Fat length is too small");
        var fat = await volume.ReadFat(0, CancellationToken.None);
        await ExFatBootSector.UpdateBootRegions(stream, PartitionOffset, SectorSize, bytes =>
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(84), fatLength);
            bytes[110] = 2;
        });
        var texFatVolume = await OpenVolume(stream);
        Assert.True(texFatVolume.IsTexFat);
        await texFatVolume.WriteFat(1, fat);
    }
}

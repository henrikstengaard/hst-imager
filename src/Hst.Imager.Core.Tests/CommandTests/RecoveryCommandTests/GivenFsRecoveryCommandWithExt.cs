using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Hst.Imager.Core.FileSystems.Ext;
using Hst.Imager.Core.FileSystems.Ext.Doctor;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.RecoveryCommandTests;

/// <summary>
/// Tests scanning, repairing and salvaging ext2, ext3 and ext4 file systems in master boot record and guid partition
/// table partitions. Test images are created with create-resize-test-images.sh in TestData\ext.
/// </summary>
public class GivenFsRecoveryCommandWithExt : ExtPartitionTestBase, IDisposable
{
    private const long PartitionOffset = StartSector * SectorSize;
    private const string Ext2Image = "resize-ext2.img";
    private const string Ext3Image = "resize-ext3.img";
    private const string Ext4Image = "resize-ext4.img";
    private const string Ext4NoCsumImage = "resize-ext4-nocsum.img";

    /// <summary>
    /// Directories in test images except root directory: lost+found, data, data/sub, data/sub/deep,
    /// data/large-dir and frag.
    /// </summary>
    private const int Directories = 6;

    /// <summary>
    /// Regular files in test images: 7 files in data, 300 files in data/large-dir and 20 files in frag. Hard link
    /// data/sub/hard-link.bin is same inode as data/medium.bin.
    /// </summary>
    private const int Files = 327;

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
    [InlineData(Ext2Image, "ext2")]
    [InlineData(Ext3Image, "ext3")]
    [InlineData(Ext4Image, "ext4")]
    [InlineData(Ext4NoCsumImage, "ext4")]
    public async Task When_ScanningValidFileSystem_Then_FileSystemIsValid(string image, string targetType)
    {
        // arrange - create disk with ext partition
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateExtDisk(testCommandHelper, image, PartitionTableType.MasterBootRecord);

        // act - scan file system
        var (result, report) = await Scan(testCommandHelper,
            GetPartitionPath(diskPath, PartitionTableType.MasterBootRecord));

        // assert - file system is valid, directories and files are found and nothing is written
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.Equal(0, report.IssuesFound);
        Assert.Equal(targetType, report.TargetType);
        Assert.Equal(Directories, report.DirectoriesFound);
        Assert.Equal(Files, report.FilesFound);
        Assert.False(report.Written);
    }

    [Fact]
    public async Task When_ScanningValidFileSystemInGuidPartitionTable_Then_FileSystemIsValid()
    {
        // arrange - create disk with ext4 partition in guid partition table
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateExtDisk(testCommandHelper, Ext4Image, PartitionTableType.GuidPartitionTable);

        // act - scan file system
        var (result, report) = await Scan(testCommandHelper,
            GetPartitionPath(diskPath, PartitionTableType.GuidPartitionTable));

        // assert - file system is valid
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.Equal(0, report.IssuesFound);
        Assert.Equal("ext4", report.TargetType);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_RepairingValidFileSystem_Then_NothingIsWritten(string image)
    {
        // arrange - create disk with ext partition
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateExtDisk(testCommandHelper, image, PartitionTableType.MasterBootRecord);
        var before = await testCommandHelper.ReadMediaData(diskPath);

        // act - repair file system
        var (result, report) = await Repair(testCommandHelper,
            GetPartitionPath(diskPath, PartitionTableType.MasterBootRecord));

        // assert - file system is valid and nothing is written
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.IsValid, string.Join(", ", report.Issues));
        Assert.False(report.Written);
        Assert.Equal(before, await testCommandHelper.ReadMediaData(diskPath));
    }

    [Fact]
    public async Task When_ScanningPartitionWithoutFileSystem_Then_ErrorIsReturned()
    {
        // arrange - create disk with partition without file system
        var testCommandHelper = new TestCommandHelper();
        var diskPath = AddCleanupPath($"ext_{Guid.NewGuid()}.img");
        await CreateDisk(testCommandHelper, diskPath, 10 * 1024 * 1024, PartitionTableType.MasterBootRecord,
            new byte[4 * 1024 * 1024]);

        // act - scan file system
        var (result, _) = await Scan(testCommandHelper,
            GetPartitionPath(diskPath, PartitionTableType.MasterBootRecord));

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains("is not supported", result.Error.Message);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_PrimarySuperBlockIsDamaged_Then_RepairRestoresSuperBlockFromBackup(string image)
    {
        // arrange - create disk with ext partition and clear primary superblock
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        await TestHelper.WriteData(testCommandHelper, diskPath, PartitionOffset + ExtSuperBlock.Offset,
            new byte[ExtSuperBlock.Size]);

        // act and assert - scan reports damaged superblock and repair restores it from backup
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "SuperBlock:");
        Assert.Equal(files, await ReadFiles(testCommandHelper, diskPath, tableType));
    }

    [Fact]
    public async Task When_SuperBlockChecksumIsInvalid_Then_RepairUpdatesChecksum()
    {
        // arrange - create disk with ext4 partition and change superblock checksum
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, Ext4Image, tableType);
        await Corrupt(testCommandHelper, diskPath, PartitionOffset + ExtSuperBlock.Offset + 0x3fc);

        // act and assert - scan reports invalid superblock checksum and repair updates it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "SuperBlockChecksum:");
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_GroupDescriptorIsDamaged_Then_RepairRestoresGroupDescriptorFromBackup(string image)
    {
        // arrange - create disk with ext partition and clear group descriptor of group 1
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        await Modify(testCommandHelper, diskPath, async volume =>
        {
            var block = volume.FirstDataBlock + 1L;
            var data = await volume.ReadBlock(block, CancellationToken.None);
            Array.Clear(data, volume.DescriptorSize, volume.DescriptorSize);
            await volume.WriteBlock(block, data);
        });

        // act and assert - scan reports damaged group descriptor and repair restores it from backup
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "GroupDescriptor:");
        Assert.Equal(files, await ReadFiles(testCommandHelper, diskPath, tableType));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_BlockBitmapIsCleared_Then_RepairRebuildsBlockBitmap(string image)
    {
        // arrange - create disk with ext partition and clear block bitmap of group 0
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        await Modify(testCommandHelper, diskPath, async volume =>
            await volume.WriteBlock(volume.Groups[0].BlockBitmap, new byte[volume.BlockSize]));

        // act and assert - scan reports block bitmap differences and repair rebuilds block bitmap
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "BlockBitmap:");
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_InodeBitmapIsCleared_Then_RepairRebuildsInodeBitmap(string image)
    {
        // arrange - create disk with ext partition and clear inode bitmap of group 0
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        await Modify(testCommandHelper, diskPath, async volume =>
            await volume.WriteBlock(volume.Groups[0].InodeBitmap, new byte[volume.BlockSize]));

        // act and assert - scan reports inode bitmap differences and repair rebuilds inode bitmap
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "InodeBitmap:");
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_InodeBitmapPaddingIsNotSet_Then_RepairSetsPadding(string image)
    {
        // arrange - create disk with ext partition and clear last byte of inode bitmap of group 0, which is padding
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        await Modify(testCommandHelper, diskPath, async volume =>
        {
            Assert.True(volume.InodesPerGroup < volume.BlockSize * 8L);
            var data = await volume.ReadBlock(volume.Groups[0].InodeBitmap, CancellationToken.None);
            data[volume.BlockSize - 1] = 0;
            await volume.WriteBlock(volume.Groups[0].InodeBitmap, data);
        });

        // act and assert - scan reports inode bitmap padding isn't set and repair sets padding
        var scanReport = await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "InodeBitmap:");
        Assert.Contains(scanReport.Issues, x => x.Message.Contains("padding isn't set"));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_LinkCountIsWrong_Then_RepairFixesLinkCount(string image)
    {
        // arrange - create disk with ext partition and change link count of file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        await ModifyInode(testCommandHelper, diskPath, "data/small.txt", inode => inode.LinksCount = 5);

        // act and assert - scan reports wrong link count and repair fixes it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "LinkCount:");
        await Modify(testCommandHelper, diskPath, async volume =>
            Assert.Equal(1, (await ReadInode(volume, "data/small.txt")).LinksCount));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_DirectoryEntryPointsToUnusedInode_Then_RepairRemovesEntry(string image)
    {
        // arrange - create disk with ext partition and clear link count of file making its inode unused
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        await ModifyInode(testCommandHelper, diskPath, "data/block.bin", inode => inode.LinksCount = 0);

        // act and assert - scan reports entry pointing to unused inode and deleted inode without deletion time and
        // repair removes entry and sets deletion time
        var scanReport = await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "UnusedInode:");
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("Dtime:"));
        files.Remove("\\data\\block.bin");
        Assert.Equal(files, await ReadFiles(testCommandHelper, diskPath, tableType));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_FileIsNotInAnyDirectory_Then_RepairMovesFileToLostAndFound(string image)
    {
        // arrange - create disk with ext partition and remove directory entry of file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        var inodeNumber = await RemoveEntry(testCommandHelper, diskPath, "data", "block.bin");

        // act and assert - scan reports unattached inode and repair moves it to lost+found
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "UnattachedInode:");
        var repairedFiles = await ReadFiles(testCommandHelper, diskPath, tableType);
        Assert.Equal(files["\\data\\block.bin"], repairedFiles[$"\\lost+found\\#{inodeNumber}"]);
        Assert.False(repairedFiles.ContainsKey("\\data\\block.bin"));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_DirectoryIsNotConnected_Then_RepairMovesDirectoryToLostAndFound(string image)
    {
        // arrange - create disk with ext partition and remove directory entry of directory
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        var inodeNumber = await RemoveEntry(testCommandHelper, diskPath, "data/sub", "deep");

        // act and assert - scan reports unconnected directory and repair moves it to lost+found
        var scanReport = await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "UnconnectedDirectory:");
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("LinkCount:"));
        var repairedFiles = await ReadFiles(testCommandHelper, diskPath, tableType);
        Assert.Equal(files["\\data\\sub\\deep\\big.bin"], repairedFiles[$"\\lost+found\\#{inodeNumber}\\big.bin"]);
    }

    [Fact]
    public async Task When_InodeChecksumIsInvalid_Then_RepairUpdatesInodeChecksum()
    {
        // arrange - create disk with ext4 partition and change inode checksum of file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, Ext4Image, tableType);
        await ModifyInode(testCommandHelper, diskPath, "data/small.txt",
            inode => inode.Data[0x7c] ^= 0xff, false);

        // act and assert - scan reports invalid inode checksum and repair updates it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "InodeChecksum:");
    }

    [Fact]
    public async Task When_DirectoryBlockChecksumIsInvalid_Then_RepairUpdatesDirectoryBlockChecksum()
    {
        // arrange - create disk with ext4 partition and change checksum of directory block
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, Ext4Image, tableType);
        await Modify(testCommandHelper, diskPath, async volume =>
        {
            var (physical, _, _) = await FindEntry(volume, await FindInode(volume, "data/sub"), "deep");
            var data = await volume.ReadBlock(physical, CancellationToken.None);
            data[volume.BlockSize - 1] ^= 0xff;
            await volume.WriteBlock(physical, data);
        });

        // act and assert - scan reports invalid directory block checksum and repair updates it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "DirectoryChecksum:");
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_BlockIsOutsideFileSystem_Then_RepairRemovesBlock(string image)
    {
        // arrange - create disk with ext partition and change first block of file to a block outside file system
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var invalidBlock = (await ReadSuperBlock(testCommandHelper, diskPath, tableType)).BlocksCount + 100;
        await ModifyInode(testCommandHelper, diskPath, "data/medium.bin", inode =>
        {
            if (inode.HasFlag(ExtInode.FlagExtents))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(inode.Block[(ExtExtentTree.HeaderSize + 8)..],
                    (uint)invalidBlock);
            }
            else
            {
                inode.SetBlockPointer(0, (uint)invalidBlock);
            }
        });

        // act and assert - scan reports block outside file system and repair removes it
        var scanReport = await AssertScanAndRepair(testCommandHelper, diskPath, tableType,
            image is Ext2Image or Ext3Image ? "BlockMap:" : "ExtentTree:");
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("InodeBlocks:"));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_BlocksCountIsWrong_Then_RepairFixesBlocksCount(string image)
    {
        // arrange - create disk with ext partition and change i_blocks of file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        await ModifyInode(testCommandHelper, diskPath, "data/small.txt",
            inode => inode.SetBlocks(inode.GetBlocks(false) + 8, false));

        // act and assert - scan reports wrong i_blocks and repair fixes it
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "InodeBlocks:");
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_HtreeIndexIsInvalid_Then_RepairClearsHtreeIndex(string image)
    {
        // arrange - create disk with ext partition and change info length of hashed directory index root of large
        // directory
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        await Modify(testCommandHelper, diskPath, async volume =>
        {
            var inodeNumber = await FindInode(volume, "data/large-dir");
            var inode = await volume.ReadInode(inodeNumber, CancellationToken.None);
            Assert.True(inode.HasFlag(ExtInode.FlagIndex));
            var list = await new ExtInodeBlockReader(volume, volume.ReadBlock).Read(inodeNumber, inode,
                CancellationToken.None);
            var root = list.Extents[0].Physical;
            var data = await volume.ReadBlock(root, CancellationToken.None);
            data[24 + 5] = 4;
            await volume.WriteBlock(root, data);
        });

        // act and assert - scan reports invalid hashed directory index and repair clears index
        await AssertScanAndRepair(testCommandHelper, diskPath, tableType, "HtreeIndex:");
        Assert.Equal(files, await ReadFiles(testCommandHelper, diskPath, tableType));
    }

    [Theory]
    [InlineData(Ext3Image)]
    [InlineData(Ext4Image)]
    public async Task When_JournalNeedsRecovery_Then_ScanReportsInfoAndRepairIsNotDone(string image)
    {
        // arrange - create disk with ext partition and set needs recovery flag
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        await UpdateSuperBlock(testCommandHelper, diskPath, tableType, data =>
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x60),
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x60)) | ExtFeatures.IncompatRecover));
        var partitionPath = GetPartitionPath(diskPath, tableType);
        var before = await testCommandHelper.ReadMediaData(diskPath);

        // act - scan and repair file system
        var (scanResult, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan reports journal needs recovery as info and repair isn't done
        Assert.True(scanResult.IsSuccess, scanResult.Error?.Message);
        Assert.True(scanReport.IsValid, string.Join(", ", scanReport.Issues));
        Assert.Contains(scanReport.Issues,
            x => x.Level == RecoveryIssueLevel.Info && x.Message.StartsWith("JournalNeedsRecovery:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.False(repairReport.IsValid);
        Assert.Contains(repairReport.Issues, x => x.Message.Contains("journal needs recovery"));
        Assert.False(repairReport.Written);
        Assert.Equal(before, await testCommandHelper.ReadMediaData(diskPath));
    }

    [Fact]
    public async Task When_FileSystemIsNotClean_Then_ScanReportsInfoAndRepairMarksFileSystemClean()
    {
        // arrange - create disk with ext2 partition and clear valid state
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, Ext2Image, tableType);
        await UpdateSuperBlock(testCommandHelper, diskPath, tableType, data =>
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x3a), 0));
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan reports file system isn't clean as info and repair marks it clean
        Assert.True(scanReport.IsValid, string.Join(", ", scanReport.Issues));
        Assert.Contains(scanReport.Issues,
            x => x.Level == RecoveryIssueLevel.Info && x.Message.StartsWith("NotClean:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.True(repairReport.Written);
        var superBlock = await ReadSuperBlock(testCommandHelper, diskPath, tableType);
        Assert.Equal(ExtSuperBlock.StateValid, superBlock.State);
        await AssertValid(testCommandHelper, partitionPath, diskPath, tableType);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_FilesUseSameBlock_Then_ScanAndRepairReportDuplicateBlocksNotFixed(string image)
    {
        // arrange - create disk with ext partition and change first block of file to first block of another file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        long block = 0;
        await Modify(testCommandHelper, diskPath, async volume =>
        {
            var inode = await ReadInode(volume, "data/medium.bin");
            block = inode.HasFlag(ExtInode.FlagExtents)
                ? BinaryPrimitives.ReadUInt32LittleEndian(inode.Block[(ExtExtentTree.HeaderSize + 8)..])
                : inode.GetBlockPointer(0);
        });
        await ModifyInode(testCommandHelper, diskPath, "data/block.bin", inode =>
        {
            if (inode.HasFlag(ExtInode.FlagExtents))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(inode.Block[(ExtExtentTree.HeaderSize + 8)..],
                    (uint)block);
            }
            else
            {
                inode.SetBlockPointer(0, (uint)block);
            }
        });
        var partitionPath = GetPartitionPath(diskPath, tableType);

        // act - scan and repair file system
        var (_, scanReport) = await Scan(testCommandHelper, partitionPath);
        var (repairResult, repairReport) = await Repair(testCommandHelper, partitionPath);

        // assert - scan and repair report duplicate blocks, which aren't fixed
        Assert.False(scanReport.IsValid);
        Assert.Contains(scanReport.Issues, x => x.Message.StartsWith("DuplicateBlocks:"));
        Assert.True(repairResult.IsSuccess, repairResult.Error?.Message);
        Assert.False(repairReport.IsValid);
        Assert.Contains(repairReport.Issues, x => x.Message.StartsWith("DuplicateBlocks:") && !x.Fixed);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_SalvagingFileSystem_Then_DirectoriesAndFilesAreSalvagedWithoutUaeMetadata(string image)
    {
        // arrange - create disk with ext partition
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - directories and files are salvaged as plain files, symbolic links are skipped
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.NotNull(report.Salvage);
        Assert.True(report.Salvage.RootBlockFound);
        Assert.Equal(Directories, report.Salvage.Directories);
        Assert.Equal(Files + 1, report.Salvage.Files);
        Assert.Equal(0, report.Salvage.Errors);
        Assert.Equal(0, report.Salvage.PartialFiles);
        Assert.Equal(2, report.Salvage.Skipped);
        AssertSalvagedFiles(outputPath, files);
        Assert.Empty(Directory.GetFiles(outputPath, "_UAEFSDB.___", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task When_SalvagingFileSystemWithDamagedPrimarySuperBlock_Then_BackupSuperBlockIsUsed()
    {
        // arrange - create disk with ext4 partition and clear primary superblock
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, Ext4Image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        await TestHelper.WriteData(testCommandHelper, diskPath, PartitionOffset + ExtSuperBlock.Offset,
            new byte[ExtSuperBlock.Size]);
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - directories and files are salvaged
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(report.Salvage.RootBlockFound);
        Assert.Equal(Files + 1, report.Salvage.Files);
        AssertSalvagedFiles(outputPath, files);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_SalvagingFileSystemWithLostDirectoryAndFile_Then_TheyAreSalvagedToLostDirectory(
        string image)
    {
        // arrange - create disk with ext partition and remove directory entries of a directory and a file
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, image, tableType);
        var files = await ReadFiles(testCommandHelper, diskPath, tableType);
        var directoryInode = await RemoveEntry(testCommandHelper, diskPath, "data/sub", "deep");
        var fileInode = await RemoveEntry(testCommandHelper, diskPath, "data", "block.bin");
        var outputPath = AddCleanupPath($"salvaged_{Guid.NewGuid()}");

        // act - salvage file system
        var (result, report) = await Salvage(testCommandHelper, GetPartitionPath(diskPath, tableType), outputPath);

        // assert - lost directory and file are salvaged to lost directory
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, report.Salvage.OrphanedDirectories);
        Assert.Equal(files["\\data\\sub\\deep\\big.bin"],
            HashFile(Path.Combine(outputPath, "Lost+Found", $"#{directoryInode}", "big.bin")));
        Assert.Equal(files["\\data\\block.bin"], HashFile(Path.Combine(outputPath, "Lost+Found", $"#{fileInode}")));
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, "MBR")]
    [InlineData(PartitionTableType.GuidPartitionTable, "GPT")]
    public async Task When_FullScanningDiskWithExtPartition_Then_FileSystemIsScanned(PartitionTableType tableType,
        string name)
    {
        // arrange - create disk with ext4 partition
        var testCommandHelper = new TestCommandHelper();
        var diskPath = await CreateExtDisk(testCommandHelper, Ext4Image, tableType);

        // act - full scan of disk
        var command = new FullScanCommand(new NullLogger<FullScanCommand>(), testCommandHelper, [], diskPath,
            _logPath);
        var (result, report) = await Execute(command);

        // assert - ext file system is scanned and valid
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Contains(report.Stats, x => x.Key == $"{name} partition #1 file system" && x.Value == "ext4");
        Assert.Contains(report.Stats, x => x.Key == $"{name} partition #1 result" && x.Value == "Valid");
    }

    [Fact]
    public async Task When_FullRepairingDiskWithDamagedExtPartition_Then_FileSystemIsRepaired()
    {
        // arrange - create disk with ext4 partition and clear primary superblock
        var testCommandHelper = new TestCommandHelper();
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var diskPath = await CreateExtDisk(testCommandHelper, Ext4Image, tableType);
        await TestHelper.WriteData(testCommandHelper, diskPath, PartitionOffset + ExtSuperBlock.Offset,
            new byte[ExtSuperBlock.Size]);

        // act - full repair of disk
        var command = new FullRepairCommand(new NullLogger<FullRepairCommand>(), testCommandHelper, [], diskPath,
            _logPath);
        var (result, report) = await Execute(command);

        // assert - ext file system is repaired
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, report.FileSystemsChecked);
        Assert.Contains(report.Stats, x => x.Key == "MBR partition #1 result" && x.Value == "Repaired");
        Assert.Contains(report.Issues, x => x.Message.StartsWith("MBR partition #1: SuperBlock:") && x.Fixed);
        await AssertValid(testCommandHelper, GetPartitionPath(diskPath, tableType), diskPath, tableType);
    }

    private string AddCleanupPath(string path)
    {
        _paths.Add(path);
        return path;
    }

    private static string GetPartitionPath(string diskPath, PartitionTableType tableType) =>
        Path.Combine(diskPath, tableType == PartitionTableType.MasterBootRecord ? "mbr" : "gpt", "1");

    private async Task<string> CreateExtDisk(TestCommandHelper testCommandHelper, string image,
        PartitionTableType tableType)
    {
        var data = ReadImage(image);
        var diskPath = AddCleanupPath($"ext_{Guid.NewGuid()}.img");
        await CreateDisk(testCommandHelper, diskPath, data.Length + 4 * 1024 * 1024, tableType, data);
        return diskPath;
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>
    /// Assert regular files read with DiscUtils are salvaged with same contents.
    /// </summary>
    private static void AssertSalvagedFiles(string outputPath, Dictionary<string, string> files)
    {
        var salvaged = 0;
        foreach (var (name, hash) in files.Where(x => x.Value != "directory"))
        {
            var path = Path.Combine(new[] { outputPath }.Concat(name.Split('\\')).ToArray());
            if (name.EndsWith("-link"))
            {
                Assert.False(File.Exists(path));
                continue;
            }

            Assert.Equal(hash, HashFile(path));
            salvaged++;
        }

        Assert.Equal(Files + 1, salvaged);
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
    /// Assert file system is valid scanning it again and checking it with resizer and e2fsck, if it's installed.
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

    /// <summary>
    /// Invert bytes at offset to corrupt data.
    /// </summary>
    private static async Task Corrupt(TestCommandHelper testCommandHelper, string path, long offset,
        int length = 4)
    {
        var data = await TestHelper.ReadData(testCommandHelper, path, offset, length);
        await TestHelper.WriteData(testCommandHelper, path, offset, data.Select(x => (byte)~x).ToArray());
    }

    /// <summary>
    /// Open ext file system in partition and run action with volume.
    /// </summary>
    private static async Task Modify(TestCommandHelper testCommandHelper, string diskPath,
        Func<ExtVolume, Task> action)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(diskPath)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var result = await ExtDoctorVolume.Open(stream, PartitionOffset, 0, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await action(result.Value.Volume);
    }

    /// <summary>
    /// Find directory entry with name in directory. Returns physical block, logical block and entry.
    /// </summary>
    private static async Task<(long Physical, long Logical, ExtDirectoryEntry Entry)> FindEntry(ExtVolume volume,
        uint directoryInode, string name)
    {
        var inode = await volume.ReadInode(directoryInode, CancellationToken.None);
        var list = await new ExtInodeBlockReader(volume, volume.ReadBlock).Read(directoryInode, inode,
            CancellationToken.None);
        var hasFileType = volume.SuperBlock.HasIncompat(ExtFeatures.IncompatFileType);
        foreach (var extent in list.Extents)
        {
            for (var i = 0L; i < extent.Length; i++)
            {
                var data = await volume.ReadBlock(extent.Physical + i, CancellationToken.None);
                var limit = volume.HasMetadataCsum && ExtDirectory.HasTail(data, volume.BlockSize)
                    ? volume.BlockSize - ExtDirectory.TailSize
                    : volume.BlockSize;
                var (entries, _) = ExtDirectoryEntries.Parse(data, 0, limit, volume.BlockSize, hasFileType);
                var entry = entries.FirstOrDefault(x => x.Inode != 0 && ExtDirectoryEntries.GetName(data, x) == name);
                if (entry.Inode != 0)
                {
                    return (extent.Physical + i, extent.Logical + i, entry);
                }
            }
        }

        throw new IOException($"Entry '{name}' not found in directory inode {directoryInode}");
    }

    private static async Task<uint> FindInode(ExtVolume volume, string path)
    {
        var inodeNumber = 2U;
        foreach (var name in path.Split('/'))
        {
            inodeNumber = (await FindEntry(volume, inodeNumber, name)).Entry.Inode;
        }

        return inodeNumber;
    }

    private static async Task<ExtInode> ReadInode(ExtVolume volume, string path) =>
        await volume.ReadInode(await FindInode(volume, path), CancellationToken.None);

    /// <summary>
    /// Modify inode of file or directory at path. Inode checksum is updated, if update checksum is true.
    /// </summary>
    private static async Task ModifyInode(TestCommandHelper testCommandHelper, string diskPath, string path,
        Action<ExtInode> modify, bool updateChecksum = true)
    {
        await Modify(testCommandHelper, diskPath, async volume =>
        {
            var inodeNumber = await FindInode(volume, path);
            var inode = await volume.ReadInode(inodeNumber, CancellationToken.None);
            modify(inode);
            if (updateChecksum && volume.HasMetadataCsum)
            {
                inode.UpdateChecksum(volume.CsumSeed, inodeNumber);
            }

            var (block, offset) = volume.GetInodeLocation(inodeNumber, volume.Groups);
            var data = await volume.ReadBlock(block, CancellationToken.None);
            Array.Copy(inode.Data, 0, data, offset, inode.Data.Length);
            await volume.WriteBlock(block, data);
        });
    }

    /// <summary>
    /// Remove directory entry with name in directory at path without changing inode it points to. Directory block
    /// checksum is updated. Returns inode number of removed entry.
    /// </summary>
    private static async Task<uint> RemoveEntry(TestCommandHelper testCommandHelper, string diskPath,
        string directoryPath, string name)
    {
        var inodeNumber = 0U;
        await Modify(testCommandHelper, diskPath, async volume =>
        {
            var directoryInode = await FindInode(volume, directoryPath);
            var (physical, _, entry) = await FindEntry(volume, directoryInode, name);
            inodeNumber = entry.Inode;
            var data = await volume.ReadBlock(physical, CancellationToken.None);
            ExtDirectoryEntries.Remove(data, volume.BlockSize, entry.PreviousOffset, entry.Offset);
            if (volume.HasMetadataCsum && ExtDirectory.HasTail(data, volume.BlockSize))
            {
                var directory = await volume.ReadInode(directoryInode, CancellationToken.None);
                ExtDirectory.UpdateTailChecksum(data, volume.BlockSize,
                    ExtInode.GetInodeSeed(volume.CsumSeed, directoryInode, directory.Generation));
            }

            await volume.WriteBlock(physical, data);
        });
        return inodeNumber;
    }
}

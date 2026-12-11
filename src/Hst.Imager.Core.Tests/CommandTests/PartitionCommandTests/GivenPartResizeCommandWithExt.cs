using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.FileSystems.Ext;
using Hst.Imager.Core.Helpers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartResizeCommandWithExt : ExtPartitionTestBase
{
    private const PartitionTableType TableType = PartitionTableType.MasterBootRecord;

    private static async Task<(string Path, byte[] Image)> CreateDisk(TestCommandHelper testCommandHelper,
        string imageName, long freeSpace = 0)
    {
        var path = $"{Guid.NewGuid()}.img";
        var image = ReadImage(imageName);
        await CreateDisk(testCommandHelper, path, StartSector * SectorSize + image.Length + freeSpace, TableType,
            image);
        return (path, image);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_ShrinkingPartitionToHalfSize_Then_FileSystemIsShrunkAndFilesAreKept(string imageName)
    {
        // arrange - disk with partition with ext file system with files at end
        using var testCommandHelper = new TestCommandHelper();
        var (path, image) = await CreateDisk(testCommandHelper, imageName);
        var files = await ReadFiles(testCommandHelper, path, TableType);
        var newSize = image.Length / 2L;

        // act - shrink partition to half size
        var result = await Resize(testCommandHelper, path, TableType, newSize);

        // assert - partition and file system are shrunk and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
        Assert.Equal(StartSector + newSize / SectorSize - 1, endSector);
        Assert.Equal(StartSector, startSector);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        Assert.Equal(newSize, superBlock.BlocksCount * superBlock.BlockSize);
        await CheckFileSystem(testCommandHelper, path, TableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, TableType));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_ShrinkingLastBlockGroup_Then_BlocksAreRelocatedAndFilesAreKept(string imageName)
    {
        // arrange - disk with partition with ext file system with files at end
        using var testCommandHelper = new TestCommandHelper();
        var (path, image) = await CreateDisk(testCommandHelper, imageName);
        var files = await ReadFiles(testCommandHelper, path, TableType);
        var oldSuperBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        var newSize = image.Length - oldSuperBlock.BlocksPerGroup / 2L * oldSuperBlock.BlockSize;

        // act - shrink partition by half a block group
        var result = await Resize(testCommandHelper, path, TableType, newSize);

        // assert - file system is shrunk, number of block groups and inodes are not changed and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        Assert.Equal(newSize, superBlock.BlocksCount * superBlock.BlockSize);
        Assert.Equal(oldSuperBlock.InodesCount, superBlock.InodesCount);
        await CheckFileSystem(testCommandHelper, path, TableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, TableType));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_ShrinkingToSizeWithTooSmallLastBlockGroup_Then_FileSystemIsSmallerThanPartition(
        string imageName)
    {
        // arrange - disk with partition with ext file system with files at end
        using var testCommandHelper = new TestCommandHelper();
        var (path, image) = await CreateDisk(testCommandHelper, imageName);
        var files = await ReadFiles(testCommandHelper, path, TableType);
        var oldSuperBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        var blockSize = oldSuperBlock.BlockSize;
        var groupsSize = (oldSuperBlock.FirstDataBlock + oldSuperBlock.BlocksPerGroup * 3L) * blockSize;
        var newSize = groupsSize + 10L * blockSize;

        // act - shrink partition to 3 block groups and 10 blocks
        var result = await Resize(testCommandHelper, path, TableType, newSize);

        // assert - partition is shrunk to new size and file system is shrunk to 3 block groups, as last block group
        // with 10 blocks is too small
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
        Assert.Equal(newSize / SectorSize, endSector - startSector + 1);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        Assert.Equal(groupsSize, superBlock.BlocksCount * blockSize);
        Assert.Equal(oldSuperBlock.InodesPerGroup * 3, superBlock.InodesCount);
        await CheckFileSystem(testCommandHelper, path, TableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, TableType));
        Assert.True(newSize < image.Length);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_ShrinkingPartitionToLessThanMinSize_Then_ErrorIsReturnedAndDiskIsNotChanged(
        string imageName)
    {
        // arrange - disk with partition with ext file system and min size
        using var testCommandHelper = new TestCommandHelper();
        var (path, _) = await CreateDisk(testCommandHelper, imageName);
        var minSize = await GetMinSize(testCommandHelper, path, TableType);
        var disk = await ReadDisk(testCommandHelper, path);

        // act - shrink partition to less than min size
        var result = await Resize(testCommandHelper, path, TableType, minSize - 64 * 1024);

        // assert - error is returned with min size and disk is not changed
        Assert.True(result.IsFaulted);
        Assert.Contains($"Min size of partition number '1' is", result.Error.Message);
        Assert.Contains($"({minSize} bytes)", result.Error.Message);
        Assert.Equal(disk, await ReadDisk(testCommandHelper, path));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_DryRunShrinkingAndExpandingPartition_Then_DiskIsNotChanged(string imageName)
    {
        // arrange - disk with partition with ext file system and free space after partition
        using var testCommandHelper = new TestCommandHelper();
        var (path, image) = await CreateDisk(testCommandHelper, imageName, 32 * 1024 * 1024);
        var disk = await ReadDisk(testCommandHelper, path);

        // act - dry run shrinking and expanding partition
        var shrinkResult = await Resize(testCommandHelper, path, TableType, image.Length / 2, dryRun: true);
        var expandResult = await Resize(testCommandHelper, path, TableType, 0, dryRun: true);

        // assert - disk is not changed
        Assert.True(shrinkResult.IsSuccess, shrinkResult.Error?.Message);
        Assert.True(expandResult.IsSuccess, expandResult.Error?.Message);
        Assert.Equal(disk, await ReadDisk(testCommandHelper, path));
    }

    [Theory]
    [InlineData("resize-ext3.img", PartitionTableType.MasterBootRecord)]
    [InlineData("resize-ext4.img", PartitionTableType.GuidPartitionTable)]
    public async Task When_ExpandingPartitionWithSizeZero_Then_PartitionUsesFreeSpaceAfterIt(string imageName,
        PartitionTableType tableType)
    {
        // arrange - disk with partition with ext file system and 50 MB free space after partition
        var path = $"{Guid.NewGuid()}.img";
        var image = ReadImage(imageName);
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, StartSector * SectorSize + image.Length + 50 * 1024 * 1024,
            tableType, image);
        var files = await ReadFiles(testCommandHelper, path, tableType);

        // act - expand partition to use all free space
        var result = await Resize(testCommandHelper, path, tableType, 0);

        // assert - partition is expanded to end of disk and file system is expanded
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        var partitionSize = (endSector - startSector + 1) * SectorSize;
        Assert.True(partitionSize >= image.Length + 49 * 1024 * 1024);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, tableType);
        Assert.True(superBlock.BlocksCount * superBlock.BlockSize > image.Length);
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, tableType));
    }

    [Theory]
    [InlineData("resize-ext2.img", 1024)]
    [InlineData("resize-ext4.img", 1024)]
    [InlineData("resize-ext3.img", 8192)]
    [InlineData("resize-ext4-nocsum.img", 8192)]
    public async Task When_ShrinkingPartitionWithNewStartSector_Then_PartitionIsMovedAndShrunk(string imageName,
        long newStartSector)
    {
        // arrange - disk with partition with ext file system with files at end
        using var testCommandHelper = new TestCommandHelper();
        var (path, image) = await CreateDisk(testCommandHelper, imageName);
        var files = await ReadFiles(testCommandHelper, path, TableType);
        var newSize = image.Length / 2L;

        // act - shrink partition to half size and move it
        var result = await Resize(testCommandHelper, path, TableType, newSize, newStartSector);

        // assert - partition is moved and shrunk and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
        Assert.Equal(newStartSector, startSector);
        Assert.Equal(newStartSector + newSize / SectorSize - 1, endSector);
        await CheckFileSystem(testCommandHelper, path, TableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, TableType));
    }

    [Theory]
    [InlineData("resize-ext2.img")]
    [InlineData("resize-ext4.img")]
    public async Task When_ExpandingPartitionWithNewStartSector_Then_PartitionIsMovedAndExpanded(string imageName)
    {
        // arrange - disk with partition with ext file system and free space after partition
        using var testCommandHelper = new TestCommandHelper();
        var (path, image) = await CreateDisk(testCommandHelper, imageName, 160 * 1024 * 1024);
        var files = await ReadFiles(testCommandHelper, path, TableType);
        var newSize = image.Length * 2L;
        const long newStartSector = 4096;

        // act - expand partition to double size and move it forward
        var result = await Resize(testCommandHelper, path, TableType, newSize, newStartSector);

        // assert - partition is moved and expanded and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, TableType);
        Assert.Equal(newStartSector, startSector);
        Assert.Equal(newStartSector + newSize / SectorSize - 1, endSector);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        Assert.Equal(newSize, superBlock.BlocksCount * superBlock.BlockSize);
        await CheckFileSystem(testCommandHelper, path, TableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, TableType));
    }

    [Fact]
    public async Task When_ExpandingAndShrinkingChangesGroupDescriptorBlocks_Then_ReservedGdtBlocksAreUsedAndFreed()
    {
        // arrange - disk with partition with ext2 file system with 1 KB blocks, which has 32 group descriptors
        // per block and 4 block groups
        const long expandedSize = 300 * 1024 * 1024;
        using var testCommandHelper = new TestCommandHelper();
        var (path, _) = await CreateDisk(testCommandHelper, "resize-ext2.img", expandedSize);
        var files = await ReadFiles(testCommandHelper, path, TableType);
        var oldSuperBlock = await ReadSuperBlock(testCommandHelper, path, TableType);

        // act - expand partition to 300 MB with 38 block groups, which requires 2 group descriptor blocks
        var expandResult = await Resize(testCommandHelper, path, TableType, expandedSize);

        // assert - file system is expanded using a reserved group descriptor table block and files are kept
        Assert.True(expandResult.IsSuccess, expandResult.Error?.Message);
        var expandedSuperBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        Assert.Equal(expandedSize, expandedSuperBlock.BlocksCount * expandedSuperBlock.BlockSize);
        Assert.Equal(oldSuperBlock.ReservedGdtBlocks - 1, expandedSuperBlock.ReservedGdtBlocks);
        await CheckFileSystem(testCommandHelper, path, TableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, TableType));

        // act - shrink partition to min size, which requires 1 group descriptor block
        var minSize = await GetMinSize(testCommandHelper, path, TableType);
        var shrinkResult = await Resize(testCommandHelper, path, TableType, minSize);

        // assert - file system is shrunk freeing group descriptor block as reserved group descriptor table block
        Assert.True(shrinkResult.IsSuccess, shrinkResult.Error?.Message);
        var shrunkSuperBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        Assert.Equal(minSize, shrunkSuperBlock.BlocksCount * shrunkSuperBlock.BlockSize);
        Assert.Equal(oldSuperBlock.ReservedGdtBlocks, shrunkSuperBlock.ReservedGdtBlocks);
        await CheckFileSystem(testCommandHelper, path, TableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, TableType));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_CalculatingMinSize_Then_PartitionCanBeShrunkToMinSize(string imageName)
    {
        // arrange - disk with partition with ext file system with files at end
        using var testCommandHelper = new TestCommandHelper();
        var (path, image) = await CreateDisk(testCommandHelper, imageName);

        // act - calculate min size with part min size command
        var minSizeCommand = new PartMinSizeCommand(new NullLogger<PartMinSizeCommand>(), testCommandHelper, [],
            TableType, path, 1);
        var minSizeResult = await minSizeCommand.Execute(CancellationToken.None);

        // assert - min size is less than partition size, partition can be shrunk to min size, but not further
        Assert.True(minSizeResult.IsSuccess, minSizeResult.Error?.Message);
        Assert.True(minSizeCommand.MinSize < image.Length);
        var result = await Resize(testCommandHelper, path, TableType, minSizeCommand.MinSize);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await CheckFileSystem(testCommandHelper, path, TableType);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        var smallerResult = await Resize(testCommandHelper, path, TableType,
            minSizeCommand.MinSize - superBlock.BlocksPerGroup * (long)superBlock.BlockSize);
        Assert.True(smallerResult.IsFaulted);
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_GettingMaxSize_Then_MaxSizeIsLimitedByReservedGroupDescriptorTableBlocks(
        string imageName)
    {
        // arrange - disk with partition with ext file system
        using var testCommandHelper = new TestCommandHelper();
        var (path, _) = await CreateDisk(testCommandHelper, imageName);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, TableType);
        var groupCount = (superBlock.BlocksCount - superBlock.FirstDataBlock + superBlock.BlocksPerGroup - 1) /
                         superBlock.BlocksPerGroup;
        var descriptorsPerBlock = superBlock.BlockSize / superBlock.DescriptorSize;
        var descriptorBlocks = (groupCount + descriptorsPerBlock - 1) / descriptorsPerBlock;
        var maxGroups = (descriptorBlocks + superBlock.ReservedGdtBlocks) * descriptorsPerBlock;
        var expectedMaxSize = Math.Min(superBlock.FirstDataBlock + maxGroups * superBlock.BlocksPerGroup,
            uint.MaxValue) * superBlock.BlockSize;

        // act - get max size
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var result = await ExtResizer.GetMaxSize(stream, StartSector * SectorSize, CancellationToken.None);

        // assert - max size is limited by number of groups, reserved group descriptor table blocks can describe
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(expectedMaxSize, result.Value);
    }

    [Theory]
    [InlineData("needs recovery")]
    [InlineData("not clean")]
    [InlineData("errors")]
    [InlineData("orphans")]
    [InlineData("bigalloc")]
    [InlineData("meta_bg")]
    [InlineData("inline_data")]
    public async Task When_ResizingUnsupportedFileSystem_Then_ErrorIsReturnedAndDiskIsNotChanged(string state)
    {
        // arrange - disk with partition with ext4 file system with unsupported state or feature
        using var testCommandHelper = new TestCommandHelper();
        var (path, image) = await CreateDisk(testCommandHelper, "resize-ext4.img", 32 * 1024 * 1024);
        await UpdateSuperBlock(testCommandHelper, path, TableType, superBlock =>
        {
            var stateFlags = BinaryPrimitives.ReadUInt16LittleEndian(superBlock.AsSpan(0x3a));
            var incompat = BinaryPrimitives.ReadUInt32LittleEndian(superBlock.AsSpan(0x60));
            var roCompat = BinaryPrimitives.ReadUInt32LittleEndian(superBlock.AsSpan(0x64));
            switch (state)
            {
                case "needs recovery":
                    incompat |= ExtFeatures.IncompatRecover;
                    break;
                case "not clean":
                    stateFlags &= unchecked((ushort)~ExtSuperBlock.StateValid);
                    break;
                case "errors":
                    stateFlags |= ExtSuperBlock.StateErrors;
                    break;
                case "orphans":
                    BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0xe8), 20);
                    break;
                case "bigalloc":
                    roCompat |= ExtFeatures.RoCompatBigAlloc;
                    break;
                case "meta_bg":
                    incompat |= ExtFeatures.IncompatMetaBg;
                    break;
                case "inline_data":
                    incompat |= ExtFeatures.IncompatInlineData;
                    break;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(superBlock.AsSpan(0x3a), stateFlags);
            BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x60), incompat);
            BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x64), roCompat);
        });
        var disk = await ReadDisk(testCommandHelper, path);

        // act - shrink and expand partition
        var shrinkResult = await Resize(testCommandHelper, path, TableType, image.Length / 2);
        var expandResult = await Resize(testCommandHelper, path, TableType, image.Length + 16 * 1024 * 1024);

        // assert - errors are returned and disk is not changed
        Assert.True(shrinkResult.IsFaulted);
        Assert.True(expandResult.IsFaulted);
        Assert.Equal(disk, await ReadDisk(testCommandHelper, path));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_ShrinkingPartitionToMinSize_Then_BlocksAndInodesAreRelocatedAndFilesAreKept(
        string imageName)
    {
        // arrange - disk with partition with ext file system with files at end
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        var image = ReadImage(imageName);
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, StartSector * SectorSize + image.Length, tableType, image);
        var files = await ReadFiles(testCommandHelper, path, tableType);
        var oldSuperBlock = await ReadSuperBlock(testCommandHelper, path, tableType);
        var minSize = await GetMinSize(testCommandHelper, path, tableType);

        // act - shrink partition to min size
        var result = await Resize(testCommandHelper, path, tableType, minSize);

        // assert - partition and file system are shrunk, block groups are removed and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(minSize < image.Length / 2);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + minSize / SectorSize - 1, endSector);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, tableType);
        Assert.Equal(minSize, superBlock.BlocksCount * superBlock.BlockSize);
        Assert.True(superBlock.InodesCount < oldSuperBlock.InodesCount);
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, tableType));
    }

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_ExpandingPartition_Then_BlockGroupsAreAddedAndFilesAreKept(string imageName)
    {
        // arrange - disk with partition with ext file system and free space after partition
        const PartitionTableType tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        var image = ReadImage(imageName);
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, StartSector * SectorSize + image.Length * 3L, tableType, image);
        var files = await ReadFiles(testCommandHelper, path, tableType);
        var oldSuperBlock = await ReadSuperBlock(testCommandHelper, path, tableType);
        var newSize = image.Length * 2L;

        // act - expand partition to double size
        var result = await Resize(testCommandHelper, path, tableType, newSize);

        // assert - partition and file system are expanded, block groups are added and files are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal(StartSector + newSize / SectorSize - 1, endSector);
        var superBlock = await ReadSuperBlock(testCommandHelper, path, tableType);
        Assert.Equal(newSize, superBlock.BlocksCount * superBlock.BlockSize);
        Assert.Equal(oldSuperBlock.InodesCount * 2, superBlock.InodesCount);
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(files, await ReadFiles(testCommandHelper, path, tableType));
    }
}

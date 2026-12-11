using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.FileSystems.Ext;
using Xunit;

namespace Hst.Imager.Core.Tests.FileSystemTests.Ext;

public class GivenExtExtentTree
{
    private static List<ExtExtent> CreateExtents(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new ExtExtent(i * 10L, 1000 + i * 20L, 5, i % 3 == 0))
            .ToList();

    [Theory]
    [InlineData(0, 1024, 0)]
    [InlineData(4, 1024, 0)]
    [InlineData(5, 1024, 1)]
    [InlineData(84 * 4, 1024, 4)]
    [InlineData(84 * 4 + 1, 1024, 6)]
    [InlineData(340 * 4, 4096, 4)]
    [InlineData(340 * 5, 4096, 6)]
    public void When_GettingTreeBlocks_Then_LeafAndIndexBlocksAreCounted(int extents, int blockSize,
        int expectedTreeBlocks)
    {
        // act - get number of tree blocks for extents
        var treeBlocks = ExtExtentTree.GetTreeBlocks(extents, blockSize);

        // assert - tree blocks are leaf blocks and index blocks, root in inode has up to 4 entries
        Assert.Equal(expectedTreeBlocks, treeBlocks);
    }

    [Fact]
    public void When_MergingExtents_Then_ContiguousExtentsWithSameStateAreMerged()
    {
        // arrange - contiguous extents, an uninitialized extent and a logical gap
        var extents = new List<ExtExtent>
        {
            new(0, 100, 10, false),
            new(10, 110, 5, false),
            new(15, 115, 5, true),
            new(20, 120, 5, true),
            new(30, 125, 5, true),
            new(35, 300, 5, true)
        };

        // act - merge extents
        var merged = ExtExtentTree.Merge(extents);

        // assert - only contiguous extents with same initialized state are merged
        Assert.Equal(new List<ExtExtent>
        {
            new(0, 100, 15, false),
            new(15, 115, 10, true),
            new(30, 125, 5, true),
            new(35, 300, 5, true)
        }, merged);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(84 * 4 + 1)]
    [InlineData(84 * 84 * 4 + 1)]
    public async Task When_BuildingAndReadingExtentTree_Then_ExtentsAndTreeBlocksAreRead(int extentCount)
    {
        // arrange - extents and tree blocks in a file system with 1 KB blocks and metadata checksums
        const int blockSize = 1024;
        var extents = CreateExtents(extentCount);
        var treeBlocks = Enumerable.Range(0, ExtExtentTree.GetTreeBlocks(extentCount, blockSize))
            .Select(i => 100000L + i).ToList();
        var lastBlock = Math.Max(extents[^1].Physical + extents[^1].Length, 100000L + treeBlocks.Count);
        var volume = await CreateVolume(blockSize, lastBlock + 1);
        var inode = new ExtInode(new byte[256]);
        BinaryPrimitives.WriteUInt32LittleEndian(inode.Data.AsSpan(0x64), 7);
        var seed = ExtInode.GetInodeSeed(volume.CsumSeed, 12, inode.Generation);

        // act - build extent tree, write tree blocks and read extent tree
        var (root, nodes) = ExtExtentTree.Build(extents, treeBlocks, blockSize, true, seed);
        root.CopyTo(inode.Block);
        foreach (var (block, data) in nodes)
        {
            await volume.WriteBlock(block, data);
        }

        var readExtents = new List<ExtExtent>();
        var readTreeBlocks = new List<long>();
        var result = await ExtExtentTree.Read(volume, 12, inode, readExtents, readTreeBlocks,
            CancellationToken.None);

        // assert - extents and tree blocks are read with valid checksums
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(extents, readExtents);
        Assert.Equal(treeBlocks.Order(), readTreeBlocks.Order());
    }

    /// <summary>
    /// Create volume with ext4 superblock with metadata_csum and 64bit features and one group descriptor block.
    /// </summary>
    private static async Task<ExtVolume> CreateVolume(int blockSize, long blocksCount)
    {
        const uint blocksPerGroup = 8192;
        const uint inodesPerGroup = 16;
        var firstDataBlock = blockSize == 1024 ? 1U : 0U;
        var groupCount = (uint)((blocksCount - firstDataBlock + blocksPerGroup - 1) / blocksPerGroup);
        var descriptorBlocks = (groupCount * 64 + blockSize - 1) / blockSize;
        var superBlock = new byte[ExtSuperBlock.Size];
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x0), groupCount * inodesPerGroup);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x4), (uint)blocksCount);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x14), firstDataBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x18), (uint)(blockSize / 2048));
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x1c), (uint)(blockSize / 2048));
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x20), blocksPerGroup);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x24), blocksPerGroup);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x28), inodesPerGroup);
        BinaryPrimitives.WriteUInt16LittleEndian(superBlock.AsSpan(0x38), ExtSuperBlock.MagicValue);
        BinaryPrimitives.WriteUInt16LittleEndian(superBlock.AsSpan(0x3a), ExtSuperBlock.StateValid);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x4c), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x54), 11);
        BinaryPrimitives.WriteUInt16LittleEndian(superBlock.AsSpan(0x58), 256);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x60),
            ExtFeatures.IncompatExtents | ExtFeatures.Incompat64Bit);
        BinaryPrimitives.WriteUInt32LittleEndian(superBlock.AsSpan(0x64), ExtFeatures.RoCompatMetadataCsum);
        new Random(1).NextBytes(superBlock.AsSpan(0x68, 16));
        BinaryPrimitives.WriteUInt16LittleEndian(superBlock.AsSpan(0xfe), 64);
        var extSuperBlock = new ExtSuperBlock(superBlock);
        extSuperBlock.UpdateChecksum();

        var stream = new MemoryStream(new byte[blocksCount * blockSize]);
        stream.Seek(ExtSuperBlock.Offset, SeekOrigin.Begin);
        await stream.WriteAsync(superBlock);

        // group descriptors with valid checksums and tables in first blocks after group descriptors
        var descriptors = new byte[descriptorBlocks * blockSize];
        var volumeForChecksums = await ReadVolumeWithoutDescriptors(stream);
        for (var group = 0U; group < groupCount; group++)
        {
            var descriptor = new ExtGroupDescriptor(new byte[64])
            {
                BlockBitmap = firstDataBlock + 1 + descriptorBlocks,
                InodeBitmap = firstDataBlock + 2 + descriptorBlocks,
                InodeTable = firstDataBlock + 3 + descriptorBlocks
            };
            descriptor.Checksum = volumeForChecksums(group, descriptor);
            descriptor.Data.CopyTo(descriptors, (int)group * 64);
        }

        stream.Seek((firstDataBlock + 1L) * blockSize, SeekOrigin.Begin);
        await stream.WriteAsync(descriptors);

        var result = await ExtVolume.Read(stream, 0, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    /// <summary>
    /// Calculate group descriptor checksums like ext volume with metadata_csum, which uses crc32c of seed, group
    /// number and group descriptor with checksum set to zero.
    /// </summary>
    private static async Task<Func<uint, ExtGroupDescriptor, ushort>> ReadVolumeWithoutDescriptors(Stream stream)
    {
        var superBlock = (await ExtVolume.ReadSuperBlock(stream, 0, CancellationToken.None)).Value;
        return (group, descriptor) =>
        {
            var data = (byte[])descriptor.Data.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x1e), 0);
            var crc = ExtCrc.Crc32C(superBlock.CsumSeed, group);
            return (ushort)(ExtCrc.Crc32C(crc, data) & 0xffff);
        };
    }
}

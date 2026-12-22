using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Writing resize inode, inode tables, bitmaps, group descriptor tables and superblocks.
/// </summary>
public static partial class ExtResizer
{
    /// <summary>
    /// Rebuild resize inode for layout, which has a double indirect block with reserved group descriptor table
    /// blocks as indirect blocks, which have block numbers of their backups in groups with superblock backups.
    /// </summary>
    private static async Task RebuildResizeInode(ExtVolume volume, ExtInode inode, long doubleIndirectBlock,
        Layout layout)
    {
        var blockSize = volume.BlockSize;
        var pointersPerBlock = (uint)(blockSize / 4);
        var doubleIndirect = new byte[blockSize];
        var blocks = 1L;
        for (var reserved = 0U; reserved < layout.ReservedGdtBlocks; reserved++)
        {
            var offset = (layout.DescriptorBlocks + reserved) % pointersPerBlock;
            var gdtBlock = volume.FirstDataBlock + 1L + layout.DescriptorBlocks + reserved;
            BinaryPrimitives.WriteUInt32LittleEndian(doubleIndirect.AsSpan((int)offset * 4), (uint)gdtBlock);
            blocks++;

            var indirect = new byte[blockSize];
            var index = 0;
            for (var group = 1U; group < layout.GroupCount; group++)
            {
                if (!volume.HasSuper(group))
                {
                    continue;
                }

                BinaryPrimitives.WriteUInt32LittleEndian(indirect.AsSpan(index++ * 4),
                    (uint)(gdtBlock + (long)group * volume.BlocksPerGroup));
                blocks++;
            }

            await volume.WriteBlock(gdtBlock, indirect);
        }

        await volume.WriteBlock(doubleIndirectBlock, doubleIndirect);

        for (var i = 0; i < ExtInode.BlockSize / 4; i++)
        {
            inode.SetBlockPointer(i, 0);
        }

        inode.SetBlockPointer(ExtInode.DoubleIndirectBlock, (uint)doubleIndirectBlock);
        inode.SetBlocks(blocks * inode.GetBlocksPerFileSystemBlock(volume.HasHugeFile, blockSize),
            volume.HasHugeFile);
    }

    private static async Task<byte[]> GetInodeTableBlock(ExtVolume volume, long block,
        Dictionary<long, byte[]> inodeTableBlocks)
    {
        if (!inodeTableBlocks.TryGetValue(block, out var data))
        {
            data = await volume.ReadBlock(block, CancellationToken.None);
            inodeTableBlocks[block] = data;
        }

        return data;
    }

    /// <summary>
    /// Zero inodes from start to end index in inode table of group.
    /// </summary>
    private static async Task ZeroInodes(ExtVolume volume, IReadOnlyList<ExtGroupDescriptor> groups, uint group,
        long start, long end, Dictionary<long, byte[]> inodeTableBlocks)
    {
        for (var index = start; index < end; index++)
        {
            var (block, offset) = volume.GetInodeLocation((uint)(group * volume.InodesPerGroup + index + 1), groups);
            var data = await GetInodeTableBlock(volume, block, inodeTableBlocks);
            Array.Clear(data, offset, volume.InodeSize);
        }
    }

    /// <summary>
    /// Write inodes with updated checksums to inode tables.
    /// </summary>
    private static async Task WriteInodes(ExtVolume volume, IReadOnlyList<ExtGroupDescriptor> groups,
        IEnumerable<(uint InodeNumber, ExtInode Inode)> inodes, Dictionary<long, byte[]> inodeTableBlocks)
    {
        foreach (var (inodeNumber, inode) in inodes)
        {
            if (volume.HasMetadataCsum)
            {
                inode.UpdateChecksum(volume.CsumSeed, inodeNumber);
            }

            var (block, offset) = volume.GetInodeLocation(inodeNumber, groups);
            var data = await GetInodeTableBlock(volume, block, inodeTableBlocks);
            Array.Copy(inode.Data, 0, data, offset, volume.InodeSize);
        }

        foreach (var (block, data) in inodeTableBlocks.OrderBy(x => x.Key))
        {
            await volume.WriteBlock(block, data);
        }
    }

    /// <summary>
    /// Write block bitmap of group, update free blocks count and checksum of block bitmap in group descriptor.
    /// Bits after last block of file system and after blocks per group are set.
    /// </summary>
    private static async Task WriteBlockBitmap(ExtVolume volume, ExtGroupDescriptor descriptor, uint group,
        ExtBitmap usedBlocks, long blocksCount)
    {
        var blockSize = volume.BlockSize;
        var start = volume.GetGroupFirstBlock(group);
        var count = volume.GetGroupBlocks(group, blocksCount);
        var data = new byte[blockSize];
        usedBlocks.CopyTo(start, count, data);
        SetPadding(data, count);

        descriptor.FreeBlocksCount = (uint)(count - usedBlocks.CountSet(start, start + count));
        descriptor.Flags &= unchecked((ushort)~ExtGroupDescriptor.FlagBlockUninit);
        if (volume.HasMetadataCsum)
        {
            descriptor.SetBlockBitmapChecksum(
                volume.CalculateBitmapChecksum(data.AsSpan(0, (int)(volume.BlocksPerGroup / 8))));
        }

        await volume.WriteBlock(descriptor.BlockBitmap, data);
    }

    /// <summary>
    /// Write inode bitmap of group, update free inodes count and checksum of inode bitmap in group descriptor.
    /// Bits after inodes per group are set.
    /// </summary>
    private static async Task WriteInodeBitmap(ExtVolume volume, ExtGroupDescriptor descriptor, uint group,
        ExtBitmap usedInodes)
    {
        var inodesPerGroup = volume.InodesPerGroup;
        var start = (long)group * inodesPerGroup;
        var data = new byte[volume.BlockSize];
        usedInodes.CopyTo(start, inodesPerGroup, data);
        SetPadding(data, inodesPerGroup);

        descriptor.FreeInodesCount = (uint)(inodesPerGroup - usedInodes.CountSet(start, start + inodesPerGroup));
        if (volume.HasMetadataCsum)
        {
            descriptor.SetInodeBitmapChecksum(
                volume.CalculateBitmapChecksum(data.AsSpan(0, (int)(inodesPerGroup / 8))));
        }

        await volume.WriteBlock(descriptor.InodeBitmap, data);
    }

    private static void SetPadding(byte[] data, long count)
    {
        for (var bit = count; bit < data.Length * 8L; bit++)
        {
            if ((bit & 7) == 0 && bit + 8 <= data.Length * 8L)
            {
                data[bit >> 3] = 0xff;
                bit += 7;
                continue;
            }

            data[bit >> 3] |= (byte)(1 << (int)(bit & 7));
        }
    }

    /// <summary>
    /// Write group descriptor tables and superblocks for layout. Backups are written before primary superblock,
    /// which is written last.
    /// </summary>
    private static async Task WriteMetadata(ExtVolume volume, Layout layout, IReadOnlyList<ExtGroupDescriptor> groups,
        ExtSuperBlock superBlock)
    {
        long freeBlocks = 0;
        long freeInodes = 0;
        for (var group = 0U; group < groups.Count; group++)
        {
            var descriptor = groups[(int)group];
            if (volume.HasGroupDescCsum)
            {
                descriptor.Checksum = volume.CalculateGroupChecksum(group, descriptor);
            }

            freeBlocks += descriptor.FreeBlocksCount;
            freeInodes += descriptor.FreeInodesCount;
        }

        var reservedPercent = superBlock.ReservedBlocksCount * 100.0 / superBlock.BlocksCount;
        superBlock.ReservedBlocksCount = (long)(reservedPercent * layout.BlocksCount / 100.0);
        superBlock.BlocksCount = layout.BlocksCount;
        superBlock.InodesCount = layout.GroupCount * volume.InodesPerGroup;
        superBlock.FreeBlocksCount = freeBlocks;
        superBlock.FreeInodesCount = (uint)freeInodes;
        superBlock.ReservedGdtBlocks = (ushort)layout.ReservedGdtBlocks;
        superBlock.OverheadClusters = 0;

        for (var group = 1U; group < layout.GroupCount; group++)
        {
            if (!volume.HasSuper(group))
            {
                continue;
            }

            await volume.WriteGroupDescriptors(groups, volume.GetGroupFirstBlock(group) + 1,
                layout.DescriptorBlocks);
            await volume.WriteSuperBlock(superBlock, group);
        }

        await volume.WriteGroupDescriptors(groups, volume.FirstDataBlock + 1L, layout.DescriptorBlocks);
        await volume.WriteSuperBlock(superBlock, 0);
    }
}

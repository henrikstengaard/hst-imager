using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Resizes ext2, ext3 and ext4 file systems offline like resize2fs. Expanding adds block groups using reserved group
/// descriptor table blocks of resize inode for a larger group descriptor table. Shrinking relocates blocks after
/// new end and inodes in removed block groups, updates extent trees, block maps, extended attribute blocks and
/// directory entries, and removes block groups. Moving ext file systems doesn't require any changes, as ext doesn't
/// store its position.
/// </summary>
public static partial class ExtResizer
{
    private const int CopyChunkSize = 1024 * 1024;
    private const int MinLastGroupDataBlocks = 50;
    private const uint OrphanBlockMagic = 0x0b10ca04;
    private const int OrphanBlockTailSize = 8;

    /// <summary>
    /// Layout of resized file system.
    /// </summary>
    private record Layout(long BlocksCount, uint GroupCount, uint DescriptorBlocks, uint ReservedGdtBlocks);

    /// <summary>
    /// Plan for shrinking file system. Relocations are sorted by old block and map blocks after new end to free
    /// blocks before new end. Inode map has new inode numbers of inodes in removed groups. Extent trees of inodes
    /// with relocated blocks are rebuilt with tree blocks before new end.
    /// </summary>
    private class ShrinkPlan(Layout layout)
    {
        public Layout Layout { get; } = layout;
        public List<(long Old, long New, long Count)> Relocations { get; } = [];
        public Dictionary<uint, uint> InodeMap { get; } = new();
        public Dictionary<uint, TreeRebuild> TreeRebuilds { get; } = new();
        public List<(long Start, long Count)> Allocated { get; } = [];
        public List<long> FreedBlocks { get; } = [];

        public long RelocatedBlocks => Relocations.Sum(x => x.Count);

        public long Map(long block) => ExtResizer.Map(Relocations, block);

        public uint MapInode(uint inode) => InodeMap.GetValueOrDefault(inode, inode);
    }

    private record TreeRebuild(List<ExtExtent> Extents, List<long> TreeBlocks, int OldTreeBlocks);

    /// <summary>
    /// Allocates free blocks from start to end in increasing order. Blocks freed by resize aren't allocated, so
    /// file system isn't damaged until metadata is updated.
    /// </summary>
    private class BlockAllocator(ExtBitmap usedBlocks, long start, long end)
    {
        private long _cursor = start;

        public bool TryAllocate(long count, List<(long Start, long Count)> runs)
        {
            while (count > 0)
            {
                var block = usedBlocks.NextClear(_cursor, end);
                if (block < 0)
                {
                    return false;
                }

                var used = usedBlocks.NextSet(block, Math.Min(end, block + count));
                var length = (used < 0 ? Math.Min(end, block + count) : used) - block;
                runs.Add((block, length));
                count -= length;
                _cursor = block + length;
            }

            return true;
        }
    }

    /// <summary>
    /// Stream at offset starts with an ext file system.
    /// </summary>
    public static async Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token = default) =>
        (await ExtVolume.ReadSuperBlock(stream, offset, token)).IsSuccess;

    /// <summary>
    /// Check ext file system can be moved and resized, which requires a clean file system with supported features.
    /// </summary>
    public static async Task<Result> Check(Stream stream, long offset, CancellationToken token)
    {
        var volumeResult = await ExtVolume.Read(stream, offset, token);
        return volumeResult.IsFaulted ? new Result(volumeResult.Error) : new Result();
    }

    /// <summary>
    /// Verify ext file system is consistent by reading all inodes and directories. Blocks used by inodes must be
    /// marked used and only be used once, blocks marked used must be used, checksums must be valid, free counts in
    /// group descriptors and superblock must match bitmaps and resize inode must match layout.
    /// </summary>
    public static async Task<Result> Verify(Stream stream, long offset, CancellationToken token)
    {
        var volumeResult = await ExtVolume.Read(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            return new Result(volumeResult.Error);
        }

        var volume = volumeResult.Value;
        var stateResult = await ExtFileSystemState.Read(volume, null, token);
        if (stateResult.IsFaulted)
        {
            return new Result(stateResult.Error);
        }

        var state = stateResult.Value;
        var unused = state.UsedBlocks.NextSetExcept(volume.FirstDataBlock, volume.BlocksCount,
            state.MetadataBlocks, state.OwnedBlocks);
        if (unused >= 0)
        {
            return new Result(ExtVolume.CreateError($"Block {unused} is marked used, but isn't used"));
        }

        var directories = new long[volume.GroupCount];
        foreach (var directory in state.Inodes.Where(x => x.IsDirectory))
        {
            directories[(directory.Inode - 1) / volume.InodesPerGroup]++;
            var directoryResult = await UpdateDirectory(volume, null, directory, false, token);
            if (directoryResult.IsFaulted)
            {
                return directoryResult;
            }
        }

        long freeBlocks = 0;
        long freeInodes = 0;
        for (var group = 0U; group < volume.GroupCount; group++)
        {
            var descriptor = volume.Groups[(int)group];
            var start = volume.GetGroupFirstBlock(group);
            var end = start + volume.GetGroupBlocks(group, volume.BlocksCount);
            var firstInode = (long)group * volume.InodesPerGroup;
            if (descriptor.FreeBlocksCount != end - start - state.UsedBlocks.CountSet(start, end) ||
                descriptor.FreeInodesCount != volume.InodesPerGroup -
                state.UsedInodes.CountSet(firstInode, firstInode + volume.InodesPerGroup) ||
                descriptor.UsedDirsCount != directories[group])
            {
                return new Result(ExtVolume.CreateError($"Group {group} has invalid free or used counts"));
            }

            freeBlocks += descriptor.FreeBlocksCount;
            freeInodes += descriptor.FreeInodesCount;
        }

        if (volume.SuperBlock.FreeBlocksCount != freeBlocks || volume.SuperBlock.FreeInodesCount != freeInodes)
        {
            return new Result(ExtVolume.CreateError("Superblock has invalid free counts"));
        }

        return volume.HasResizeInode ? await VerifyResizeInode(volume, token) : new Result();
    }

    private static async Task<Result> VerifyResizeInode(ExtVolume volume, CancellationToken token)
    {
        var inode = await volume.ReadInode(7, token);
        var doubleIndirectBlock = inode.GetBlockPointer(ExtInode.DoubleIndirectBlock);
        var layout = new Layout(volume.BlocksCount, volume.GroupCount, volume.DescriptorBlocks,
            volume.SuperBlock.ReservedGdtBlocks);
        var doubleIndirect = await volume.ReadBlock(doubleIndirectBlock, token);
        var pointersPerBlock = (uint)(volume.BlockSize / 4);
        var blocks = 1L;
        for (var reserved = 0U; reserved < layout.ReservedGdtBlocks; reserved++)
        {
            var offset = (layout.DescriptorBlocks + reserved) % pointersPerBlock;
            var gdtBlock = volume.FirstDataBlock + 1L + layout.DescriptorBlocks + reserved;
            if (BinaryPrimitives.ReadUInt32LittleEndian(doubleIndirect.AsSpan((int)offset * 4)) != gdtBlock)
            {
                return new Result(ExtVolume.CreateError("Resize inode has invalid double indirect block"));
            }

            blocks++;
            var indirect = await volume.ReadBlock(gdtBlock, token);
            var index = 0;
            for (var group = 1U; group < layout.GroupCount; group++)
            {
                if (!volume.HasSuper(group))
                {
                    continue;
                }

                if (BinaryPrimitives.ReadUInt32LittleEndian(indirect.AsSpan(index++ * 4)) !=
                    gdtBlock + (long)group * volume.BlocksPerGroup)
                {
                    return new Result(ExtVolume.CreateError("Resize inode has invalid indirect block"));
                }

                blocks++;
            }
        }

        return inode.GetBlocks(volume.HasHugeFile) !=
               blocks * inode.GetBlocksPerFileSystemBlock(volume.HasHugeFile, volume.BlockSize)
            ? new Result(ExtVolume.CreateError("Resize inode has invalid number of blocks"))
            : new Result();
    }

    /// <summary>
    /// Get min size ext file system can be shrunk to. All inodes are read, which can take a while for large file
    /// systems.
    /// </summary>
    public static async Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token)
    {
        var volumeResult = await ExtVolume.Read(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            return new Result<long>(volumeResult.Error);
        }

        var volume = volumeResult.Value;
        var stateResult = await ExtFileSystemState.Read(volume, null, token);
        if (stateResult.IsFaulted)
        {
            return new Result<long>(stateResult.Error);
        }

        var state = stateResult.Value;
        var low = volume.FirstDataBlock + 1L + 2 + volume.InodeBlocksPerGroup;
        var high = volume.BlocksCount;
        if (CanShrink(state, low))
        {
            return new Result<long>(low * volume.BlockSize);
        }

        // current size can be shrunk to, so smallest size is found with binary search
        while (high - low > 1)
        {
            token.ThrowIfCancellationRequested();
            var middle = low + (high - low) / 2;
            if (CanShrink(state, middle))
            {
                high = middle;
            }
            else
            {
                low = middle;
            }
        }

        return new Result<long>(high * volume.BlockSize);
    }

    private static bool CanShrink(ExtFileSystemState state, long blocksCount)
    {
        var layoutResult = CreateLayout(state.Volume, blocksCount);
        return layoutResult.IsSuccess && CreateShrinkPlan(state, layoutResult.Value).IsSuccess;
    }

    /// <summary>
    /// Get max size ext file system can be expanded to, which is limited by reserved group descriptor table blocks
    /// and 32-bit block numbers without 64bit feature.
    /// </summary>
    public static async Task<Result<long>> GetMaxSize(Stream stream, long offset, CancellationToken token)
    {
        var volumeResult = await ExtVolume.Read(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            return new Result<long>(volumeResult.Error);
        }

        var volume = volumeResult.Value;
        var maxBlocks = GetMaxBlocksCount(volume);
        var layoutResult = CreateLayout(volume, maxBlocks);
        var blocksCount = layoutResult.IsSuccess
            ? Math.Max(layoutResult.Value.BlocksCount, volume.BlocksCount)
            : volume.BlocksCount;
        return new Result<long>(blocksCount * volume.BlockSize);
    }

    private static long GetMaxBlocksCount(ExtVolume volume)
    {
        var descriptorsPerBlock = volume.BlockSize / volume.DescriptorSize;
        var maxGroups = (volume.DescriptorBlocks +
                         (volume.HasResizeInode ? (long)volume.SuperBlock.ReservedGdtBlocks : 0)) *
                        descriptorsPerBlock;
        maxGroups = Math.Min(maxGroups, uint.MaxValue / volume.InodesPerGroup);
        var maxBlocks = volume.FirstDataBlock + maxGroups * volume.BlocksPerGroup;
        if (!volume.Is64Bit || volume.HasResizeInode)
        {
            maxBlocks = Math.Min(maxBlocks, uint.MaxValue);
        }

        return maxBlocks;
    }

    /// <summary>
    /// Create layout for file system with blocks count. Blocks count is reduced, if last group is too small for
    /// its metadata and some data blocks.
    /// </summary>
    private static Result<Layout> CreateLayout(ExtVolume volume, long blocksCount)
    {
        var superBlock = volume.SuperBlock;
        while (true)
        {
            if (blocksCount <= volume.FirstDataBlock)
            {
                return new Result<Layout>(new Error("Size is too small for ext file system"));
            }

            if ((!volume.Is64Bit || volume.HasResizeInode) && blocksCount > uint.MaxValue)
            {
                return new Result<Layout>(new Error(
                    "Size is too large for ext file system, which only supports 32-bit block numbers"));
            }

            var groupCount = ExtVolume.GetGroupCount(blocksCount, volume.FirstDataBlock, volume.BlocksPerGroup);
            if ((long)groupCount * volume.InodesPerGroup > uint.MaxValue)
            {
                return new Result<Layout>(new Error("Size is too large for number of inodes in ext file system"));
            }

            var descriptorBlocks =
                ExtVolume.GetDescriptorBlocks(groupCount, volume.DescriptorSize, volume.BlockSize);
            long reservedGdtBlocks = superBlock.ReservedGdtBlocks;
            if (volume.HasResizeInode)
            {
                reservedGdtBlocks += (long)volume.DescriptorBlocks - descriptorBlocks;
                if (reservedGdtBlocks < 0)
                {
                    return new Result<Layout>(new Error(
                        "Size is too large for reserved group descriptor table blocks in ext file system"));
                }

                reservedGdtBlocks = Math.Min(reservedGdtBlocks, volume.BlockSize / 4);
            }
            else if (descriptorBlocks > volume.DescriptorBlocks)
            {
                return new Result<Layout>(new Error(
                    "Size is too large for group descriptor table in ext file system without resize_inode feature"));
            }

            var overhead = 2 + volume.InodeBlocksPerGroup +
                           volume.GetSuperBlocks(groupCount - 1, descriptorBlocks, (uint)reservedGdtBlocks);
            var remainder = (blocksCount - volume.FirstDataBlock) % volume.BlocksPerGroup;
            if (groupCount == 1 && remainder != 0 && remainder < overhead + MinLastGroupDataBlocks)
            {
                return new Result<Layout>(new Error("Size is too small for ext file system"));
            }

            if (groupCount > 1 && remainder != 0 && remainder < overhead + MinLastGroupDataBlocks)
            {
                // last group is too small for its metadata and data, so it's removed
                blocksCount -= remainder;
                continue;
            }

            return new Result<Layout>(new Layout(blocksCount, groupCount, descriptorBlocks,
                (uint)reservedGdtBlocks));
        }
    }

    /// <summary>
    /// Resize ext file system at offset in stream to new size. Dry run checks file system and plans resize without
    /// writing anything. Size of resized file system can be smaller than new size, if last block group is too small.
    /// Cancelling a resize, which isn't a dry run, damages file system.
    /// </summary>
    public static async Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize,
        bool dryRun, IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        var volumeResult = await ExtVolume.Read(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(volumeResult.Error);
        }

        var volume = volumeResult.Value;
        var blockSize = volume.BlockSize;
        var requestedBlocks = newSize / blockSize;
        var layoutResult = CreateLayout(volume, requestedBlocks);
        if (layoutResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(layoutResult.Error);
        }

        var layout = layoutResult.Value;
        if (requestedBlocks > volume.BlocksCount && layout.BlocksCount < volume.BlocksCount)
        {
            // expanding to a too small last group keeps current size
            layout = new Layout(volume.BlocksCount, volume.GroupCount, volume.DescriptorBlocks,
                volume.SuperBlock.ReservedGdtBlocks);
        }

        var messages = new List<string>();
        if (layout.BlocksCount != requestedBlocks)
        {
            var size = layout.BlocksCount * blockSize;
            messages.Add(
                $"Ext file system size is '{size.FormatBytes()}' ({size} bytes), as last block group would be too small for its metadata");
        }

        if (layout.BlocksCount == volume.BlocksCount)
        {
            return new Result<FileSystemResizeResult>(CreateResult(volume, layout, 0, messages));
        }

        return layout.BlocksCount > volume.BlocksCount
            ? await Grow(volume, layout, dryRun, progress, messages)
            : await Shrink(volume, layout, dryRun, progress, messages, token);
    }

    private static FileSystemResizeResult CreateResult(ExtVolume volume, Layout layout, long blocksRelocated,
        List<string> messages) => new()
    {
        OldSize = volume.BlocksCount * volume.BlockSize,
        NewSize = layout.BlocksCount * volume.BlockSize,
        ClustersRelocated = blocksRelocated,
        Messages = messages
    };

    /// <summary>
    /// Update hidden sectors, which ext file systems don't have, so nothing is updated.
    /// </summary>
    public static Task<Result> UpdateHiddenSectors() => Task.FromResult(new Result());

    private static long Map(List<(long Old, long New, long Count)> relocations, long block)
    {
        var low = 0;
        var high = relocations.Count - 1;
        while (low <= high)
        {
            var middle = low + (high - low) / 2;
            var relocation = relocations[middle];
            if (block < relocation.Old)
            {
                high = middle - 1;
            }
            else if (block >= relocation.Old + relocation.Count)
            {
                low = middle + 1;
            }
            else
            {
                return relocation.New + (block - relocation.Old);
            }
        }

        return block;
    }

    /// <summary>
    /// Map extents with relocations sorted by old block, which splits extents with relocated blocks.
    /// </summary>
    private static IEnumerable<ExtExtent> MapExtents(IEnumerable<ExtExtent> extents,
        List<(long Old, long New, long Count)> relocations)
    {
        foreach (var extent in extents)
        {
            var position = extent.Physical;
            var end = extent.Physical + extent.Length;
            while (position < end)
            {
                var index = relocations.FindIndex(x => position < x.Old + x.Count);
                long length;
                long physical;
                if (index >= 0 && relocations[index].Old <= position)
                {
                    var relocation = relocations[index];
                    length = Math.Min(end, relocation.Old + relocation.Count) - position;
                    physical = relocation.New + (position - relocation.Old);
                }
                else
                {
                    length = (index >= 0 ? Math.Min(end, relocations[index].Old) : end) - position;
                    physical = position;
                }

                yield return new ExtExtent(extent.Logical + (position - extent.Physical), physical, length,
                    extent.Uninit);
                position += length;
            }
        }
    }
}

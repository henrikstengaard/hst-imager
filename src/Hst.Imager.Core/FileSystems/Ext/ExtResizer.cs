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
public static class ExtResizer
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

    private static async Task<Result<FileSystemResizeResult>> Grow(ExtVolume volume, Layout layout, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, List<string> messages)
    {
        var usedBlocks = new ExtBitmap(layout.BlocksCount);
        var lastGroup = volume.GroupCount - 1;
        var bitmapResult = await ExtFileSystemState.ReadBlockBitmap(volume, lastGroup, usedBlocks,
            CancellationToken.None);
        if (bitmapResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(bitmapResult.Error);
        }

        if (layout.GroupCount > volume.GroupCount)
        {
            messages.Add($"Adding {layout.GroupCount - volume.GroupCount} block groups");
        }

        var result = CreateResult(volume, layout, 0, messages);
        if (dryRun)
        {
            return new Result<FileSystemResizeResult>(result);
        }

        progress?.Report(new FileSystemResizeProgress("Adding block groups", 0, 0));

        var groups = volume.Groups.Select(x => x.Copy()).ToList();
        var blockSize = volume.BlockSize;
        var inodesPerGroup = volume.InodesPerGroup;

        // last group is expanded with free blocks
        if (volume.GetGroupBlocks(lastGroup, layout.BlocksCount) > volume.GetGroupBlocks(lastGroup, volume.BlocksCount))
        {
            await WriteBlockBitmap(volume, groups[(int)lastGroup], lastGroup, usedBlocks, layout.BlocksCount);
        }

        var zeroInodeTable = !volume.HasGroupDescCsum;
        var zeroBlocks = zeroInodeTable ? new byte[Math.Max(1, CopyChunkSize / blockSize) * blockSize] : null;
        var usedInodes = new ExtBitmap((long)layout.GroupCount * inodesPerGroup);
        for (var group = volume.GroupCount; group < layout.GroupCount; group++)
        {
            var start = volume.GetGroupFirstBlock(group);
            var superBlocks = volume.GetSuperBlocks(group, layout.DescriptorBlocks, layout.ReservedGdtBlocks);
            var blockBitmap = start + superBlocks;
            usedBlocks.SetRange(start, superBlocks + 2 + volume.InodeBlocksPerGroup, true);

            var descriptor = new ExtGroupDescriptor(new byte[volume.DescriptorSize])
            {
                BlockBitmap = blockBitmap,
                InodeBitmap = blockBitmap + 1,
                InodeTable = blockBitmap + 2,
                FreeInodesCount = inodesPerGroup,
                UsedDirsCount = 0,
                Flags = volume.HasGroupDescCsum ? ExtGroupDescriptor.FlagInodeUninit : (ushort)0,
                ItableUnused = volume.HasGroupDescCsum ? inodesPerGroup : 0
            };
            groups.Add(descriptor);

            if (zeroInodeTable)
            {
                for (var block = 0L; block < volume.InodeBlocksPerGroup; block += zeroBlocks.Length / blockSize)
                {
                    var blocks = (int)Math.Min(zeroBlocks.Length / blockSize, volume.InodeBlocksPerGroup - block);
                    await volume.WriteBlocks(descriptor.InodeTable + block, zeroBlocks, 0, blocks);
                }
            }

            await WriteInodeBitmap(volume, descriptor, group, usedInodes);
            await WriteBlockBitmap(volume, descriptor, group, usedBlocks, layout.BlocksCount);
        }

        if (volume.HasResizeInode)
        {
            var inode = await volume.ReadInode(7, CancellationToken.None);
            await RebuildResizeInode(volume, inode, inode.GetBlockPointer(ExtInode.DoubleIndirectBlock), layout);
            await WriteInodes(volume, groups, [(7, inode)], new Dictionary<long, byte[]>());
        }

        await WriteMetadata(volume, layout, groups, volume.SuperBlock.Copy());
        await volume.Stream.FlushAsync(CancellationToken.None);
        return new Result<FileSystemResizeResult>(result);
    }

    private static Result<ShrinkPlan> CreateShrinkPlan(ExtFileSystemState state, Layout layout)
    {
        var volume = state.Volume;
        var newEnd = layout.BlocksCount;
        var plan = new ShrinkPlan(layout);
        if (newEnd >= volume.BlocksCount)
        {
            return new Result<ShrinkPlan>(plan);
        }

        if (layout.GroupCount < volume.GroupCount &&
            volume.SuperBlock.HasCompat(ExtFeatures.CompatStableInodes))
        {
            return new Result<ShrinkPlan>(new Error(
                "Ext file system with stable_inodes feature can't be shrunk, as block groups with inodes would be removed"));
        }

        for (var group = 0U; group < layout.GroupCount; group++)
        {
            foreach (var (block, blocks) in ExtFileSystemState.GetGroupTables(volume, volume.Groups[(int)group]))
            {
                if (block + blocks > newEnd)
                {
                    return new Result<ShrinkPlan>(new Error(
                        $"Block bitmap, inode bitmap or inode table of block group {group} is located after new end of ext file system"));
                }
            }
        }

        var unowned = state.UsedBlocks.NextSetExcept(newEnd, volume.BlocksCount, state.MetadataBlocks,
            state.OwnedBlocks);
        if (unowned >= 0)
        {
            return new Result<ShrinkPlan>(ExtVolume.CreateError(
                $"Block {unowned} is marked used, but isn't used by any inode"));
        }

        // inodes in removed groups get free inodes in remaining groups
        var newInodesCount = (long)layout.GroupCount * volume.InodesPerGroup;
        var inodesCount = (long)volume.GroupCount * volume.InodesPerGroup;
        var cursor = (long)volume.SuperBlock.FirstInode - 1;
        for (var index = state.UsedInodes.NextSet(newInodesCount, inodesCount);
             index >= 0;
             index = state.UsedInodes.NextSet(index + 1, inodesCount))
        {
            var free = state.UsedInodes.NextClear(cursor, newInodesCount);
            if (free < 0)
            {
                return new Result<ShrinkPlan>(new Error("Not enough free inodes for shrinking ext file system"));
            }

            plan.InodeMap[(uint)(index + 1)] = (uint)(free + 1);
            cursor = free + 1;
        }

        var allocator = new BlockAllocator(state.UsedBlocks, volume.FirstDataBlock, newEnd);
        var relocatedXattrBlocks = new HashSet<long>();
        foreach (var inode in state.Inodes)
        {
            var relocations = new List<(long Old, long New, long Count)>();
            if (inode.XattrBlock >= newEnd && relocatedXattrBlocks.Add(inode.XattrBlock) &&
                !Relocate(plan, allocator, inode.XattrBlock, 1, relocations))
            {
                return CreateNotEnoughSpaceError();
            }

            if (inode.IsResizeInode || !inode.IsExtents)
            {
                foreach (var extent in inode.Extents.Where(x => x.Physical + x.Length > newEnd))
                {
                    var start = Math.Max(extent.Physical, newEnd);
                    if (!Relocate(plan, allocator, start, extent.Physical + extent.Length - start, relocations))
                    {
                        return CreateNotEnoughSpaceError();
                    }
                }

                foreach (var block in inode.MetaBlocks.Where(x => x >= newEnd))
                {
                    if (!Relocate(plan, allocator, block, 1, relocations))
                    {
                        return CreateNotEnoughSpaceError();
                    }
                }

                continue;
            }

            var dataRelocations = new List<(long Old, long New, long Count)>();
            foreach (var extent in inode.Extents.Where(x => x.Physical + x.Length > newEnd))
            {
                var start = Math.Max(extent.Physical, newEnd);
                if (!Relocate(plan, allocator, start, extent.Physical + extent.Length - start, dataRelocations))
                {
                    return CreateNotEnoughSpaceError();
                }
            }

            var isMoved = plan.InodeMap.ContainsKey(inode.Inode);
            if (dataRelocations.Count == 0 && inode.MetaBlocks.All(x => x < newEnd) &&
                !(isMoved && volume.HasMetadataCsum && inode.MetaBlocks.Length > 0))
            {
                continue;
            }

            // extent tree is rebuilt with relocated extents using tree blocks before new end
            dataRelocations.Sort((x, y) => x.Old.CompareTo(y.Old));
            var extents = ExtExtentTree.Merge(MapExtents(inode.Extents, dataRelocations));
            var treeBlocksCount = ExtExtentTree.GetTreeBlocks(extents.Count, volume.BlockSize);
            var keptTreeBlocks = inode.MetaBlocks.Where(x => x < newEnd).ToList();
            var treeBlocks = keptTreeBlocks.Take(treeBlocksCount).ToList();
            plan.FreedBlocks.AddRange(keptTreeBlocks.Skip(treeBlocksCount));
            if (treeBlocks.Count < treeBlocksCount)
            {
                var runs = new List<(long Start, long Count)>();
                if (!allocator.TryAllocate(treeBlocksCount - treeBlocks.Count, runs))
                {
                    return CreateNotEnoughSpaceError();
                }

                plan.Allocated.AddRange(runs);
                foreach (var (start, count) in runs)
                {
                    for (var block = start; block < start + count; block++)
                    {
                        treeBlocks.Add(block);
                    }
                }
            }

            plan.TreeRebuilds[inode.Inode] = new TreeRebuild(extents, treeBlocks, inode.MetaBlocks.Length);
        }

        plan.Relocations.Sort((x, y) => x.Old.CompareTo(y.Old));
        return new Result<ShrinkPlan>(plan);
    }

    private static Result<ShrinkPlan> CreateNotEnoughSpaceError() =>
        new(new Error("Not enough free space for relocating blocks after new end of ext file system"));

    private static bool Relocate(ShrinkPlan plan, BlockAllocator allocator, long block, long count,
        List<(long Old, long New, long Count)> relocations)
    {
        var runs = new List<(long Start, long Count)>();
        if (!allocator.TryAllocate(count, runs))
        {
            return false;
        }

        var offset = 0L;
        foreach (var (start, length) in runs)
        {
            plan.Relocations.Add((block + offset, start, length));
            relocations.Add((block + offset, start, length));
            plan.Allocated.Add((start, length));
            offset += length;
        }

        return true;
    }

    private static async Task<Result<FileSystemResizeResult>> Shrink(ExtVolume volume, Layout layout, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, List<string> messages, CancellationToken token)
    {
        var stateResult = await ExtFileSystemState.Read(volume, progress, token);
        if (stateResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(stateResult.Error);
        }

        var state = stateResult.Value;
        var planResult = CreateShrinkPlan(state, layout);
        if (planResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(planResult.Error);
        }

        var plan = planResult.Value;
        if (plan.InodeMap.Count > 0)
        {
            // directories are checked before anything is written, as directory entries are updated
            foreach (var directory in state.Inodes.Where(x => x.IsDirectory))
            {
                token.ThrowIfCancellationRequested();
                var directoryResult = await UpdateDirectory(volume, null, directory, false, token);
                if (directoryResult.IsFaulted)
                {
                    return new Result<FileSystemResizeResult>(directoryResult.Error);
                }
            }
        }

        if (layout.GroupCount < volume.GroupCount)
        {
            messages.Add($"Removing {volume.GroupCount - layout.GroupCount} block groups");
        }

        var relocatedBlocks = plan.RelocatedBlocks;
        if (relocatedBlocks > 0)
        {
            var relocatedSize = relocatedBlocks * volume.BlockSize;
            messages.Add($"Relocating {relocatedBlocks} blocks ({relocatedSize.FormatBytes()})");
        }

        if (plan.InodeMap.Count > 0)
        {
            messages.Add($"Moving {plan.InodeMap.Count} inodes from removed block groups");
        }

        var result = CreateResult(volume, layout, relocatedBlocks, messages);
        if (dryRun)
        {
            return new Result<FileSystemResizeResult>(result);
        }

        token.ThrowIfCancellationRequested();

        var executeResult = await ExecuteShrink(state, plan, progress);
        return executeResult.IsFaulted
            ? new Result<FileSystemResizeResult>(executeResult.Error)
            : new Result<FileSystemResizeResult>(result);
    }

    private static async Task<Result> ExecuteShrink(ExtFileSystemState state, ShrinkPlan plan,
        IProgress<FileSystemResizeProgress> progress)
    {
        var volume = state.Volume;
        var layout = plan.Layout;
        var token = CancellationToken.None;

        await RelocateBlocks(volume, plan, progress);

        // update extent trees, block maps and extended attribute blocks of inodes
        progress?.Report(new FileSystemResizeProgress("Updating inodes", 0, 0));

        var updated = new Dictionary<uint, ExtInode>();
        foreach (var inodeBlocks in state.Inodes)
        {
            if (inodeBlocks.IsResizeInode)
            {
                continue;
            }

            var inodeNumber = inodeBlocks.Inode;
            var newInodeNumber = plan.MapInode(inodeNumber);
            plan.TreeRebuilds.TryGetValue(inodeNumber, out var treeRebuild);
            var isBlockMapRelocated = !inodeBlocks.IsExtents &&
                                      (inodeBlocks.Extents.Any(x => x.Physical + x.Length > layout.BlocksCount) ||
                                       inodeBlocks.MetaBlocks.Any(x => x >= layout.BlocksCount));
            var newXattrBlock = plan.Map(inodeBlocks.XattrBlock);
            if (treeRebuild == null && !isBlockMapRelocated && newXattrBlock == inodeBlocks.XattrBlock &&
                newInodeNumber == inodeNumber)
            {
                continue;
            }

            var inode = await volume.ReadInode(inodeNumber, token);
            if (treeRebuild != null)
            {
                var seed = volume.HasMetadataCsum
                    ? ExtInode.GetInodeSeed(volume.CsumSeed, newInodeNumber, inode.Generation)
                    : 0;
                var (root, nodes) = ExtExtentTree.Build(treeRebuild.Extents, treeRebuild.TreeBlocks,
                    volume.BlockSize, volume.HasMetadataCsum, seed);
                foreach (var (block, data) in nodes)
                {
                    await volume.WriteBlock(block, data);
                }

                root.CopyTo(inode.Block);
                var treeBlocksDelta = treeRebuild.TreeBlocks.Count - treeRebuild.OldTreeBlocks;
                if (treeBlocksDelta != 0)
                {
                    inode.SetBlocks(inode.GetBlocks(volume.HasHugeFile) + treeBlocksDelta *
                        inode.GetBlocksPerFileSystemBlock(volume.HasHugeFile, volume.BlockSize), volume.HasHugeFile);
                }
            }
            else if (isBlockMapRelocated)
            {
                await ExtBlockMap.Remap(volume, inode, plan.Map, token);
            }

            if (newXattrBlock != inodeBlocks.XattrBlock)
            {
                inode.SetFileAcl(newXattrBlock, volume.Is64Bit);
            }

            updated[inodeNumber] = inode;
        }

        foreach (var inodeNumber in plan.InodeMap.Keys.Where(x => !updated.ContainsKey(x)))
        {
            updated[inodeNumber] = await volume.ReadInode(inodeNumber, token);
        }

        if (volume.HasMetadataCsum)
        {
            await UpdateXattrChecksums(volume, state, plan);
            await UpdateOrphanFileChecksums(volume, state, plan);
        }

        if (plan.InodeMap.Count > 0)
        {
            progress?.Report(new FileSystemResizeProgress("Updating directories", 0, 0));
            foreach (var directory in state.Inodes.Where(x => x.IsDirectory))
            {
                var directoryResult = await UpdateDirectory(volume, plan, directory, true, token);
                if (directoryResult.IsFaulted)
                {
                    return directoryResult;
                }
            }
        }

        progress?.Report(new FileSystemResizeProgress("Updating metadata", 0, 0));

        if (volume.HasResizeInode && state.InodesByNumber.TryGetValue(7, out var resizeInodeBlocks))
        {
            var inode = await volume.ReadInode(7, token);
            await RebuildResizeInode(volume, inode, plan.Map(resizeInodeBlocks.MetaBlocks[0]), layout);
            updated[7] = inode;
        }

        // inodes are written to their new inode numbers, inode tables not initialized are zeroed
        var groups = volume.Groups.Take((int)layout.GroupCount).Select(x => x.Copy()).ToList();
        var inodesPerGroup = volume.InodesPerGroup;
        var usedInodes = state.UsedInodes.Copy((long)layout.GroupCount * inodesPerGroup);
        var inodeTableBlocks = new Dictionary<long, byte[]>();
        var inodeBitmapGroups = new HashSet<uint>();
        foreach (var newInodes in plan.InodeMap.Values.GroupBy(x => (x - 1) / inodesPerGroup))
        {
            var group = newInodes.Key;
            var descriptor = groups[(int)group];
            var maxIndex = newInodes.Max(x => (x - 1) % inodesPerGroup);
            foreach (var newInode in newInodes)
            {
                usedInodes[newInode - 1] = true;
            }

            if (volume.HasGroupDescCsum)
            {
                var isUninit = descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit);
                var initialized = isUninit ? 0 : inodesPerGroup - descriptor.ItableUnused;
                if (maxIndex >= initialized)
                {
                    if (!descriptor.HasFlag(ExtGroupDescriptor.FlagInodeZeroed))
                    {
                        await ZeroInodes(volume, groups, group, initialized, maxIndex + 1, inodeTableBlocks);
                    }

                    descriptor.ItableUnused = inodesPerGroup - maxIndex - 1;
                }

                descriptor.Flags &= unchecked((ushort)~ExtGroupDescriptor.FlagInodeUninit);
            }

            inodeBitmapGroups.Add(group);
        }

        await WriteInodes(volume, groups, updated.Select(x => (plan.MapInode(x.Key), x.Value)), inodeTableBlocks);

        foreach (var (inodeNumber, newInodeNumber) in plan.InodeMap)
        {
            if (updated[inodeNumber].IsDirectory)
            {
                groups[(int)((newInodeNumber - 1) / inodesPerGroup)].UsedDirsCount++;
            }
        }

        foreach (var group in inodeBitmapGroups)
        {
            await WriteInodeBitmap(volume, groups[(int)group], group, usedInodes);
        }

        var superBlock = volume.SuperBlock.Copy();
        superBlock.UserQuotaInode = plan.MapInode(superBlock.UserQuotaInode);
        superBlock.GroupQuotaInode = plan.MapInode(superBlock.GroupQuotaInode);
        superBlock.ProjectQuotaInode = plan.MapInode(superBlock.ProjectQuotaInode);
        superBlock.LostAndFoundInode = plan.MapInode(superBlock.LostAndFoundInode);
        superBlock.OrphanFileInode = plan.MapInode(superBlock.OrphanFileInode);
        if (superBlock.HasCompat(ExtFeatures.CompatHasJournal) &&
            superBlock.JournalBackupType == ExtSuperBlock.JournalBackupBlocks &&
            updated.TryGetValue(superBlock.JournalInode, out var journalInode))
        {
            for (var i = 0; i < 15; i++)
            {
                superBlock.SetJournalBlock(i, journalInode.GetBlockPointer(i));
            }

            superBlock.SetJournalBlock(15, (uint)(journalInode.Size >> 32));
            superBlock.SetJournalBlock(16, (uint)journalInode.Size);
        }

        // block bitmaps are updated with relocated and freed blocks
        var usedBlocks = state.UsedBlocks.Copy(layout.BlocksCount);
        foreach (var block in plan.FreedBlocks)
        {
            usedBlocks[block] = false;
        }

        for (var group = layout.GroupCount; group < volume.GroupCount; group++)
        {
            foreach (var (block, blocks) in ExtFileSystemState.GetGroupTables(volume, volume.Groups[(int)group]))
            {
                var start = Math.Max(block, volume.FirstDataBlock);
                var end = Math.Min(block + blocks, layout.BlocksCount);
                if (start < end)
                {
                    usedBlocks.SetRange(start, end - start, false);
                }
            }
        }

        for (var group = 0U; group < layout.GroupCount; group++)
        {
            var oldSuperBlocks = volume.GetSuperBlocks(group, volume.DescriptorBlocks,
                volume.SuperBlock.ReservedGdtBlocks);
            var newSuperBlocks = volume.GetSuperBlocks(group, layout.DescriptorBlocks, layout.ReservedGdtBlocks);
            if (newSuperBlocks < oldSuperBlocks)
            {
                usedBlocks.SetRange(volume.GetGroupFirstBlock(group) + newSuperBlocks,
                    oldSuperBlocks - newSuperBlocks, false);
            }
        }

        foreach (var (start, count) in plan.Allocated)
        {
            usedBlocks.SetRange(start, count, true);
        }

        for (var group = 0U; group < layout.GroupCount; group++)
        {
            var descriptor = groups[(int)group];
            var start = volume.GetGroupFirstBlock(group);
            var count = volume.GetGroupBlocks(group, layout.BlocksCount);
            if (group == layout.GroupCount - 1 || !IsEqual(state.UsedBlocks, usedBlocks, start, count))
            {
                await WriteBlockBitmap(volume, descriptor, group, usedBlocks, layout.BlocksCount);
            }
        }

        await WriteMetadata(volume, layout, groups, superBlock);
        await volume.Stream.FlushAsync(token);
        return new Result();
    }

    private static bool IsEqual(ExtBitmap bitmap1, ExtBitmap bitmap2, long start, long count)
    {
        for (var index = start; index < start + count; index++)
        {
            if (bitmap1[index] != bitmap2[index])
            {
                return false;
            }
        }

        return true;
    }

    private static async Task RelocateBlocks(ExtVolume volume, ShrinkPlan plan,
        IProgress<FileSystemResizeProgress> progress)
    {
        const string stage = "Relocating blocks";
        var blockSize = volume.BlockSize;
        var bytesTotal = plan.RelocatedBlocks * blockSize;
        progress?.Report(new FileSystemResizeProgress(stage, 0, bytesTotal));

        var chunkBlocks = Math.Max(1, CopyChunkSize / blockSize);
        var bytesProcessed = 0L;
        foreach (var (oldBlock, newBlock, count) in plan.Relocations)
        {
            for (var offset = 0L; offset < count; offset += chunkBlocks)
            {
                var blocks = (int)Math.Min(chunkBlocks, count - offset);
                var data = await volume.ReadBlocks(oldBlock + offset, blocks, CancellationToken.None);
                await volume.WriteBlocks(newBlock + offset, data, 0, blocks);
                bytesProcessed += (long)blocks * blockSize;
                progress?.Report(new FileSystemResizeProgress(stage, bytesProcessed, bytesTotal));
            }
        }

        await volume.Stream.FlushAsync(CancellationToken.None);
    }

    /// <summary>
    /// Update checksums of relocated extended attribute blocks, which include block number.
    /// </summary>
    private static async Task UpdateXattrChecksums(ExtVolume volume, ExtFileSystemState state, ShrinkPlan plan)
    {
        foreach (var block in state.Inodes.Select(x => x.XattrBlock).Where(x => x != 0).Distinct())
        {
            var newBlock = plan.Map(block);
            if (newBlock == block)
            {
                continue;
            }

            var data = await volume.ReadBlock(newBlock, CancellationToken.None);
            ExtFileSystemState.UpdateXattrChecksum(volume, data, newBlock);
            await volume.WriteBlock(newBlock, data);
        }
    }

    /// <summary>
    /// Update checksums of orphan file blocks, which include block number and inode number.
    /// </summary>
    private static async Task UpdateOrphanFileChecksums(ExtVolume volume, ExtFileSystemState state, ShrinkPlan plan)
    {
        var inodeNumber = volume.SuperBlock.OrphanFileInode;
        if (!volume.SuperBlock.HasCompat(ExtFeatures.CompatOrphanFile) || inodeNumber == 0 ||
            !state.InodesByNumber.TryGetValue(inodeNumber, out var inodeBlocks))
        {
            return;
        }

        var newInodeNumber = plan.MapInode(inodeNumber);
        if (newInodeNumber == inodeNumber &&
            inodeBlocks.Extents.All(x => x.Physical + x.Length <= plan.Layout.BlocksCount))
        {
            return;
        }

        var blockSize = volume.BlockSize;
        var seed = ExtInode.GetInodeSeed(volume.CsumSeed, newInodeNumber, inodeBlocks.Generation);
        var entriesSize = (blockSize - OrphanBlockTailSize) / 4 * 4;
        foreach (var extent in inodeBlocks.Extents)
        {
            for (var i = 0L; i < extent.Length; i++)
            {
                var block = plan.Map(extent.Physical + i);
                var data = await volume.ReadBlock(block, CancellationToken.None);
                if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(blockSize - OrphanBlockTailSize)) !=
                    OrphanBlockMagic)
                {
                    continue;
                }

                var crc = ExtCrc.Crc32C(seed, (ulong)block);
                crc = ExtCrc.Crc32C(crc, data.AsSpan(0, entriesSize));
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(blockSize - 4), crc);
                await volume.WriteBlock(block, data);
            }
        }
    }

    /// <summary>
    /// Update directory entries of directory with new inode numbers and update checksums of directory blocks,
    /// if directory entries or inode number of directory are changed. Without plan directory blocks are only
    /// checked to have valid directory entries and checksums.
    /// </summary>
    private static async Task<Result> UpdateDirectory(ExtVolume volume, ShrinkPlan plan, ExtInodeBlocks directory,
        bool write, CancellationToken token)
    {
        var blockSize = volume.BlockSize;
        var inodeNumber = plan?.MapInode(directory.Inode) ?? directory.Inode;
        var isMoved = inodeNumber != directory.Inode;
        var seed = volume.HasMetadataCsum
            ? ExtInode.GetInodeSeed(volume.CsumSeed, inodeNumber, directory.Generation)
            : 0;
        var inodeMap = plan?.InodeMap ?? new Dictionary<uint, uint>();
        var blocks = new Dictionary<long, long>();
        foreach (var extent in directory.Extents.Where(x => !x.Uninit))
        {
            for (var i = 0L; i < extent.Length; i++)
            {
                var block = extent.Physical + i;
                blocks[extent.Logical + i] = plan?.Map(block) ?? block;
            }
        }

        // find hashed directory index nodes, which have different checksums than leaf blocks
        var indexBlocks = new HashSet<long>();
        if (directory.IsIndexed && volume.HasMetadataCsum && blocks.TryGetValue(0, out var rootBlock))
        {
            var root = await volume.ReadBlock(rootBlock, token);
            var rootCountLimit = ExtDirectory.GetDxCountLimit(root, true, blockSize, true);
            if (rootCountLimit == null)
            {
                return new Result(ExtVolume.CreateError($"Directory inode {directory.Inode} has invalid index"));
            }

            indexBlocks.Add(0);
            var level = ExtDirectory.GetDxChildBlocks(root, rootCountLimit.Value.CountOffset,
                rootCountLimit.Value.Count).ToList();
            for (var depth = 0; depth < ExtDirectory.GetDxIndirectLevels(root); depth++)
            {
                var next = new List<long>();
                foreach (var logical in level)
                {
                    if (!blocks.TryGetValue(logical, out var nodeBlock) || !indexBlocks.Add(logical))
                    {
                        return new Result(ExtVolume.CreateError(
                            $"Directory inode {directory.Inode} has invalid index"));
                    }

                    var node = await volume.ReadBlock(nodeBlock, token);
                    var nodeCountLimit = ExtDirectory.GetDxCountLimit(node, false, blockSize, true);
                    if (nodeCountLimit == null)
                    {
                        return new Result(ExtVolume.CreateError(
                            $"Directory inode {directory.Inode} has invalid index"));
                    }

                    next.AddRange(ExtDirectory.GetDxChildBlocks(node, nodeCountLimit.Value.CountOffset,
                        nodeCountLimit.Value.Count));
                }

                level = next;
            }
        }

        foreach (var (logical, block) in blocks)
        {
            var data = await volume.ReadBlock(block, token);
            var changed = ExtDirectory.RemapEntries(data, blockSize, inodeMap);
            if (changed == null)
            {
                return new Result(ExtVolume.CreateError(
                    $"Directory inode {directory.Inode} has invalid directory entries in block {block}"));
            }

            var isIndex = indexBlocks.Contains(logical);
            (int CountOffset, int Limit, int Count)? countLimit = null;
            if (isIndex)
            {
                countLimit = ExtDirectory.GetDxCountLimit(data, logical == 0, blockSize, true);
            }

            if (!write)
            {
                if (volume.HasMetadataCsum && !IsDirectoryChecksumValid(data, blockSize, seed, countLimit))
                {
                    return new Result(ExtVolume.CreateError(
                        $"Directory inode {directory.Inode} has invalid checksum in block {block}"));
                }

                continue;
            }

            if (volume.HasMetadataCsum && (changed.Value || isMoved))
            {
                if (countLimit.HasValue)
                {
                    ExtDirectory.UpdateDxChecksum(data, countLimit.Value.CountOffset, countLimit.Value.Limit,
                        countLimit.Value.Count, seed);
                }
                else if (ExtDirectory.HasTail(data, blockSize))
                {
                    ExtDirectory.UpdateTailChecksum(data, blockSize, seed);
                }

                await volume.WriteBlock(block, data);
            }
            else if (changed.Value)
            {
                await volume.WriteBlock(block, data);
            }
        }

        return new Result();
    }

    private static bool IsDirectoryChecksumValid(byte[] data, int blockSize, uint seed,
        (int CountOffset, int Limit, int Count)? countLimit)
    {
        if (countLimit.HasValue)
        {
            var (countOffset, limit, count) = countLimit.Value;
            return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(countOffset + limit * 8 + 4)) ==
                   ExtDirectory.CalculateDxChecksum(data, countOffset, limit, count, seed);
        }

        return !ExtDirectory.HasTail(data, blockSize) || ExtDirectory.IsTailChecksumValid(data, blockSize, seed);
    }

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

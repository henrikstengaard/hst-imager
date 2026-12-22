using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Extensions;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Shrinking ext file systems by relocating blocks and inodes and removing block groups.
/// </summary>
public static partial class ExtResizer
{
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
}

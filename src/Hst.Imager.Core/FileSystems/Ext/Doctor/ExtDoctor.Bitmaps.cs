using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Check block and inode bitmaps and free counts.
/// </summary>
public partial class ExtDoctor
{
    /// <summary>
    /// Set group bitmap to block bitmap of group in block uninit state, which only has superblock, group
    /// descriptor table and tables of group in group marked used. Bit 0 of bitmap is first block of group.
    /// </summary>
    private void SetUninitBlockBitmap(uint group, ExtBitmap bitmap)
    {
        var start = _volume.GetGroupFirstBlock(group);
        var count = _volume.GetGroupBlocks(group, _volume.BlocksCount);
        bitmap.SetRange(0, _volume.GetSuperBlocks(group, _volume.DescriptorBlocks, SuperBlock.ReservedGdtBlocks),
            true);
        foreach (var (block, blocks) in ExtFileSystemState.GetGroupTables(_volume, Groups[(int)group]))
        {
            if (block >= start && block + blocks <= start + count)
            {
                bitmap.SetRange(block - start, blocks, true);
            }
        }
    }

    private async Task CheckBitmaps(CancellationToken token)
    {
        var blocksPerGroup = _volume.BlocksPerGroup;
        var inodesPerGroup = _volume.InodesPerGroup;
        var expectedInodes = new ExtBitmap((long)_volume.GroupCount * inodesPerGroup);
        expectedInodes.SetRange(0, Math.Min(SuperBlock.FirstInode - 1, expectedInodes.Length), true);
        foreach (var inodeNumber in _inodes.Keys)
        {
            expectedInodes[inodeNumber - 1] = true;
        }

        long totalFreeBlocks = 0;
        long totalFreeInodes = 0;
        long unusedBlocksNotFreed = 0;
        for (var group = 0U; group < _volume.GroupCount; group++)
        {
            token.ThrowIfCancellationRequested();
            var descriptor = Groups[(int)group];
            var start = _volume.GetGroupFirstBlock(group);
            var count = _volume.GetGroupBlocks(group, _volume.BlocksCount);

            // block bitmap with bit 0 as first block of group
            var disk = new ExtBitmap(count);
            var rewriteBlockBitmap = false;
            var paddingValid = true;
            if (HasGroupDescCsum && descriptor.HasFlag(ExtGroupDescriptor.FlagBlockUninit))
            {
                SetUninitBlockBitmap(group, disk);
            }
            else
            {
                byte[] bitmap = null;
                try
                {
                    bitmap = await _volume.ReadBlock(descriptor.BlockBitmap, token);
                }
                catch (Exception e) when (e is IOException or EndOfStreamException)
                {
                    AddIssue("BlockBitmap", descriptor.BlockBitmap, null,
                        $"Block bitmap of group {group} at block {descriptor.BlockBitmap} can't be read: {e.Message}");
                    rewriteBlockBitmap = true;
                }

                if (bitmap != null)
                {
                    disk.CopyFrom(bitmap, 0, count);
                    for (var i = count; i < blocksPerGroup && paddingValid; i++)
                    {
                        paddingValid = (bitmap[i >> 3] & (1 << (int)(i & 7))) != 0;
                    }

                    if (_volume.HasMetadataCsum && !descriptor.IsBlockBitmapChecksum(
                            _volume.CalculateBitmapChecksum(bitmap.AsSpan(0, (int)(blocksPerGroup / 8)))))
                    {
                        AddIssue("BitmapChecksum", descriptor.BlockBitmap, null,
                            $"Block bitmap of group {group} has invalid checksum");
                        rewriteBlockBitmap = true;
                    }
                }
            }

            var expected = new ExtBitmap(count);
            long notMarked = 0;
            long notUsed = 0;
            for (var index = 0L; index < count; index++)
            {
                var block = start + index;
                var used = _metadata[block] || _owned[block];
                if (used && !disk[index])
                {
                    notMarked++;
                }
                else if (!used && disk[index])
                {
                    if (_blocksUnknown)
                    {
                        used = true;
                        unusedBlocksNotFreed++;
                    }
                    else
                    {
                        notUsed++;
                    }
                }

                expected[index] = used;
            }

            if (notMarked > 0 || notUsed > 0 || !paddingValid)
            {
                AddIssue("BlockBitmap", group, null,
                    $"Block bitmap of group {group} has {notMarked} block(s) used, but not marked used and {notUsed} block(s) marked used, but not used{(paddingValid ? string.Empty : ", padding isn't set")}");
                rewriteBlockBitmap = true;
            }

            var freeBlocks = count - expected.CountSet(0, count);
            totalFreeBlocks += freeBlocks;
            if (rewriteBlockBitmap)
            {
                var data = CreateBitmapBlock(expected, 0, count);
                MarkBlockDirty(descriptor.BlockBitmap, data);
                if (_volume.HasMetadataCsum)
                {
                    descriptor.SetBlockBitmapChecksum(
                        _volume.CalculateBitmapChecksum(data.AsSpan(0, (int)(blocksPerGroup / 8))));
                }

                descriptor.Flags = (ushort)(descriptor.Flags & ~ExtGroupDescriptor.FlagBlockUninit);
                _descriptorsChanged = true;
            }

            // inode bitmap
            var firstIndex = (long)group * inodesPerGroup;
            var inodeUninit = HasGroupDescCsum && descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit);
            var rewriteInodeBitmap = _inodeBitmapChecksumInvalid[group];
            if (_inodeBitmapChecksumInvalid[group] && _volume.HasMetadataCsum && !inodeUninit)
            {
                AddIssue("BitmapChecksum", descriptor.InodeBitmap, null,
                    $"Inode bitmap of group {group} has invalid checksum");
            }

            long inodesNotMarked = 0;
            long inodesNotUsed = 0;
            var lastUsed = -1L;
            var directories = 0L;
            for (var index = 0L; index < inodesPerGroup; index++)
            {
                var used = expectedInodes[firstIndex + index];
                var marked = !inodeUninit && _diskInodeBitmap[firstIndex + index];
                if (used && !marked)
                {
                    inodesNotMarked++;
                }
                else if (!used && marked)
                {
                    inodesNotUsed++;
                }

                if (used)
                {
                    lastUsed = index;
                    if (_inodes.TryGetValue((uint)(firstIndex + index + 1), out var state) && state.IsDirectory)
                    {
                        directories++;
                    }
                }
            }

            var inodePaddingValid = inodeUninit || !_inodeBitmapPaddingInvalid[group];
            if (inodesNotMarked > 0 || inodesNotUsed > 0 || !inodePaddingValid)
            {
                AddIssue("InodeBitmap", group, null,
                    $"Inode bitmap of group {group} has {inodesNotMarked} inode(s) used, but not marked used and {inodesNotUsed} inode(s) marked used, but not used{(inodePaddingValid ? string.Empty : ", padding isn't set")}");
                rewriteInodeBitmap = true;
            }

            var usedInodes = expectedInodes.CountSet(firstIndex, firstIndex + inodesPerGroup);
            var freeInodes = inodesPerGroup - usedInodes;
            totalFreeInodes += freeInodes;
            if (rewriteInodeBitmap)
            {
                var data = CreateBitmapBlock(expectedInodes, firstIndex, inodesPerGroup);
                MarkBlockDirty(descriptor.InodeBitmap, data);
                if (_volume.HasMetadataCsum)
                {
                    descriptor.SetInodeBitmapChecksum(
                        _volume.CalculateBitmapChecksum(data.AsSpan(0, (int)(inodesPerGroup / 8))));
                }

                descriptor.Flags = (ushort)(descriptor.Flags & ~ExtGroupDescriptor.FlagInodeUninit);
                _descriptorsChanged = true;
            }

            if (HasGroupDescCsum)
            {
                var allowed = (uint)(inodesPerGroup - (lastUsed + 1));
                var itableUnused = descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit)
                    ? inodesPerGroup
                    : descriptor.ItableUnused;
                if (itableUnused > allowed)
                {
                    AddIssue("ItableUnused", group, null,
                        $"Group {group} has unused inodes count {itableUnused}, should be at most {allowed}");
                    descriptor.ItableUnused = allowed;
                    descriptor.Flags = (ushort)(descriptor.Flags & ~ExtGroupDescriptor.FlagInodeUninit);
                    _descriptorsChanged = true;
                }
            }

            if (descriptor.FreeBlocksCount != freeBlocks || descriptor.FreeInodesCount != freeInodes ||
                descriptor.UsedDirsCount != directories)
            {
                AddIssue("GroupFreeCounts", group, null,
                    $"Group {group} has free blocks {descriptor.FreeBlocksCount}, free inodes {descriptor.FreeInodesCount} and directories {descriptor.UsedDirsCount}, should be {freeBlocks}, {freeInodes} and {directories}",
                    true);
                descriptor.FreeBlocksCount = (uint)freeBlocks;
                descriptor.FreeInodesCount = (uint)freeInodes;
                descriptor.UsedDirsCount = (uint)directories;
                _descriptorsChanged = true;
            }
        }

        if (unusedBlocksNotFreed > 0)
        {
            AddIssue("BlockBitmap", 0, null,
                $"{unusedBlocksNotFreed} block(s) marked used aren't used by any inode, but aren't freed as blocks used by some inodes are unknown",
                true, false);
        }

        if (SuperBlock.FreeBlocksCount != totalFreeBlocks || SuperBlock.FreeInodesCount != totalFreeInodes)
        {
            AddIssue("FreeCounts", 0, null,
                $"Superblock has free blocks {SuperBlock.FreeBlocksCount} and free inodes {SuperBlock.FreeInodesCount}, should be {totalFreeBlocks} and {totalFreeInodes}",
                true);
            SuperBlock.FreeBlocksCount = totalFreeBlocks;
            SuperBlock.FreeInodesCount = (uint)totalFreeInodes;
            _superBlockChanged = true;
        }
    }

    /// <summary>
    /// Create bitmap block with count bits from start of bitmap. Bits after count are set like mke2fs and e2fsck
    /// do.
    /// </summary>
    private byte[] CreateBitmapBlock(ExtBitmap bitmap, long start, long count)
    {
        var data = new byte[BlockSize];
        Array.Fill(data, (byte)0xff);
        for (var i = 0L; i < count; i++)
        {
            if (!bitmap[start + i])
            {
                data[i >> 3] &= (byte)~(1 << (int)(i & 7));
            }
        }

        return data;
    }
}

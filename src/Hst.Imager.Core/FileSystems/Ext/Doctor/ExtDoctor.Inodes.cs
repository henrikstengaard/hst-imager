using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Check inodes, blocks claimed by inodes, extended attribute blocks, block counts and sizes.
/// </summary>
public partial class ExtDoctor
{
    /// <summary>
    /// Get number of inodes in group, which are initialized and scanned. Inodes after unused inodes count and
    /// inodes in groups with inode uninit flag are not initialized.
    /// </summary>
    private long GetScannedInodes(uint group)
    {
        var descriptor = Groups[(int)group];
        if (!HasGroupDescCsum)
        {
            return _volume.InodesPerGroup;
        }

        if (descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit))
        {
            return 0;
        }

        return _volume.InodesPerGroup - Math.Min(descriptor.ItableUnused, _volume.InodesPerGroup);
    }

    private async Task CheckInodes(CancellationToken token)
    {
        _inodesInUse = Math.Max(1, SuperBlock.InodesCount - SuperBlock.FreeInodesCount);
        var inodesPerGroup = _volume.InodesPerGroup;
        var inodeSize = _volume.InodeSize;
        var inodesPerBlock = BlockSize / inodeSize;
        for (var group = 0U; group < _volume.GroupCount; group++)
        {
            token.ThrowIfCancellationRequested();
            var descriptor = Groups[(int)group];
            var firstIndex = (long)group * inodesPerGroup;
            if (!HasGroupDescCsum || !descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit))
            {
                try
                {
                    var bitmap = await _volume.ReadBlock(descriptor.InodeBitmap, token);
                    _diskInodeBitmap.CopyFrom(bitmap, firstIndex, inodesPerGroup);
                    _inodeBitmapChecksumInvalid[group] = _volume.HasMetadataCsum &&
                                                         !descriptor.IsInodeBitmapChecksum(
                                                             _volume.CalculateBitmapChecksum(
                                                                 bitmap.AsSpan(0, (int)(inodesPerGroup / 8))));

                    // bits after inodes in group to end of block must be set
                    for (var i = inodesPerGroup; i < BlockSize * 8L; i++)
                    {
                        if ((bitmap[i >> 3] & (1 << (int)(i & 7))) == 0)
                        {
                            _inodeBitmapPaddingInvalid[group] = true;
                            break;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or EndOfStreamException)
                {
                    AddIssue("InodeBitmap", descriptor.InodeBitmap, null,
                        $"Inode bitmap of group {group} at block {descriptor.InodeBitmap} can't be read: {e.Message}");
                    _inodeBitmapChecksumInvalid[group] = true;
                }
            }

            var scanned = GetScannedInodes(group);
            var tableBlocks = (scanned + inodesPerBlock - 1) / inodesPerBlock;
            for (var blockIndex = 0L; blockIndex < tableBlocks; blockIndex += ChunkBlocks)
            {
                var blocks = Math.Min(ChunkBlocks, tableBlocks - blockIndex);
                byte[] data;
                try
                {
                    data = await _volume.ReadBlocks(descriptor.InodeTable + blockIndex, blocks, token);
                }
                catch (Exception e) when (e is IOException or EndOfStreamException)
                {
                    AddIssue("InodeTable", descriptor.InodeTable + blockIndex, null,
                        $"Inode table blocks {descriptor.InodeTable + blockIndex}-{descriptor.InodeTable + blockIndex + blocks - 1} of group {group} can't be read: {e.Message}",
                        canFix: false);
                    _blocksUnknown = true;
                    continue;
                }

                var firstChunkIndex = blockIndex * inodesPerBlock;
                for (var i = 0L; i < blocks * inodesPerBlock && firstChunkIndex + i < scanned; i++)
                {
                    var inodeNumber = (uint)(firstIndex + firstChunkIndex + i + 1);
                    var inode = new ExtInode(data.AsSpan((int)(i * inodeSize), inodeSize).ToArray());
                    await CheckInode(inodeNumber, inode, token);
                }
            }
        }
    }

    /// <summary>
    /// Inode has data blocks, which are regular files, directories and symlinks, which aren't fast symlinks with
    /// target stored in inode.
    /// </summary>
    private bool HasBlocks(ExtInode inode, long xattrBlock)
    {
        if (inode.HasFlag(ExtInode.FlagInlineData))
        {
            return false;
        }

        if (inode.IsRegular || inode.IsDirectory)
        {
            return true;
        }

        if (!inode.IsSymlink)
        {
            return false;
        }

        if (inode.HasFlag(ExtInode.FlagExtents))
        {
            return true;
        }

        var xattrBlocks = xattrBlock != 0
            ? inode.GetBlocksPerFileSystemBlock(_volume.HasHugeFile, BlockSize)
            : 0;
        return inode.GetBlocks(_volume.HasHugeFile) - xattrBlocks != 0;
    }

    /// <summary>
    /// Deleted inode without links must have deletion time set like e2fsck expects. Deletion time of an orphan inode
    /// is inode number of next orphan in orphan list, which is cleared, so deletion time is also set for orphans.
    /// </summary>
    private void CheckDeletedInodeDtime(uint inodeNumber, ExtInode inode)
    {
        var isOrphanLink = inode.Dtime < SuperBlock.InodesCount;
        if (!isOrphanLink)
        {
            return;
        }

        var hasOrphanList = SuperBlock.LastOrphan != 0 || (SuperBlock.State & ExtSuperBlock.StateOrphans) != 0 ||
                            SuperBlock.HasRoCompat(ExtFeatures.RoCompatOrphanPresent);
        if (!hasOrphanList)
        {
            AddIssue("Dtime", inodeNumber, null, inode.Dtime == 0
                ? $"Deleted inode {inodeNumber} has zero deletion time"
                : $"Deleted inode {inodeNumber} has deletion time {inode.Dtime}, which is an orphan inode list link without an orphan inode list");
        }

        inode.Dtime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        MarkInodeDirty(inodeNumber, inode);
    }

    private async Task CheckInode(uint inodeNumber, ExtInode inode, CancellationToken token)
    {
        var reserved = inodeNumber < SuperBlock.FirstInode;
        if (inodeNumber == BadBlocksInode)
        {
            await CheckBadBlocksInode(inode, token);
            return;
        }

        if (inodeNumber == ResizeInode && _volume.HasResizeInode)
        {
            CheckResizeInode(inode);
            return;
        }

        if (reserved)
        {
            if (inode.Mode == 0 || !inode.HasValidType || (inodeNumber != RootInode && inode.LinksCount == 0 &&
                                                          !_systemInodes.Contains(inodeNumber)))
            {
                return;
            }
        }
        else
        {
            if (inode.LinksCount == 0 && inode.Mode != 0)
            {
                CheckDeletedInodeDtime(inodeNumber, inode);
                return;
            }

            if (inode.Mode == 0)
            {
                return;
            }

            if (!inode.HasValidType)
            {
                AddIssue("InodeMode", inodeNumber, null,
                    $"Inode {inodeNumber} has invalid mode 0x{inode.Mode:x4} and is cleared");
                ClearInode(inodeNumber, inode);
                return;
            }
        }

        _inodesChecked++;
        if (_inodesChecked % 1000 == 0)
        {
            _progress(Math.Min(_inodesChecked, _inodesInUse), _inodesInUse);
        }

        if (_volume.HasMetadataCsum && !inode.IsChecksumValid(_volume.CsumSeed, inodeNumber))
        {
            AddIssue("InodeChecksum", inodeNumber, null, $"Inode {inodeNumber} has invalid checksum");
            MarkInodeDirty(inodeNumber, inode);
        }

        if (!reserved && inode.Dtime != 0)
        {
            if (inode.Dtime < SuperBlock.InodesCount && SuperBlock.LastOrphan != 0)
            {
                _orphansFound = true;
            }
            else
            {
                AddIssue("Dtime", inodeNumber, null,
                    $"Inode {inodeNumber} is in use, but has deletion time set");
                inode.Dtime = 0;
                MarkInodeDirty(inodeNumber, inode);
            }
        }

        var state = new InodeState(inodeNumber, inode)
        {
            IsSystem = reserved || _systemInodes.Contains(inodeNumber) || inode.HasFlag(ExtInode.FlagEaInode)
        };
        _inodes[inodeNumber] = state;

        if (inode.HasFlag(ExtInode.FlagInlineData))
        {
            AddIssue("InlineData", inodeNumber, null,
                $"Inode {inodeNumber} has inline data flag, but file system doesn't have inline_data feature",
                canFix: false);
        }

        var xattrBlock = inode.GetFileAcl(_volume.Is64Bit);
        ExtInodeBlockList list = null;
        if (HasBlocks(inode, xattrBlock))
        {
            list = await _reader.Read(inodeNumber, inode, token);
            foreach (var problem in list.Problems)
            {
                AddIssue(problem.Type, problem.Block == 0 ? inodeNumber : problem.Block, null,
                    $"Inode {inodeNumber}: {problem.Message}", canFix: problem.Type != "ExtentHeader");
            }

            if (list.RootInvalid)
            {
                _blocksUnknown = true;
            }

            if (list.InodeChanged)
            {
                MarkInodeDirty(inodeNumber, inode);
            }

            foreach (var (block, data) in list.ChangedBlocks)
            {
                MarkBlockDirty(block, data);
            }

            foreach (var extent in list.Extents)
            {
                Claim(state, extent.Physical, extent.Length);
            }

            foreach (var block in list.MetaBlocks)
            {
                Claim(state, block, 1);
            }

            if (state.IsDirectory || state.IsSystem)
            {
                state.Extents = list.Extents;
            }
        }

        if (xattrBlock != 0)
        {
            await CheckXattrBlock(state, inode, xattrBlock, token);
        }

        if (list is { RootInvalid: true })
        {
            return;
        }

        CheckBlocksCount(state, inode, list);
        CheckSize(state, inode, list);
    }

    private async Task CheckBadBlocksInode(ExtInode inode, CancellationToken token)
    {
        if (Enumerable.Range(0, 15).All(i => inode.GetBlockPointer(i) == 0))
        {
            return;
        }

        var state = new InodeState(BadBlocksInode, inode) { IsSystem = true };
        _inodes[BadBlocksInode] = state;
        var list = await _reader.Read(BadBlocksInode, inode, token);
        foreach (var problem in list.Problems)
        {
            AddIssue(problem.Type, BadBlocksInode, null, $"Bad blocks inode: {problem.Message}");
        }

        if (list.InodeChanged)
        {
            MarkInodeDirty(BadBlocksInode, inode);
        }

        foreach (var (block, data) in list.ChangedBlocks)
        {
            MarkBlockDirty(block, data);
        }

        foreach (var extent in list.Extents)
        {
            Claim(state, extent.Physical, extent.Length);
        }

        foreach (var block in list.MetaBlocks)
        {
            Claim(state, block, 1);
        }
    }

    private void CheckResizeInode(ExtInode inode)
    {
        var state = new InodeState(ResizeInode, inode) { IsSystem = true };
        _inodes[ResizeInode] = state;
        var doubleIndirect = inode.GetBlockPointer(ExtInode.DoubleIndirectBlock);
        if (doubleIndirect == 0)
        {
            return;
        }

        if (!_volume.IsValidBlock(doubleIndirect))
        {
            AddIssue("ResizeInode", ResizeInode, null,
                $"Resize inode has double indirect block {doubleIndirect} outside file system", canFix: false);
            return;
        }

        Claim(state, doubleIndirect, 1);
    }

    /// <summary>
    /// Claim blocks for inode. Blocks used by metadata or another inode are reported and not claimed.
    /// </summary>
    private void Claim(InodeState state, long start, long count)
    {
        var end = start + count;
        var block = start;
        var conflicts = new List<(long Start, long End)>();
        while (block < end)
        {
            var conflict = NextUsed(block, end);
            if (conflict < 0)
            {
                ClaimRange(state, block, end - block);
                break;
            }

            if (conflict > block)
            {
                ClaimRange(state, block, conflict - block);
            }

            var conflictEnd = conflict;
            while (conflictEnd < end && (_metadata[conflictEnd] || _owned[conflictEnd]))
            {
                conflictEnd++;
            }

            conflicts.Add((conflict, conflictEnd));
            block = conflictEnd;
        }

        foreach (var (conflictStart, conflictEnd) in conflicts)
        {
            AddIssue("DuplicateBlocks", state.Number, null,
                $"Inode {state.Number} uses blocks {conflictStart}-{conflictEnd - 1}, which are used by file system metadata or another inode",
                canFix: false);
        }
    }

    private long NextUsed(long start, long end)
    {
        var metadata = _metadata.NextSet(start, end);
        var owned = _owned.NextSet(start, end);
        if (metadata < 0)
        {
            return owned;
        }

        return owned < 0 ? metadata : Math.Min(metadata, owned);
    }

    private void ClaimRange(InodeState state, long start, long count)
    {
        _owned.SetRange(start, count, true);
        state.Claimed.Add((start, count));
    }

    private void Unclaim(InodeState state)
    {
        foreach (var (start, count) in state.Claimed)
        {
            _owned.SetRange(start, count, false);
        }

        state.Claimed.Clear();
        if (state.XattrBlock != 0 && _xattrBlocks.TryGetValue(state.XattrBlock, out var xattr) &&
            --xattr.References == 0)
        {
            _owned[state.XattrBlock] = false;
        }
    }

    private async Task CheckXattrBlock(InodeState state, ExtInode inode, long block, CancellationToken token)
    {
        if (_xattrBlocks.TryGetValue(block, out var xattr))
        {
            if (xattr.Valid)
            {
                xattr.References++;
                state.XattrBlock = block;
                return;
            }

            ClearXattrBlock(state, inode, block, "is invalid");
            return;
        }

        byte[] data = null;
        if (_volume.IsValidBlock(block) && !_metadata[block] && !_owned[block])
        {
            try
            {
                data = await ReadBlock(block, token);
            }
            catch (Exception e) when (e is IOException or EndOfStreamException)
            {
                data = null;
            }
        }

        if (data == null || BinaryPrimitives.ReadUInt32LittleEndian(data) != XattrMagic ||
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8)) != 1)
        {
            _xattrBlocks[block] = new XattrState { Valid = false };
            ClearXattrBlock(state, inode, block, "is invalid, outside file system or used by another inode");
            return;
        }

        if (_volume.HasMetadataCsum &&
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x10)) !=
            ExtFileSystemState.CalculateXattrChecksum(_volume, data, block))
        {
            AddIssue("XattrChecksum", block, null,
                $"Extended attribute block {block} of inode {state.Number} has invalid checksum");
            data = (byte[])data.Clone();
            ExtFileSystemState.UpdateXattrChecksum(_volume, data, block);
            MarkBlockDirty(block, data);
        }

        _owned[block] = true;
        _xattrBlocks[block] = new XattrState
        {
            Valid = true,
            References = 1,
            RefCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4))
        };
        state.XattrBlock = block;
    }

    private void ClearXattrBlock(InodeState state, ExtInode inode, long block, string reason)
    {
        AddIssue("XattrBlock", state.Number, null,
            $"Inode {state.Number} has extended attribute block {block}, which {reason}, and extended attribute block is cleared");
        inode.SetFileAcl(0, _volume.Is64Bit);
        MarkInodeDirty(state.Number, inode);
    }

    private void CheckBlocksCount(InodeState state, ExtInode inode, ExtInodeBlockList list)
    {
        var blocks = (list?.DataBlocks ?? 0) + (list?.MetaBlocks.Count ?? 0) + (state.XattrBlock != 0 ? 1 : 0);
        var expected = blocks * inode.GetBlocksPerFileSystemBlock(_volume.HasHugeFile, BlockSize);
        var actual = inode.GetBlocks(_volume.HasHugeFile);
        if (actual == expected)
        {
            return;
        }

        AddIssue("InodeBlocks", state.Number, null, $"Inode {state.Number} has i_blocks {actual}, should be {expected}");
        inode.SetBlocks(expected, _volume.HasHugeFile);
        MarkInodeDirty(state.Number, inode);
    }

    private void CheckSize(InodeState state, ExtInode inode, ExtInodeBlockList list)
    {
        if (list == null || (!state.IsDirectory && !state.IsRegular))
        {
            return;
        }

        var end = list.Extents.Count == 0 ? 0 : list.Extents.Max(x => x.Logical + x.Length);
        long expected;
        if (state.IsDirectory)
        {
            expected = end * BlockSize;
            if (inode.Size == expected)
            {
                return;
            }
        }
        else
        {
            var initialized = list.Extents.Where(x => !x.Uninit).ToList();
            if (initialized.Count == 0)
            {
                return;
            }

            var lastInitialized = initialized.Max(x => x.Logical + x.Length) - 1;
            if (inode.Size >= lastInitialized * BlockSize)
            {
                return;
            }

            expected = end * BlockSize;
        }

        AddIssue("InodeSize", state.Number, null, $"Inode {state.Number} has i_size {inode.Size}, should be {expected}");
        inode.Size = expected;
        state.Size = expected;
        MarkInodeDirty(state.Number, inode);
    }

    private void ClearInode(uint inodeNumber, ExtInode inode)
    {
        inode.LinksCount = 0;
        inode.Dtime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        MarkInodeDirty(inodeNumber, inode);
    }

    private async Task ClearInode(InodeState state, CancellationToken token)
    {
        ClearInode(state.Number, await GetInode(state.Number, token));
        Unclaim(state);
        _inodes.Remove(state.Number);
    }

    /// <summary>
    /// Get inode in use. Inodes in groups with inode uninit flag or after unused inodes count are read, if they
    /// are referenced by a directory entry and are checked, if they are in use.
    /// </summary>
    private async Task<InodeState> GetInodeInUse(uint inodeNumber, CancellationToken token)
    {
        if (_inodes.TryGetValue(inodeNumber, out var state))
        {
            return state;
        }

        var group = (inodeNumber - 1) / _volume.InodesPerGroup;
        var index = (inodeNumber - 1) % _volume.InodesPerGroup;
        if (index < GetScannedInodes(group) || !_lazyChecked.Add(inodeNumber))
        {
            return null;
        }

        ExtInode inode;
        try
        {
            inode = await _volume.ReadInode(inodeNumber, token);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }

        if (inode.LinksCount == 0 || inode.Mode == 0 || !inode.HasValidType)
        {
            return null;
        }

        AddIssue("InodeInUnusedArea", inodeNumber, null,
            $"Inode {inodeNumber} is in use, but is in unused inodes area of group {group}");
        await CheckInode(inodeNumber, inode, token);
        return _inodes.GetValueOrDefault(inodeNumber);
    }
}

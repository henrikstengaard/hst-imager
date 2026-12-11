using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Reads and remaps ext2/ext3 block maps, which have 12 direct blocks, an indirect, a double indirect and a triple
/// indirect block in i_block of inode.
/// </summary>
public static class ExtBlockMap
{
    private const int DirectBlocks = 12;

    /// <summary>
    /// Read data blocks as runs and indirect blocks used by block map of inode.
    /// </summary>
    public static async Task<Result> Read(ExtVolume volume, uint inodeNumber, ExtInode inode,
        List<ExtExtent> runs, List<long> indirectBlocks, CancellationToken token)
    {
        for (var i = 0; i < DirectBlocks; i++)
        {
            var block = inode.GetBlockPointer(i);
            if (block != 0 && !AddRun(volume, runs, i, block))
            {
                return new Result(CreateError(inodeNumber));
            }
        }

        var pointersPerBlock = volume.BlockSize / 4L;
        long logical = DirectBlocks;
        var span = pointersPerBlock;
        for (var level = 1; level <= 3; level++)
        {
            var block = inode.GetBlockPointer(DirectBlocks - 1 + level);
            if (block != 0)
            {
                var result = await ReadIndirect(volume, inodeNumber, block, level, logical, runs, indirectBlocks,
                    token);
                if (result.IsFaulted)
                {
                    return result;
                }
            }

            logical += span;
            span *= pointersPerBlock;
        }

        return new Result();
    }

    private static Error CreateError(uint inodeNumber) =>
        ExtVolume.CreateError($"Inode {inodeNumber} has block outside file system");

    private static async Task<Result> ReadIndirect(ExtVolume volume, uint inodeNumber, long block, int level,
        long logical, List<ExtExtent> runs, List<long> indirectBlocks, CancellationToken token)
    {
        if (!volume.IsValidBlock(block))
        {
            return new Result(CreateError(inodeNumber));
        }

        indirectBlocks.Add(block);
        var data = await volume.ReadBlock(block, token);
        var pointersPerBlock = volume.BlockSize / 4;
        long childSpan = 1;
        for (var i = 1; i < level; i++)
        {
            childSpan *= pointersPerBlock;
        }

        for (var i = 0; i < pointersPerBlock; i++)
        {
            var child = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4));
            if (child == 0)
            {
                continue;
            }

            var childLogical = logical + i * childSpan;
            if (level == 1)
            {
                if (!AddRun(volume, runs, childLogical, child))
                {
                    return new Result(CreateError(inodeNumber));
                }

                continue;
            }

            var result = await ReadIndirect(volume, inodeNumber, child, level - 1, childLogical, runs,
                indirectBlocks, token);
            if (result.IsFaulted)
            {
                return result;
            }
        }

        return new Result();
    }

    private static bool AddRun(ExtVolume volume, List<ExtExtent> runs, long logical, long physical)
    {
        if (!volume.IsValidBlock(physical))
        {
            return false;
        }

        if (runs.Count > 0)
        {
            var last = runs[^1];
            if (last.Logical + last.Length == logical && last.Physical + last.Length == physical)
            {
                runs[^1] = last with { Length = last.Length + 1 };
                return true;
            }
        }

        runs.Add(new ExtExtent(logical, physical, 1, false));
        return true;
    }

    /// <summary>
    /// Remap data and indirect blocks in block map of inode. Indirect blocks are read from their new location,
    /// where they must have been copied to, and are written, if their pointers are changed.
    /// </summary>
    public static async Task Remap(ExtVolume volume, ExtInode inode, Func<long, long> map, CancellationToken token)
    {
        for (var i = 0; i < DirectBlocks + 3; i++)
        {
            long block = inode.GetBlockPointer(i);
            if (block == 0)
            {
                continue;
            }

            var newBlock = map(block);
            if (newBlock != block)
            {
                inode.SetBlockPointer(i, (uint)newBlock);
            }

            if (i >= DirectBlocks)
            {
                await RemapIndirect(volume, newBlock, i - DirectBlocks + 1, map, token);
            }
        }
    }

    private static async Task RemapIndirect(ExtVolume volume, long block, int level, Func<long, long> map,
        CancellationToken token)
    {
        var data = await volume.ReadBlock(block, token);
        var changed = false;
        for (var i = 0; i < volume.BlockSize / 4; i++)
        {
            long child = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4));
            if (child == 0)
            {
                continue;
            }

            var newChild = map(child);
            if (newChild != child)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), (uint)newChild);
                changed = true;
            }

            if (level > 1)
            {
                await RemapIndirect(volume, newChild, level - 1, map, token);
            }
        }

        if (changed)
        {
            await volume.WriteBlock(block, data);
        }
    }
}

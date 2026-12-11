using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Problem found reading extent tree or block map of an inode.
/// </summary>
/// <param name="Type">Type of problem, e.g. "ExtentTree".</param>
/// <param name="Block">Block problem was found in, 0 if found in inode.</param>
/// <param name="Message">Message.</param>
public record ExtBlockProblem(string Type, long Block, string Message);

/// <summary>
/// Blocks used by an inode read from its extent tree or block map.
/// </summary>
public class ExtInodeBlockList
{
    /// <summary>
    /// Data blocks as extents sorted by logical block.
    /// </summary>
    public List<ExtExtent> Extents { get; } = [];

    /// <summary>
    /// Extent tree index and leaf blocks or indirect blocks.
    /// </summary>
    public List<long> MetaBlocks { get; } = [];

    /// <summary>
    /// Problems found, which are fixed in inode data and changed blocks.
    /// </summary>
    public List<ExtBlockProblem> Problems { get; } = [];

    /// <summary>
    /// Extent tree root in inode is invalid, so blocks used by inode are unknown.
    /// </summary>
    public bool RootInvalid { get; set; }

    /// <summary>
    /// Inode data was changed by removing invalid extents or block pointers.
    /// </summary>
    public bool InodeChanged { get; set; }

    /// <summary>
    /// Extent tree or indirect blocks changed by removing invalid extents or block pointers or updating checksums.
    /// </summary>
    public Dictionary<long, byte[]> ChangedBlocks { get; } = new();

    public long DataBlocks
    {
        get
        {
            long blocks = 0;
            foreach (var extent in Extents)
            {
                blocks += extent.Length;
            }

            return blocks;
        }
    }
}

/// <summary>
/// Reads extent trees and block maps of inodes in damaged ext file systems. Invalid extents, index entries and
/// block pointers, which are outside file system, overlapping or point to unreadable or invalid tree blocks, are
/// removed from inode data and blocks, like e2fsck does. Extent tree blocks with invalid checksums get their
/// checksums updated. Changes are only made in memory and must be written by caller.
/// </summary>
public class ExtInodeBlockReader
{
    private const int MaxDepth = 5;
    private const int DirectBlocks = 12;

    private readonly ExtVolume _volume;
    private readonly Func<long, CancellationToken, Task<byte[]>> _readBlock;

    /// <summary>
    /// Create reader for volume. Blocks are read with read block function, which can return cached blocks changed
    /// by caller.
    /// </summary>
    public ExtInodeBlockReader(ExtVolume volume, Func<long, CancellationToken, Task<byte[]>> readBlock)
    {
        _volume = volume;
        _readBlock = readBlock;
    }

    /// <summary>
    /// Read blocks used by extent tree or block map of inode.
    /// </summary>
    public async Task<ExtInodeBlockList> Read(uint inodeNumber, ExtInode inode, CancellationToken token)
    {
        var list = new ExtInodeBlockList();
        if (inode.HasFlag(ExtInode.FlagExtents))
        {
            await ReadExtentTree(inodeNumber, inode, list, token);
        }
        else
        {
            await ReadBlockMap(inode, list, token);
        }

        list.Extents.Sort((a, b) => a.Logical.CompareTo(b.Logical));
        return list;
    }

    private async Task ReadExtentTree(uint inodeNumber, ExtInode inode, ExtInodeBlockList list,
        CancellationToken token)
    {
        var root = inode.Block.ToArray();
        if (!IsValidHeader(root, true, -1))
        {
            list.RootInvalid = true;
            list.Problems.Add(new ExtBlockProblem("ExtentHeader", 0, "Extent tree root in inode has invalid header"));
            return;
        }

        var seed = _volume.HasMetadataCsum
            ? ExtInode.GetInodeSeed(_volume.CsumSeed, inodeNumber, inode.Generation)
            : 0;
        var visited = new HashSet<long>();
        var next = 0L;
        if (await ReadNode(root, 0, seed, list, visited, () => next, x => next = x, token))
        {
            root.CopyTo(inode.Block);
            list.InodeChanged = true;
        }
    }

    /// <summary>
    /// Header has extent magic, entries not larger than max, max fitting in node and depth not larger than max
    /// depth and expected depth, if expected depth isn't negative.
    /// </summary>
    private bool IsValidHeader(byte[] node, bool isRoot, int expectedDepth)
    {
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(0));
        var entries = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(2));
        var max = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(4));
        var depth = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(6));
        var size = isRoot ? ExtInode.BlockSize : _volume.BlockSize - (_volume.HasMetadataCsum ? 4 : 0);
        return magic == ExtExtentTree.Magic && entries <= max && max > 0 &&
               ExtExtentTree.HeaderSize + max * ExtExtentTree.EntrySize <= size && depth <= MaxDepth &&
               (expectedDepth < 0 || depth == expectedDepth);
    }

    /// <summary>
    /// Read extents and child nodes of node removing invalid entries. Returns true, if node was changed.
    /// </summary>
    private async Task<bool> ReadNode(byte[] node, long nodeBlock, uint seed, ExtInodeBlockList list,
        HashSet<long> visited, Func<long> getNext, Action<long> setNext, CancellationToken token)
    {
        var depth = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(6));
        var changed = false;
        var i = 0;
        while (i < BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(2)))
        {
            var offset = ExtExtentTree.HeaderSize + i * ExtExtentTree.EntrySize;
            var logical = (long)BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(offset));
            if (depth == 0)
            {
                long length = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(offset + 4));
                var physical = BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(offset + 8)) |
                               (long)BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(offset + 6)) << 32;
                var uninit = length > ExtExtentTree.MaxInitLength;
                if (uninit)
                {
                    length -= ExtExtentTree.MaxInitLength;
                }

                string problem = null;
                if (length == 0 || !_volume.IsValidBlock(physical) || !_volume.IsValidBlock(physical + length - 1))
                {
                    problem = $"Extent at logical block {logical} with blocks {physical}-{physical + length - 1} is outside file system";
                }
                else if (logical < getNext() || logical + length > 1L << 32)
                {
                    problem = $"Extent at logical block {logical} is overlapping or out of order";
                }

                if (problem != null)
                {
                    list.Problems.Add(new ExtBlockProblem("ExtentTree", nodeBlock, problem));
                    RemoveEntry(node, i);
                    changed = true;
                    continue;
                }

                list.Extents.Add(new ExtExtent(logical, physical, length, uninit));
                setNext(logical + length);
                i++;
                continue;
            }

            var child = BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(offset + 4)) |
                        (long)BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(offset + 8)) << 32;
            var childNode = _volume.IsValidBlock(child) && visited.Add(child)
                ? await TryReadBlock(child, token)
                : null;
            if (childNode == null || !IsValidHeader(childNode, false, depth - 1))
            {
                list.Problems.Add(new ExtBlockProblem("ExtentTree", nodeBlock,
                    $"Extent tree index at logical block {logical} points to invalid tree block {child}"));
                RemoveEntry(node, i);
                changed = true;
                continue;
            }

            list.MetaBlocks.Add(child);
            var childChanged = false;
            if (_volume.HasMetadataCsum && !IsChecksumValid(childNode, seed))
            {
                list.Problems.Add(new ExtBlockProblem("ExtentChecksum", child,
                    $"Extent tree block {child} has invalid checksum"));
                childChanged = true;
            }

            childChanged |= await ReadNode(childNode, child, seed, list, visited, getNext, setNext, token);
            if (childChanged)
            {
                UpdateChecksum(childNode, seed);
                list.ChangedBlocks[child] = childNode;
            }

            i++;
        }

        return changed;
    }

    private async Task<byte[]> TryReadBlock(long block, CancellationToken token)
    {
        try
        {
            return (byte[])(await _readBlock(block, token)).Clone();
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }
    }

    private static void RemoveEntry(byte[] node, int index)
    {
        var entries = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(2));
        var offset = ExtExtentTree.HeaderSize + index * ExtExtentTree.EntrySize;
        var end = ExtExtentTree.HeaderSize + entries * ExtExtentTree.EntrySize;
        Array.Copy(node, offset + ExtExtentTree.EntrySize, node, offset, end - offset - ExtExtentTree.EntrySize);
        Array.Clear(node, end - ExtExtentTree.EntrySize, ExtExtentTree.EntrySize);
        BinaryPrimitives.WriteUInt16LittleEndian(node.AsSpan(2), (ushort)(entries - 1));
    }

    private static int GetTailOffset(byte[] node) => ExtExtentTree.HeaderSize +
                                                    BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(4)) *
                                                    ExtExtentTree.EntrySize;

    private static bool IsChecksumValid(byte[] node, uint seed)
    {
        var tailOffset = GetTailOffset(node);
        return BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(tailOffset)) ==
               ExtCrc.Crc32C(seed, node.AsSpan(0, tailOffset));
    }

    private void UpdateChecksum(byte[] node, uint seed)
    {
        if (!_volume.HasMetadataCsum)
        {
            return;
        }

        var tailOffset = GetTailOffset(node);
        BinaryPrimitives.WriteUInt32LittleEndian(node.AsSpan(tailOffset),
            ExtCrc.Crc32C(seed, node.AsSpan(0, tailOffset)));
    }

    private async Task ReadBlockMap(ExtInode inode, ExtInodeBlockList list, CancellationToken token)
    {
        for (var i = 0; i < DirectBlocks; i++)
        {
            var block = inode.GetBlockPointer(i);
            if (block == 0)
            {
                continue;
            }

            if (!_volume.IsValidBlock(block))
            {
                list.Problems.Add(new ExtBlockProblem("BlockMap", 0,
                    $"Block {block} at logical block {i} is outside file system"));
                inode.SetBlockPointer(i, 0);
                list.InodeChanged = true;
                continue;
            }

            AddRun(list.Extents, i, block);
        }

        var pointersPerBlock = _volume.BlockSize / 4L;
        long logical = DirectBlocks;
        var span = pointersPerBlock;
        var visited = new HashSet<long>();
        for (var level = 1; level <= 3; level++)
        {
            var index = DirectBlocks - 1 + level;
            var block = inode.GetBlockPointer(index);
            if (block != 0)
            {
                var indirect = _volume.IsValidBlock(block) && visited.Add(block)
                    ? await TryReadBlock(block, token)
                    : null;
                if (indirect == null)
                {
                    list.Problems.Add(new ExtBlockProblem("BlockMap", 0,
                        $"Indirect block {block} at level {level} is outside file system or can't be read"));
                    inode.SetBlockPointer(index, 0);
                    list.InodeChanged = true;
                }
                else
                {
                    await ReadIndirect(indirect, block, level, logical, list, visited, token);
                }
            }

            logical += span;
            span *= pointersPerBlock;
        }
    }

    private async Task ReadIndirect(byte[] data, long block, int level, long logical, ExtInodeBlockList list,
        HashSet<long> visited, CancellationToken token)
    {
        list.MetaBlocks.Add(block);
        var pointersPerBlock = _volume.BlockSize / 4;
        long childSpan = 1;
        for (var i = 1; i < level; i++)
        {
            childSpan *= pointersPerBlock;
        }

        var changed = false;
        for (var i = 0; i < pointersPerBlock; i++)
        {
            long child = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i * 4));
            if (child == 0)
            {
                continue;
            }

            var childLogical = logical + i * childSpan;
            if (level == 1)
            {
                if (!_volume.IsValidBlock(child))
                {
                    list.Problems.Add(new ExtBlockProblem("BlockMap", block,
                        $"Block {child} at logical block {childLogical} is outside file system"));
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), 0);
                    changed = true;
                    continue;
                }

                AddRun(list.Extents, childLogical, child);
                continue;
            }

            var indirect = _volume.IsValidBlock(child) && visited.Add(child)
                ? await TryReadBlock(child, token)
                : null;
            if (indirect == null)
            {
                list.Problems.Add(new ExtBlockProblem("BlockMap", block,
                    $"Indirect block {child} at level {level - 1} is outside file system or can't be read"));
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i * 4), 0);
                changed = true;
                continue;
            }

            await ReadIndirect(indirect, child, level - 1, childLogical, list, visited, token);
        }

        if (changed)
        {
            list.ChangedBlocks[block] = data;
        }
    }

    private static void AddRun(List<ExtExtent> runs, long logical, long physical)
    {
        if (runs.Count > 0)
        {
            var last = runs[^1];
            if (last.Logical + last.Length == logical && last.Physical + last.Length == physical)
            {
                runs[^1] = last with { Length = last.Length + 1 };
                return;
            }
        }

        runs.Add(new ExtExtent(logical, physical, 1, false));
    }
}

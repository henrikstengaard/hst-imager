using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Range of blocks used by a file. Uninitialized extents have blocks allocated, which are read as zeros.
/// </summary>
public readonly record struct ExtExtent(long Logical, long Physical, long Length, bool Uninit);

/// <summary>
/// Reads and builds ext4 extent trees, which have a root with up to 4 entries in i_block of inode and index and
/// leaf nodes in blocks.
/// </summary>
public static class ExtExtentTree
{
    public const ushort Magic = 0xf30a;
    public const int HeaderSize = 12;
    public const int EntrySize = 12;
    public const int RootEntries = 4;
    public const int MaxInitLength = 32768;
    public const int MaxUninitLength = 32767;
    private const int MaxDepth = 5;

    /// <summary>
    /// Read extents and blocks used by extent tree of inode. Checksums of extent tree blocks are verified, if file
    /// system has metadata_csum feature.
    /// </summary>
    public static async Task<Result> Read(ExtVolume volume, uint inodeNumber, ExtInode inode,
        List<ExtExtent> extents, List<long> treeBlocks, CancellationToken token)
    {
        var seed = volume.HasMetadataCsum
            ? ExtInode.GetInodeSeed(volume.CsumSeed, inodeNumber, inode.Generation)
            : 0;
        var result = await ReadNode(volume, inodeNumber, inode.Block.ToArray(), -1, seed, extents, treeBlocks,
            token);
        if (result.IsFaulted)
        {
            return result;
        }

        long next = 0;
        foreach (var extent in extents)
        {
            if (extent.Logical < next)
            {
                return new Result(CreateError(inodeNumber, "extents are overlapping or out of order"));
            }

            next = extent.Logical + extent.Length;
        }

        return new Result();
    }

    private static Error CreateError(uint inodeNumber, string message) =>
        ExtVolume.CreateError($"Inode {inodeNumber} has invalid extent tree, {message}");

    private static async Task<Result> ReadNode(ExtVolume volume, uint inodeNumber, byte[] node, int expectedDepth,
        uint seed, List<ExtExtent> extents, List<long> treeBlocks, CancellationToken token)
    {
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(0));
        var entries = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(2));
        var max = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(4));
        var depth = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(6));
        if (magic != Magic || entries > max || HeaderSize + max * EntrySize > node.Length || depth > MaxDepth ||
            (expectedDepth >= 0 && depth != expectedDepth))
        {
            return new Result(CreateError(inodeNumber, "invalid header"));
        }

        for (var i = 0; i < entries; i++)
        {
            var offset = HeaderSize + i * EntrySize;
            var logical = BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(offset));
            if (depth == 0)
            {
                long length = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(offset + 4));
                var physical = BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(offset + 8)) |
                               (long)BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(offset + 6)) << 32;
                var uninit = length > MaxInitLength;
                if (uninit)
                {
                    length -= MaxInitLength;
                }

                if (length == 0 || !volume.IsValidBlock(physical) || !volume.IsValidBlock(physical + length - 1))
                {
                    return new Result(CreateError(inodeNumber, "extent is outside file system"));
                }

                extents.Add(new ExtExtent(logical, physical, length, uninit));
                continue;
            }

            var child = BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(offset + 4)) |
                        (long)BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(offset + 8)) << 32;
            if (!volume.IsValidBlock(child))
            {
                return new Result(CreateError(inodeNumber, "index node is outside file system"));
            }

            treeBlocks.Add(child);
            var childNode = await volume.ReadBlock(child, token);
            if (volume.HasMetadataCsum)
            {
                var childMax = BinaryPrimitives.ReadUInt16LittleEndian(childNode.AsSpan(4));
                var tailOffset = HeaderSize + childMax * EntrySize;
                if (tailOffset + 4 > childNode.Length ||
                    BinaryPrimitives.ReadUInt32LittleEndian(childNode.AsSpan(tailOffset)) !=
                    ExtCrc.Crc32C(seed, childNode.AsSpan(0, tailOffset)))
                {
                    return new Result(CreateError(inodeNumber, $"block {child} has invalid checksum"));
                }
            }

            var result = await ReadNode(volume, inodeNumber, childNode, depth - 1, seed, extents, treeBlocks,
                token);
            if (result.IsFaulted)
            {
                return result;
            }
        }

        return new Result();
    }

    /// <summary>
    /// Merge extents, which are logical and physical contiguous with same initialized state.
    /// </summary>
    public static List<ExtExtent> Merge(IEnumerable<ExtExtent> extents)
    {
        var merged = new List<ExtExtent>();
        foreach (var extent in extents)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                var maxLength = extent.Uninit ? MaxUninitLength : MaxInitLength;
                if (last.Uninit == extent.Uninit && last.Logical + last.Length == extent.Logical &&
                    last.Physical + last.Length == extent.Physical && last.Length + extent.Length <= maxLength)
                {
                    merged[^1] = last with { Length = last.Length + extent.Length };
                    continue;
                }
            }

            merged.Add(extent);
        }

        return merged;
    }

    /// <summary>
    /// Get number of blocks used by an extent tree with extents.
    /// </summary>
    public static int GetTreeBlocks(int extentCount, int blockSize)
    {
        if (extentCount <= RootEntries)
        {
            return 0;
        }

        var entriesPerBlock = (blockSize - HeaderSize) / EntrySize;
        var level = (extentCount + entriesPerBlock - 1) / entriesPerBlock;
        var total = level;
        while (level > RootEntries)
        {
            level = (level + entriesPerBlock - 1) / entriesPerBlock;
            total += level;
        }

        return total;
    }

    /// <summary>
    /// Build extent tree with extents using tree blocks, which must be the number of blocks returned by
    /// GetTreeBlocks. Returns 60 bytes root for i_block of inode and data for tree blocks. Checksums of tree blocks
    /// are calculated with seed of inode, if file system has metadata_csum feature.
    /// </summary>
    public static (byte[] Root, List<(long Block, byte[] Data)> Nodes) Build(IReadOnlyList<ExtExtent> extents,
        IReadOnlyList<long> treeBlocks, int blockSize, bool hasMetadataCsum, uint seed)
    {
        if (treeBlocks.Count != GetTreeBlocks(extents.Count, blockSize))
        {
            throw new ArgumentException("Invalid number of tree blocks", nameof(treeBlocks));
        }

        var root = new byte[ExtInode.BlockSize];
        var nodes = new List<(long Block, byte[] Data)>();
        if (extents.Count <= RootEntries)
        {
            WriteHeader(root, extents.Count, RootEntries, 0);
            for (var i = 0; i < extents.Count; i++)
            {
                WriteExtent(root, HeaderSize + i * EntrySize, extents[i]);
            }

            return (root, nodes);
        }

        var entriesPerBlock = (blockSize - HeaderSize) / EntrySize;
        var treeBlockIndex = 0;
        var entries = new List<(long Logical, long Block)>();
        for (var i = 0; i < extents.Count; i += entriesPerBlock)
        {
            var count = Math.Min(entriesPerBlock, extents.Count - i);
            var data = new byte[blockSize];
            WriteHeader(data, count, entriesPerBlock, 0);
            for (var j = 0; j < count; j++)
            {
                WriteExtent(data, HeaderSize + j * EntrySize, extents[i + j]);
            }

            var block = treeBlocks[treeBlockIndex++];
            nodes.Add((block, data));
            entries.Add((extents[i].Logical, block));
        }

        var depth = 1;
        while (entries.Count > RootEntries)
        {
            var next = new List<(long Logical, long Block)>();
            for (var i = 0; i < entries.Count; i += entriesPerBlock)
            {
                var count = Math.Min(entriesPerBlock, entries.Count - i);
                var data = new byte[blockSize];
                WriteHeader(data, count, entriesPerBlock, depth);
                for (var j = 0; j < count; j++)
                {
                    WriteIndex(data, HeaderSize + j * EntrySize, entries[i + j]);
                }

                var block = treeBlocks[treeBlockIndex++];
                nodes.Add((block, data));
                next.Add((entries[i].Logical, block));
            }

            entries = next;
            depth++;
        }

        WriteHeader(root, entries.Count, RootEntries, depth);
        for (var i = 0; i < entries.Count; i++)
        {
            WriteIndex(root, HeaderSize + i * EntrySize, entries[i]);
        }

        if (hasMetadataCsum)
        {
            var tailOffset = HeaderSize + entriesPerBlock * EntrySize;
            foreach (var (_, data) in nodes)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(tailOffset),
                    ExtCrc.Crc32C(seed, data.AsSpan(0, tailOffset)));
            }
        }

        return (root, nodes);
    }

    private static void WriteHeader(byte[] data, int entries, int max, int depth)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)entries);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), (ushort)max);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(6), (ushort)depth);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), 0);
    }

    private static void WriteExtent(byte[] data, int offset, ExtExtent extent)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), (uint)extent.Logical);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 4),
            (ushort)(extent.Uninit ? extent.Length + MaxInitLength : extent.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 6), (ushort)(extent.Physical >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 8), (uint)extent.Physical);
    }

    private static void WriteIndex(byte[] data, int offset, (long Logical, long Block) entry)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), (uint)entry.Logical);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset + 4), (uint)entry.Block);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 8), (ushort)(entry.Block >> 32));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 10), 0);
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Directory blocks with linear directory entries, leaf blocks with checksum tail and hashed directory index (htree)
/// root and node blocks.
/// </summary>
public static class ExtDirectory
{
    public const int TailSize = 12;
    private const byte TailFileType = 0xde;
    private const int DxRootInfoOffset = 24;
    private const int DxNodeCountOffset = 8;
    private const int DxEntrySize = 8;
    private const int DxTailSize = 8;

    public static int GetRecordLength(byte[] block, int offset, int blockSize)
    {
        int length = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(offset + 4));
        if (blockSize < 65536)
        {
            return length;
        }

        return length is 65535 or 0 ? blockSize : (length & 65532) | ((length & 3) << 16);
    }

    /// <summary>
    /// Write record length of directory entry at offset in block. Record lengths of 65536 bytes are encoded for
    /// 64 KB blocks.
    /// </summary>
    public static void SetRecordLength(byte[] block, int offset, int blockSize, int length)
    {
        var value = blockSize < 65536
            ? length
            : length == blockSize
                ? 65535
                : (length & 65532) | ((length >> 16) & 3);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(offset + 4), (ushort)value);
    }

    /// <summary>
    /// Remap inode numbers in directory entries in block. Returns null, if block has invalid directory entries,
    /// or if inode numbers are changed.
    /// </summary>
    public static bool? RemapEntries(byte[] block, int blockSize, IReadOnlyDictionary<uint, uint> inodeMap)
    {
        var changed = false;
        var offset = 0;
        while (offset < blockSize)
        {
            if (offset + 8 > blockSize)
            {
                return null;
            }

            var recordLength = GetRecordLength(block, offset, blockSize);
            if (recordLength < 8 || (recordLength & 3) != 0 || offset + recordLength > blockSize)
            {
                return null;
            }

            var inode = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset));
            if (inode != 0 && inodeMap.TryGetValue(inode, out var newInode))
            {
                BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(offset), newInode);
                changed = true;
            }

            offset += recordLength;
        }

        return changed;
    }

    /// <summary>
    /// Leaf block ends with checksum tail, which is a fake directory entry with 12 bytes record length.
    /// </summary>
    public static bool HasTail(byte[] block, int blockSize)
    {
        var offset = blockSize - TailSize;
        return BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset)) == 0 &&
               BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(offset + 4)) == TailSize &&
               block[offset + 6] == 0 && block[offset + 7] == TailFileType;
    }

    public static uint CalculateTailChecksum(byte[] block, int blockSize, uint inodeSeed) =>
        ExtCrc.Crc32C(inodeSeed, block.AsSpan(0, blockSize - TailSize));

    public static bool IsTailChecksumValid(byte[] block, int blockSize, uint inodeSeed) =>
        BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(blockSize - 4)) ==
        CalculateTailChecksum(block, blockSize, inodeSeed);

    public static void UpdateTailChecksum(byte[] block, int blockSize, uint inodeSeed) =>
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(blockSize - 4),
            CalculateTailChecksum(block, blockSize, inodeSeed));

    /// <summary>
    /// Get number of index levels below root in hashed directory index root block.
    /// </summary>
    public static int GetDxIndirectLevels(byte[] root) => root[DxRootInfoOffset + 6];

    /// <summary>
    /// Get offset, limit and count of entries in hashed directory index root or node block. Returns null, if
    /// block doesn't have valid entries.
    /// </summary>
    public static (int CountOffset, int Limit, int Count)? GetDxCountLimit(byte[] block, bool isRoot, int blockSize,
        bool hasMetadataCsum)
    {
        var countOffset = isRoot ? DxRootInfoOffset + block[DxRootInfoOffset + 5] : DxNodeCountOffset;
        if (countOffset + 4 > blockSize)
        {
            return null;
        }

        var limit = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(countOffset));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(countOffset + 2));
        if (count == 0 || count > limit ||
            countOffset + limit * DxEntrySize + (hasMetadataCsum ? DxTailSize : 0) > blockSize)
        {
            return null;
        }

        return (countOffset, limit, count);
    }

    /// <summary>
    /// Get logical blocks of child nodes in hashed directory index root or node block.
    /// </summary>
    public static IEnumerable<long> GetDxChildBlocks(byte[] block, int countOffset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            yield return BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(countOffset + i * DxEntrySize + 4)) &
                         0x0fffffff;
        }
    }

    public static uint CalculateDxChecksum(byte[] block, int countOffset, int limit, int count, uint inodeSeed)
    {
        var tailOffset = countOffset + limit * DxEntrySize;
        var crc = ExtCrc.Crc32C(inodeSeed, block.AsSpan(0, countOffset + count * DxEntrySize));
        crc = ExtCrc.Crc32C(crc, block.AsSpan(tailOffset, 4));
        return ExtCrc.Crc32C(crc, 0U);
    }

    public static void UpdateDxChecksum(byte[] block, int countOffset, int limit, int count, uint inodeSeed) =>
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(countOffset + limit * DxEntrySize + 4),
            CalculateDxChecksum(block, countOffset, limit, count, inodeSeed));
}

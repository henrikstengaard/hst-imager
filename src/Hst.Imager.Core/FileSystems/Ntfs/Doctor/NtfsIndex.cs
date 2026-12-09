using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Entry in a directory index ($I30) referencing a MFT record with its file name.
/// </summary>
public record NtfsIndexEntry(NtfsFileReference Reference, NtfsFileName FileName);

/// <summary>
/// Error found reading directory index. Block is index of index block in $INDEX_ALLOCATION or -1 for index root.
/// </summary>
public record NtfsIndexError(long Block, string Message);

public class NtfsIndexReadResult
{
    public List<NtfsIndexEntry> Entries { get; } = [];
    public List<NtfsIndexError> Errors { get; } = [];
}

/// <summary>
/// Reads entries of directory indexes from $INDEX_ROOT and index blocks in $INDEX_ALLOCATION, which are in use
/// according to index $BITMAP. Index blocks are read in order instead of walking the b+ tree, so all entries are
/// found even if tree structure is damaged. Indexes are only read, never written.
/// </summary>
public static class NtfsIndex
{
    public const string FileNameIndex = "$I30";

    private const int IndexRootHeaderSize = 0x10;
    private const int IndexBlockHeaderSize = 0x18;
    private const ushort EntryFlagLast = 0x0002;

    /// <summary>
    /// Index block size from $INDEX_ROOT value or 0, if value is invalid.
    /// </summary>
    public static int GetIndexBlockSize(ReadOnlySpan<byte> root) =>
        root.Length < IndexRootHeaderSize ? 0 : BinaryPrimitives.ReadInt32LittleEndian(root[0x08..]);

    /// <summary>
    /// Read entries from $INDEX_ROOT value and $INDEX_ALLOCATION data with index $BITMAP. Allocation and bitmap are
    /// null, if directory index is small and only has an index root.
    /// </summary>
    public static NtfsIndexReadResult Read(ReadOnlySpan<byte> root, byte[] allocation, byte[] bitmap,
        int clusterSize)
    {
        var result = new NtfsIndexReadResult();
        if (root.Length < IndexRootHeaderSize + 0x10)
        {
            result.Errors.Add(new NtfsIndexError(-1, "Index root is too small"));
            return result;
        }

        var blockSize = GetIndexBlockSize(root);
        ReadEntries(root, IndexRootHeaderSize, -1, result);

        if (allocation == null || allocation.Length == 0)
        {
            return result;
        }

        if (blockSize < 512 || (blockSize & (blockSize - 1)) != 0)
        {
            result.Errors.Add(new NtfsIndexError(-1, $"Index root has invalid index block size {blockSize}"));
            return result;
        }

        if (bitmap == null)
        {
            result.Errors.Add(new NtfsIndexError(-1, "Index allocation doesn't have an index bitmap"));
            return result;
        }

        // vcn of index blocks are in clusters or in 512 byte units, if index blocks are smaller than clusters
        var vcnSize = blockSize >= clusterSize ? clusterSize : 512;
        var blocks = allocation.Length / blockSize;
        for (var block = 0; block < blocks; block++)
        {
            if (block / 8 >= bitmap.Length || (bitmap[block / 8] & (1 << (block % 8))) == 0)
            {
                continue;
            }

            var bytes = allocation.AsSpan(block * blockSize, blockSize).ToArray();
            if (bytes[0] != 'I' || bytes[1] != 'N' || bytes[2] != 'D' || bytes[3] != 'X')
            {
                result.Errors.Add(new NtfsIndexError(block, $"Index block {block} doesn't have INDX signature"));
                continue;
            }

            var fixupResult = NtfsFixup.Apply(bytes);
            if (fixupResult.IsFaulted)
            {
                result.Errors.Add(new NtfsIndexError(block, $"Index block {block}: {fixupResult.Error.Message}"));
                continue;
            }

            var vcn = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(0x10));
            var expectedVcn = (long)block * blockSize / vcnSize;
            if (vcn != expectedVcn)
            {
                result.Errors.Add(new NtfsIndexError(block,
                    $"Index block {block} has vcn {vcn}, expected {expectedVcn}"));
                continue;
            }

            ReadEntries(bytes, IndexBlockHeaderSize, block, result);
        }

        return result;
    }

    /// <summary>
    /// Read entries in index node starting with index node header at offset.
    /// </summary>
    private static void ReadEntries(ReadOnlySpan<byte> bytes, int nodeOffset, long block, NtfsIndexReadResult result)
    {
        var name = block < 0 ? "Index root" : $"Index block {block}";
        if (nodeOffset + 0x10 > bytes.Length)
        {
            result.Errors.Add(new NtfsIndexError(block, $"{name} is too small"));
            return;
        }

        var entriesOffset = BinaryPrimitives.ReadInt32LittleEndian(bytes[nodeOffset..]);
        var indexLength = BinaryPrimitives.ReadInt32LittleEndian(bytes[(nodeOffset + 0x04)..]);
        var start = nodeOffset + entriesOffset;
        var end = nodeOffset + indexLength;
        if (entriesOffset < 0x10 || indexLength < entriesOffset || end > bytes.Length)
        {
            result.Errors.Add(new NtfsIndexError(block, $"{name} has invalid index node header"));
            return;
        }

        var position = start;
        while (true)
        {
            if (position + 0x10 > end)
            {
                result.Errors.Add(new NtfsIndexError(block, $"{name} doesn't have last index entry"));
                return;
            }

            var entry = bytes[position..];
            var length = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x08..]);
            var keyLength = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x0a..]);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x0c..]);
            if (length < 0x10 || (length & 7) != 0 || position + length > end || 0x10 + keyLength > length)
            {
                result.Errors.Add(new NtfsIndexError(block, $"{name} has invalid index entry at offset {position}"));
                return;
            }

            if ((flags & EntryFlagLast) != 0)
            {
                return;
            }

            var fileName = NtfsFileName.Parse(entry.Slice(0x10, keyLength));
            if (fileName == null)
            {
                result.Errors.Add(new NtfsIndexError(block,
                    $"{name} has index entry with invalid file name at offset {position}"));
            }
            else
            {
                result.Entries.Add(new NtfsIndexEntry(NtfsFileReference.Parse(entry), fileName));
            }

            position += length;
        }
    }
}

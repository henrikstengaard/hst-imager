using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Linear directory entry in a directory block.
/// </summary>
/// <param name="Offset">Offset of entry in block.</param>
/// <param name="Inode">Inode number, 0 if entry is unused.</param>
/// <param name="RecordLength">Record length.</param>
/// <param name="NameLength">Name length.</param>
/// <param name="FileType">File type, 0 if file system doesn't have filetype feature.</param>
/// <param name="PreviousOffset">Offset of previous entry in block, -1 if entry is first in block.</param>
public readonly record struct ExtDirectoryEntry(int Offset, uint Inode, int RecordLength, int NameLength,
    byte FileType, int PreviousOffset);

/// <summary>
/// Reads, removes and adds linear directory entries in ext directory blocks.
/// </summary>
public static class ExtDirectoryEntries
{
    public const int HeaderSize = 8;

    public const byte FileTypeUnknown = 0;
    public const byte FileTypeRegular = 1;
    public const byte FileTypeDirectory = 2;
    public const byte FileTypeSymlink = 7;

    /// <summary>
    /// Get min record length of entry with name length, which is header and name aligned to 4 bytes.
    /// </summary>
    public static int GetMinRecordLength(int nameLength) => (HeaderSize + nameLength + 3) & ~3;

    /// <summary>
    /// Parse directory entries in block from start to limit. Returns entries and offset of first invalid entry or
    /// -1, if all entries are valid.
    /// </summary>
    public static (List<ExtDirectoryEntry> Entries, int InvalidOffset) Parse(byte[] block, int start, int limit,
        int blockSize, bool hasFileType)
    {
        var entries = new List<ExtDirectoryEntry>();
        var offset = start;
        var previous = -1;
        while (offset < limit)
        {
            if (offset + HeaderSize > limit)
            {
                return (entries, offset);
            }

            var recordLength = ExtDirectory.GetRecordLength(block, offset, blockSize);
            var nameLength = hasFileType
                ? block[offset + 6]
                : BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(offset + 6));
            if (recordLength < HeaderSize || (recordLength & 3) != 0 ||
                offset + recordLength > limit || HeaderSize + nameLength > recordLength)
            {
                return (entries, offset);
            }

            var inode = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(offset));
            entries.Add(new ExtDirectoryEntry(offset, inode, recordLength, nameLength,
                hasFileType ? block[offset + 7] : FileTypeUnknown, previous));
            previous = offset;
            offset += recordLength;
        }

        return (entries, -1);
    }

    public static ReadOnlySpan<byte> GetNameBytes(byte[] block, ExtDirectoryEntry entry) =>
        block.AsSpan(entry.Offset + HeaderSize, entry.NameLength);

    public static string GetName(byte[] block, ExtDirectoryEntry entry) =>
        Encoding.UTF8.GetString(GetNameBytes(block, entry));

    public static bool IsDot(byte[] block, ExtDirectoryEntry entry) =>
        entry.NameLength == 1 && block[entry.Offset + HeaderSize] == '.';

    public static bool IsDotDot(byte[] block, ExtDirectoryEntry entry) =>
        entry.NameLength == 2 && block[entry.Offset + HeaderSize] == '.' &&
        block[entry.Offset + HeaderSize + 1] == '.';

    /// <summary>
    /// Get directory entry file type for inode mode.
    /// </summary>
    public static byte GetFileType(ushort mode) => (mode & ExtInode.TypeMask) switch
    {
        ExtInode.TypeRegular => FileTypeRegular,
        ExtInode.TypeDirectory => FileTypeDirectory,
        0x2000 => 3,
        0x6000 => 4,
        0x1000 => 5,
        0xc000 => 6,
        ExtInode.TypeSymlink => FileTypeSymlink,
        _ => FileTypeUnknown
    };

    public static void SetInode(byte[] block, int offset, uint inode) =>
        BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(offset), inode);

    /// <summary>
    /// Remove entry at offset by adding its record length to previous entry or setting its inode to 0, if it's
    /// first entry in block.
    /// </summary>
    public static void Remove(byte[] block, int blockSize, int previousOffset, int offset)
    {
        if (previousOffset < 0)
        {
            SetInode(block, offset, 0);
            return;
        }

        var length = ExtDirectory.GetRecordLength(block, previousOffset, blockSize) +
                     ExtDirectory.GetRecordLength(block, offset, blockSize);
        ExtDirectory.SetRecordLength(block, previousOffset, blockSize, length);
    }

    /// <summary>
    /// Truncate entries at offset of an invalid entry by adding remaining space to previous entry or writing an
    /// unused entry spanning remaining space, if invalid entry is first in block.
    /// </summary>
    public static void Truncate(byte[] block, int blockSize, int previousOffset, int offset, int limit)
    {
        if (previousOffset >= 0)
        {
            ExtDirectory.SetRecordLength(block, previousOffset, blockSize, limit - previousOffset);
            return;
        }

        Array.Clear(block, offset, HeaderSize);
        ExtDirectory.SetRecordLength(block, offset, blockSize, limit - offset);
    }

    /// <summary>
    /// Add entry to block in space of an unused entry or slack space after an entry. Returns false, if block
    /// doesn't have room for entry.
    /// </summary>
    public static bool Add(byte[] block, int start, int limit, int blockSize, bool hasFileType, uint inode,
        byte[] name, byte fileType)
    {
        var (entries, invalidOffset) = Parse(block, start, limit, blockSize, hasFileType);
        if (invalidOffset >= 0)
        {
            return false;
        }

        var needed = GetMinRecordLength(name.Length);
        foreach (var entry in entries)
        {
            int offset;
            int recordLength;
            if (entry.Inode == 0 && entry.RecordLength >= needed)
            {
                offset = entry.Offset;
                recordLength = entry.RecordLength;
            }
            else
            {
                var used = GetMinRecordLength(entry.NameLength);
                if (entry.Inode == 0 || entry.RecordLength - used < needed)
                {
                    continue;
                }

                ExtDirectory.SetRecordLength(block, entry.Offset, blockSize, used);
                offset = entry.Offset + used;
                recordLength = entry.RecordLength - used;
            }

            Array.Clear(block, offset, recordLength);
            SetInode(block, offset, inode);
            ExtDirectory.SetRecordLength(block, offset, blockSize, recordLength);
            if (hasFileType)
            {
                block[offset + 6] = (byte)name.Length;
                block[offset + 7] = fileType;
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(offset + 6), (ushort)name.Length);
            }

            name.CopyTo(block, offset + HeaderSize);
            return true;
        }

        return false;
    }
}

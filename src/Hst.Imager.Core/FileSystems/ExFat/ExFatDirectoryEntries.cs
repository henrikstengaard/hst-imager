using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Hst.Imager.Core.FileSystems.ExFat;

/// <summary>
/// Directory entry set of a file or directory: file directory entry followed by stream extension and file name
/// directory entries.
/// </summary>
public class ExFatEntrySet
{
    /// <summary>
    /// Index of file directory entry in directory.
    /// </summary>
    public int Index { get; init; }

    /// <summary>
    /// Secondary count stored in file directory entry.
    /// </summary>
    public int StoredSecondaryCount { get; init; }

    /// <summary>
    /// Number of secondary entries in set, which is secondary count stored limited to number of secondary entries
    /// following file directory entry.
    /// </summary>
    public int SecondaryCount { get; init; }

    /// <summary>
    /// Set checksum stored in file directory entry.
    /// </summary>
    public ushort StoredChecksum { get; init; }

    /// <summary>
    /// Set checksum calculated over file directory entry and secondary entries stored. Null, if secondary entries
    /// stored exceed directory or entries following file directory entry.
    /// </summary>
    public ushort? CalculatedChecksum { get; init; }

    public bool IsChecksumValid => CalculatedChecksum == StoredChecksum;

    public ushort Attributes { get; init; }

    public bool IsDirectory => (Attributes & ExFatDirectoryEntries.AttributeDirectory) != 0;

    /// <summary>
    /// Entry set has a stream extension directory entry as first secondary entry.
    /// </summary>
    public bool HasStreamExtension { get; init; }

    public byte StreamFlags { get; init; }

    public bool IsAllocationPossible => (StreamFlags & ExFatDirectoryEntries.FlagAllocationPossible) != 0;

    public bool NoFatChain => (StreamFlags & ExFatDirectoryEntries.FlagNoFatChain) != 0;

    /// <summary>
    /// Length of name in characters stored in stream extension directory entry.
    /// </summary>
    public int NameLength { get; init; }

    /// <summary>
    /// Name hash stored in stream extension directory entry.
    /// </summary>
    public ushort NameHash { get; init; }

    /// <summary>
    /// Number of file name directory entries directly following stream extension directory entry.
    /// </summary>
    public int NameEntries { get; init; }

    /// <summary>
    /// Name read from file name directory entries limited to name length.
    /// </summary>
    public string Name { get; init; }

    public uint FirstCluster { get; init; }

    public ulong DataLength { get; init; }

    public ulong ValidDataLength { get; init; }

    public DateTime LastModified { get; init; }

    /// <summary>
    /// Entry set has a stream extension and enough file name directory entries for name length.
    /// </summary>
    public bool IsComplete => HasStreamExtension && NameLength > 0 &&
                              NameEntries >= ExFatDirectoryEntries.GetNameEntries(NameLength);

    /// <summary>
    /// Index of stream extension directory entry.
    /// </summary>
    public int StreamIndex => Index + 1;

    /// <summary>
    /// Number of entries in set including file directory entry.
    /// </summary>
    public int Entries => SecondaryCount + 1;
}

/// <summary>
/// Directory entry with an allocation outside of file directory entry sets, e.g. a vendor allocation secondary
/// entry or a benign primary entry.
/// </summary>
/// <param name="Index">Index of entry with allocation.</param>
/// <param name="SetIndex">Index of primary entry in set, -1 if entry isn't part of a set with a set checksum.</param>
/// <param name="FlagsOffset">Offset of flags in entry.</param>
public record ExFatAllocationEntry(int Index, int SetIndex, int FlagsOffset);

/// <summary>
/// Directory entries read from directory data.
/// </summary>
public class ExFatDirectoryListing
{
    public List<ExFatEntrySet> Sets { get; } = [];

    /// <summary>
    /// Indexes of allocation bitmap directory entries.
    /// </summary>
    public List<int> AllocationBitmaps { get; } = [];

    /// <summary>
    /// Indexes of up-case table directory entries.
    /// </summary>
    public List<int> UpCaseTables { get; } = [];

    /// <summary>
    /// Indexes of volume label directory entries.
    /// </summary>
    public List<int> VolumeLabels { get; } = [];

    /// <summary>
    /// Entries with allocations in benign primary entry sets and vendor allocation secondary entries in file entry
    /// sets.
    /// </summary>
    public List<ExFatAllocationEntry> OtherAllocations { get; } = [];

    /// <summary>
    /// Indexes of secondary entries in use without a primary entry.
    /// </summary>
    public List<int> OrphanSecondaryEntries { get; } = [];

    /// <summary>
    /// Indexes of critical primary entries of unknown type.
    /// </summary>
    public List<int> UnknownCriticalEntries { get; } = [];

    /// <summary>
    /// Index of end of directory entry, which is number of entries, if directory doesn't have an end of directory
    /// entry.
    /// </summary>
    public int EndIndex { get; set; }
}

/// <summary>
/// Reading and updating exFAT directory entries as described in Microsoft exFAT specification.
/// </summary>
public static class ExFatDirectoryEntries
{
    public const int EntrySize = 32;
    public const byte AllocationBitmapEntryType = 0x81;
    public const byte UpCaseTableEntryType = 0x82;
    public const byte VolumeLabelEntryType = 0x83;
    public const byte FileEntryType = 0x85;
    public const byte StreamExtensionEntryType = 0xC0;
    public const byte FileNameEntryType = 0xC1;
    public const byte InUseBit = 0x80;
    public const byte FlagAllocationPossible = 0x1;
    public const byte FlagNoFatChain = 0x2;
    public const ushort AttributeDirectory = 0x10;
    public const int NameCharactersPerEntry = 15;
    public const int MaxVolumeLabelLength = 11;

    public static int GetNameEntries(int nameLength) =>
        (nameLength + NameCharactersPerEntry - 1) / NameCharactersPerEntry;

    public static Span<byte> GetEntry(byte[] data, int index) => data.AsSpan(index * EntrySize, EntrySize);

    private static bool IsSecondaryInUse(byte entryType) => entryType >= 0xC0;

    /// <summary>
    /// Read directory entries. Entries are read leniently, so damaged entry sets are returned and can be checked,
    /// repaired or salvaged. Secondary count of an entry set is limited to number of secondary entries following
    /// primary entry.
    /// </summary>
    public static ExFatDirectoryListing Read(byte[] data)
    {
        var listing = new ExFatDirectoryListing();
        var count = data.Length / EntrySize;
        var index = 0;
        for (; index < count; index++)
        {
            var entryType = data[index * EntrySize];
            if (entryType == 0)
            {
                break;
            }

            if ((entryType & InUseBit) == 0)
            {
                continue;
            }

            switch (entryType)
            {
                case AllocationBitmapEntryType:
                    listing.AllocationBitmaps.Add(index);
                    continue;
                case UpCaseTableEntryType:
                    listing.UpCaseTables.Add(index);
                    continue;
                case VolumeLabelEntryType:
                    listing.VolumeLabels.Add(index);
                    continue;
            }

            if (IsSecondaryInUse(entryType))
            {
                listing.OrphanSecondaryEntries.Add(index);
                continue;
            }

            var isFile = entryType == FileEntryType;
            var isBenignPrimary = entryType is >= 0xA0 and <= 0xBF;
            if (!isFile && !isBenignPrimary)
            {
                listing.UnknownCriticalEntries.Add(index);
                continue;
            }

            var secondaryCount = CountSecondaryEntries(data, index, count);
            if (isBenignPrimary)
            {
                // benign primary entries use generic primary template with flags at offset 4
                var setIndex = data[index * EntrySize + 1] == secondaryCount ? index : -1;
                AddAllocation(listing, data, index, setIndex, 4);
                for (var i = 1; i <= secondaryCount; i++)
                {
                    AddAllocation(listing, data, index + i, setIndex, 1);
                }
            }
            else
            {
                var set = ReadSet(data, index, secondaryCount);
                listing.Sets.Add(set);
                for (var i = 1; i <= set.SecondaryCount; i++)
                {
                    var secondaryType = data[(index + i) * EntrySize];
                    if (secondaryType != StreamExtensionEntryType && secondaryType != FileNameEntryType)
                    {
                        AddAllocation(listing, data, index + i, index, 1);
                    }
                }
            }

            index += secondaryCount;
        }

        listing.EndIndex = index;
        return listing;
    }

    private static void AddAllocation(ExFatDirectoryListing listing, byte[] data, int index, int setIndex,
        int flagsOffset)
    {
        if ((data[index * EntrySize + flagsOffset] & FlagAllocationPossible) != 0)
        {
            listing.OtherAllocations.Add(new ExFatAllocationEntry(index, setIndex, flagsOffset));
        }
    }

    /// <summary>
    /// Count secondary entries following primary entry limited to secondary count stored in primary entry.
    /// </summary>
    private static int CountSecondaryEntries(byte[] data, int index, int count)
    {
        var storedCount = data[index * EntrySize + 1];
        var secondaryCount = 0;
        while (secondaryCount < storedCount && index + secondaryCount + 1 < count &&
               IsSecondaryInUse(data[(index + secondaryCount + 1) * EntrySize]))
        {
            secondaryCount++;
        }

        return secondaryCount;
    }

    private static ExFatEntrySet ReadSet(byte[] data, int index, int secondaryCount)
    {
        var primary = GetEntry(data, index);
        var storedSecondaryCount = primary[1];
        var hasStream = secondaryCount >= 1 && data[(index + 1) * EntrySize] == StreamExtensionEntryType;
        var stream = hasStream ? GetEntry(data, index + 1) : Span<byte>.Empty;
        var nameLength = hasStream ? stream[3] : 0;

        var nameEntries = 0;
        var name = new StringBuilder();
        for (var i = 2; hasStream && i <= secondaryCount; i++)
        {
            var nameEntry = GetEntry(data, index + i);
            if (nameEntry[0] != FileNameEntryType)
            {
                break;
            }

            nameEntries++;
            name.Append(Encoding.Unicode.GetString(nameEntry.Slice(2, NameCharactersPerEntry * 2)));
        }

        var setLength = (storedSecondaryCount + 1) * EntrySize;
        ushort? calculatedChecksum = storedSecondaryCount == secondaryCount && index * EntrySize + setLength <= data.Length
            ? CalculateSetChecksum(data.AsSpan(index * EntrySize, setLength))
            : null;

        return new ExFatEntrySet
        {
            Index = index,
            StoredSecondaryCount = storedSecondaryCount,
            SecondaryCount = secondaryCount,
            StoredChecksum = BinaryPrimitives.ReadUInt16LittleEndian(primary[2..]),
            CalculatedChecksum = calculatedChecksum,
            Attributes = BinaryPrimitives.ReadUInt16LittleEndian(primary[4..]),
            HasStreamExtension = hasStream,
            StreamFlags = hasStream ? stream[1] : (byte)0,
            NameLength = nameLength,
            NameHash = hasStream ? BinaryPrimitives.ReadUInt16LittleEndian(stream[4..]) : (ushort)0,
            NameEntries = nameEntries,
            Name = name.Length > nameLength ? name.ToString(0, nameLength) : name.ToString(),
            FirstCluster = hasStream ? ReadFirstCluster(stream) : 0,
            DataLength = hasStream ? ReadDataLength(stream) : 0,
            ValidDataLength = hasStream ? BinaryPrimitives.ReadUInt64LittleEndian(stream[8..]) : 0,
            LastModified = ReadTimestamp(BinaryPrimitives.ReadUInt32LittleEndian(primary[12..]), primary[21])
        };
    }

    public static uint ReadFirstCluster(ReadOnlySpan<byte> entry) =>
        BinaryPrimitives.ReadUInt32LittleEndian(entry[20..]);

    public static ulong ReadDataLength(ReadOnlySpan<byte> entry) =>
        BinaryPrimitives.ReadUInt64LittleEndian(entry[24..]);

    public static void WriteFirstCluster(Span<byte> entry, uint cluster) =>
        BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], cluster);

    public static void WriteDataLength(Span<byte> entry, ulong length) =>
        BinaryPrimitives.WriteUInt64LittleEndian(entry[24..], length);

    public static void WriteValidDataLength(Span<byte> entry, ulong length) =>
        BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], length);

    public static void WriteNameHash(Span<byte> entry, ushort nameHash) =>
        BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], nameHash);

    /// <summary>
    /// Calculate set checksum of entry set skipping set checksum field in primary entry.
    /// </summary>
    public static ushort CalculateSetChecksum(ReadOnlySpan<byte> entries)
    {
        ushort checksum = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            if (i is 2 or 3)
            {
                continue;
            }

            checksum = (ushort)(((checksum & 1) != 0 ? 0x8000 : 0) + (checksum >> 1) + entries[i]);
        }

        return checksum;
    }

    /// <summary>
    /// Update set checksum of entry set with primary entry at index and secondary count stored in primary entry.
    /// </summary>
    public static void UpdateSetChecksum(byte[] data, int index)
    {
        var length = (data[index * EntrySize + 1] + 1) * EntrySize;
        var checksum = CalculateSetChecksum(data.AsSpan(index * EntrySize, length));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(index * EntrySize + 2), checksum);
    }

    /// <summary>
    /// Mark entries as not in use.
    /// </summary>
    public static void Delete(byte[] data, int index, int entries)
    {
        for (var i = index; i < index + entries; i++)
        {
            data[i * EntrySize] &= unchecked((byte)~InUseBit);
        }
    }

    /// <summary>
    /// Calculate name hash of name using up-case table.
    /// </summary>
    public static ushort CalculateNameHash(string name, ushort[] upCase)
    {
        ushort hash = 0;
        foreach (var character in name)
        {
            var upper = upCase[character];
            hash = (ushort)(((hash & 1) != 0 ? 0x8000 : 0) + (hash >> 1) + (upper & 0xff));
            hash = (ushort)(((hash & 1) != 0 ? 0x8000 : 0) + (hash >> 1) + (upper >> 8));
        }

        return hash;
    }

    /// <summary>
    /// Calculate table checksum of up-case table.
    /// </summary>
    public static uint CalculateTableChecksum(ReadOnlySpan<byte> table)
    {
        uint checksum = 0;
        foreach (var value in table)
        {
            checksum = ((checksum & 1) != 0 ? 0x80000000 : 0) + (checksum >> 1) + value;
        }

        return checksum;
    }

    /// <summary>
    /// Decode up-case table, which can be compressed with FFFFh followed by a number of characters mapped to
    /// themselves, to a table mapping all 65536 characters.
    /// </summary>
    public static ushort[] DecodeUpCaseTable(ReadOnlySpan<ushort> table)
    {
        var map = new ushort[65536];
        for (var i = 0; i < map.Length; i++)
        {
            map[i] = (ushort)i;
        }

        var character = 0;
        for (var i = 0; i < table.Length && character < map.Length; i++)
        {
            if (table[i] == 0xFFFF && i + 1 < table.Length)
            {
                character += table[++i];
                continue;
            }

            map[character++] = table[i];
        }

        return map;
    }

    /// <summary>
    /// Decode up-case table from bytes.
    /// </summary>
    public static ushort[] DecodeUpCaseTable(ReadOnlySpan<byte> bytes)
    {
        var table = new ushort[bytes.Length / 2];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i * 2)..]);
        }

        return DecodeUpCaseTable(table);
    }

    /// <summary>
    /// Recommended up-case table as bytes.
    /// </summary>
    public static byte[] CreateUpCaseTableBytes()
    {
        var bytes = new byte[ExFatUpCaseTable.CompressedTable.Length * 2];
        for (var i = 0; i < ExFatUpCaseTable.CompressedTable.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), ExFatUpCaseTable.CompressedTable[i]);
        }

        return bytes;
    }

    /// <summary>
    /// Read timestamp with 10 millisecond increment as local time. Returns default, if timestamp is invalid.
    /// </summary>
    public static DateTime ReadTimestamp(uint timestamp, byte increment10Ms)
    {
        var second = (int)(timestamp & 0x1f) * 2;
        var minute = (int)((timestamp >> 5) & 0x3f);
        var hour = (int)((timestamp >> 11) & 0x1f);
        var day = (int)((timestamp >> 16) & 0x1f);
        var month = (int)((timestamp >> 21) & 0xf);
        var year = 1980 + (int)(timestamp >> 25);

        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 ||
            minute > 59 || second > 59)
        {
            return default;
        }

        return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local)
            .AddMilliseconds(Math.Min(increment10Ms, (byte)199) * 10);
    }
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// Short name directory entry with long name read from its long name entries.
/// </summary>
/// <param name="Name">Long name, if present and valid. Otherwise short name.</param>
/// <param name="ShortName">Short name formatted as "NAME.EXT".</param>
/// <param name="Attributes">Attributes.</param>
/// <param name="Cluster">First cluster.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="WriteTime">Last write date and time.</param>
/// <param name="Index">Index of short name entry in directory.</param>
/// <param name="LongNameIndexes">Indexes of long name entries belonging to short name entry.</param>
public record Fat32DirectoryEntry(
    string Name,
    string ShortName,
    byte Attributes,
    uint Cluster,
    uint Size,
    DateTime WriteTime,
    int Index,
    IReadOnlyList<int> LongNameIndexes)
{
    public bool IsDirectory => (Attributes & Fat32DirectoryEntries.AttributeDirectory) != 0;

    public bool IsDotEntry => ShortName is "." or "..";
}

/// <summary>
/// Entries read from directory data.
/// </summary>
public class Fat32DirectoryListing
{
    /// <summary>
    /// Short name entries, which are not deleted or volume labels.
    /// </summary>
    public List<Fat32DirectoryEntry> Entries { get; } = [];

    /// <summary>
    /// Long name entries, which don't belong to a short name entry or have an invalid checksum or sequence.
    /// </summary>
    public List<int> OrphanLongNameIndexes { get; } = [];

    /// <summary>
    /// Volume label entries.
    /// </summary>
    public List<int> VolumeLabelIndexes { get; } = [];

    /// <summary>
    /// Index of end of directory entry or number of entries, if directory doesn't have an end of directory entry.
    /// </summary>
    public int EndIndex { get; set; }
}

/// <summary>
/// Reading and writing of FAT32 directory entries.
/// </summary>
public static class Fat32DirectoryEntries
{
    public const int EntrySize = 32;
    public const byte AttributeReadOnly = 0x01;
    public const byte AttributeHidden = 0x02;
    public const byte AttributeSystem = 0x04;
    public const byte AttributeVolumeId = 0x08;
    public const byte AttributeDirectory = 0x10;
    public const byte AttributeArchive = 0x20;
    public const byte AttributeLongName = 0x0f;
    public const byte DeletedMarker = 0xe5;

    private const int MaxLongNameEntries = 20;
    private const int CharactersPerLongNameEntry = 13;
    private const string InvalidShortNameCharacters = "\"*+,./:;<=>?[\\]|";

    public static bool IsLongName(ReadOnlySpan<byte> entry) => (entry[11] & 0x3f) == AttributeLongName;

    public static uint GetCluster(ReadOnlySpan<byte> entry) =>
        ((uint)BinaryPrimitives.ReadUInt16LittleEndian(entry[20..]) << 16) |
        BinaryPrimitives.ReadUInt16LittleEndian(entry[26..]);

    public static void SetCluster(Span<byte> entry, uint cluster)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(entry[20..], (ushort)(cluster >> 16));
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..], (ushort)(cluster & 0xffff));
    }

    public static uint GetSize(ReadOnlySpan<byte> entry) => BinaryPrimitives.ReadUInt32LittleEndian(entry[28..]);

    public static void SetSize(Span<byte> entry, uint size) =>
        BinaryPrimitives.WriteUInt32LittleEndian(entry[28..], size);

    /// <summary>
    /// Calculate checksum of 11 byte short name stored in long name entries.
    /// </summary>
    public static byte GetChecksum(ReadOnlySpan<byte> shortName)
    {
        byte checksum = 0;
        for (var i = 0; i < 11; i++)
        {
            checksum = (byte)((((checksum & 1) << 7) | (checksum >> 1)) + shortName[i]);
        }

        return checksum;
    }

    /// <summary>
    /// Get short name formatted as "NAME.EXT" using lower case flags for name and extension.
    /// </summary>
    public static string GetShortName(ReadOnlySpan<byte> entry)
    {
        var nameBytes = entry[..8].ToArray();

        // first byte 0x05 is used for names starting with 0xe5, which is the deleted marker
        if (nameBytes[0] == 0x05)
        {
            nameBytes[0] = DeletedMarker;
        }

        var name = Encoding.Latin1.GetString(nameBytes).TrimEnd(' ');
        var extension = Encoding.Latin1.GetString(entry.Slice(8, 3)).TrimEnd(' ');
        if ((entry[12] & 0x08) != 0)
        {
            name = name.ToLowerInvariant();
        }

        if ((entry[12] & 0x10) != 0)
        {
            extension = extension.ToLowerInvariant();
        }

        return extension.Length > 0 ? $"{name}.{extension}" : name;
    }

    /// <summary>
    /// Short name only contains characters allowed in short names. Dot entries are valid.
    /// </summary>
    public static bool IsValidShortName(ReadOnlySpan<byte> entry)
    {
        if (entry[0] == '.')
        {
            var dotName = Encoding.Latin1.GetString(entry[..11]);
            return dotName is ".          " or "..         ";
        }

        if (entry[0] == ' ')
        {
            return false;
        }

        for (var i = 0; i < 11; i++)
        {
            var c = entry[i];
            if (i == 0 && c == 0x05)
            {
                continue;
            }

            if (c < 0x20 || (c >= 'a' && c <= 'z') || InvalidShortNameCharacters.IndexOf((char)c) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Get last write date and time. Returns default, if date is invalid.
    /// </summary>
    public static DateTime GetWriteTime(ReadOnlySpan<byte> entry)
    {
        var time = BinaryPrimitives.ReadUInt16LittleEndian(entry[22..]);
        var date = BinaryPrimitives.ReadUInt16LittleEndian(entry[24..]);
        var year = 1980 + (date >> 9);
        var month = (date >> 5) & 0x0f;
        var day = date & 0x1f;
        var hour = time >> 11;
        var minute = (time >> 5) & 0x3f;
        var second = (time & 0x1f) * 2;

        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 ||
            minute > 59 || second > 59)
        {
            return default;
        }

        return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Local);
    }

    /// <summary>
    /// Create short name entry.
    /// </summary>
    /// <param name="shortName">11 byte short name padded with spaces, e.g. "FILE0000CHK".</param>
    /// <param name="attributes">Attributes.</param>
    /// <param name="cluster">First cluster.</param>
    /// <param name="size">Size in bytes.</param>
    /// <param name="date">Creation and last write date and time.</param>
    public static byte[] Create(string shortName, byte attributes, uint cluster, uint size, DateTime date)
    {
        if (shortName.Length != 11)
        {
            throw new ArgumentException("Short name must be 11 characters", nameof(shortName));
        }

        var entry = new byte[EntrySize];
        Encoding.ASCII.GetBytes(shortName, entry);
        entry[11] = attributes;

        var time = (ushort)((date.Hour << 11) | (date.Minute << 5) | (date.Second / 2));
        var fatDate = (ushort)((Math.Clamp(date.Year - 1980, 0, 127) << 9) | (date.Month << 5) | date.Day);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(14), time);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(16), fatDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(18), fatDate);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(22), time);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(24), fatDate);
        SetCluster(entry, cluster);
        SetSize(entry, size);
        return entry;
    }

    /// <summary>
    /// Read entries from directory data. Long names are only used, if their sequence and checksum are valid.
    /// </summary>
    public static Fat32DirectoryListing Read(byte[] data)
    {
        var listing = new Fat32DirectoryListing();
        var count = data.Length / EntrySize;
        listing.EndIndex = count;

        var longNameIndexes = new List<int>();
        var longNameParts = new List<string>();
        var expectedOrder = 0;
        byte checksum = 0;

        void Orphan()
        {
            listing.OrphanLongNameIndexes.AddRange(longNameIndexes);
            longNameIndexes.Clear();
            longNameParts.Clear();
            expectedOrder = 0;
        }

        for (var index = 0; index < count; index++)
        {
            var entry = data.AsSpan(index * EntrySize, EntrySize);
            if (entry[0] == 0)
            {
                listing.EndIndex = index;
                break;
            }

            if (entry[0] == DeletedMarker)
            {
                Orphan();
                continue;
            }

            if (IsLongName(entry))
            {
                var order = entry[0] & 0x1f;
                var isLast = (entry[0] & 0x40) != 0;
                if (isLast)
                {
                    // new long name starts, previous long name didn't end with a short name entry
                    Orphan();
                    if (order is < 1 or > MaxLongNameEntries || entry[0] > 0x40 + MaxLongNameEntries)
                    {
                        listing.OrphanLongNameIndexes.Add(index);
                        continue;
                    }

                    checksum = entry[13];
                    expectedOrder = order;
                }
                else if (expectedOrder == 0 || order != expectedOrder || entry[13] != checksum)
                {
                    Orphan();
                    listing.OrphanLongNameIndexes.Add(index);
                    continue;
                }

                longNameIndexes.Add(index);
                longNameParts.Add(GetLongNamePart(entry));
                expectedOrder--;
                continue;
            }

            if ((entry[11] & AttributeVolumeId) != 0)
            {
                Orphan();
                listing.VolumeLabelIndexes.Add(index);
                continue;
            }

            var shortName = GetShortName(entry);
            string longName = null;
            IReadOnlyList<int> indexes = [];
            if (longNameIndexes.Count > 0)
            {
                if (expectedOrder == 0 && GetChecksum(entry) == checksum)
                {
                    longNameParts.Reverse();
                    longName = string.Concat(longNameParts);
                    indexes = longNameIndexes.ToList();
                    longNameIndexes.Clear();
                    longNameParts.Clear();
                }
                else
                {
                    Orphan();
                }
            }

            listing.Entries.Add(new Fat32DirectoryEntry(
                string.IsNullOrEmpty(longName) ? shortName : longName,
                shortName,
                entry[11],
                GetCluster(entry),
                GetSize(entry),
                GetWriteTime(entry),
                index,
                indexes));
        }

        // long name entries at end of directory without a short name entry
        Orphan();

        return listing;
    }

    private static string GetLongNamePart(ReadOnlySpan<byte> entry)
    {
        var characters = new char[CharactersPerLongNameEntry];
        var length = 0;
        foreach (var (offset, count) in new[] { (1, 5), (14, 6), (28, 2) })
        {
            for (var i = 0; i < count; i++)
            {
                var c = (char)BinaryPrimitives.ReadUInt16LittleEndian(entry[(offset + i * 2)..]);
                if (c == '\0')
                {
                    return new string(characters, 0, length);
                }

                characters[length++] = c;
            }
        }

        return new string(characters, 0, length);
    }
}

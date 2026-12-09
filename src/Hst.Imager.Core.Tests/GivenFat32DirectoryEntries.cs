using System;
using System.Buffers.Binary;
using System.Text;
using Hst.Imager.Core.FileSystems.Fat32.Doctor;
using Xunit;

namespace Hst.Imager.Core.Tests;

public class GivenFat32DirectoryEntries
{
    [Fact]
    public void When_ReadingEntryWithLongName_Then_LongNameIsUsed()
    {
        // arrange - create directory with long name entries and short name entry
        var shortEntry = Fat32DirectoryEntries.Create("LONGFI~1TXT", Fat32DirectoryEntries.AttributeArchive, 5,
            100, new DateTime(2024, 5, 6, 7, 8, 10));
        var data = CreateDirectory(CreateLongNameEntries("Long file name.txt", shortEntry), shortEntry);

        // act - read entries
        var listing = Fat32DirectoryEntries.Read(data);

        // assert - entry has long name, short name, cluster, size and date
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("Long file name.txt", entry.Name);
        Assert.Equal("LONGFI~1.TXT", entry.ShortName);
        Assert.Equal(5U, entry.Cluster);
        Assert.Equal(100U, entry.Size);
        Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 10), entry.WriteTime);
        Assert.Equal(2, entry.LongNameIndexes.Count);
        Assert.Empty(listing.OrphanLongNameIndexes);
        Assert.Equal(3, listing.EndIndex);
    }

    [Fact]
    public void When_ReadingLongNameWithInvalidChecksum_Then_LongNameIsOrphanAndShortNameIsUsed()
    {
        // arrange - create directory with long name entries for another short name
        var otherEntry = Fat32DirectoryEntries.Create("OTHER   TXT", Fat32DirectoryEntries.AttributeArchive, 0, 0,
            DateTime.Now);
        var shortEntry = Fat32DirectoryEntries.Create("LONGFI~1TXT", Fat32DirectoryEntries.AttributeArchive, 0, 0,
            DateTime.Now);
        var data = CreateDirectory(CreateLongNameEntries("Long file name.txt", otherEntry), shortEntry);

        // act - read entries
        var listing = Fat32DirectoryEntries.Read(data);

        // assert - short name is used and long name entries are orphans
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("LONGFI~1.TXT", entry.Name);
        Assert.Equal([0, 1], listing.OrphanLongNameIndexes);
    }

    [Fact]
    public void When_ReadingDeletedAndVolumeLabelEntries_Then_EntriesAreSkipped()
    {
        // arrange - create directory with volume label, deleted entry and file
        var label = Fat32DirectoryEntries.Create("VOLUME     ", Fat32DirectoryEntries.AttributeVolumeId, 0, 0,
            DateTime.Now);
        var deleted = Fat32DirectoryEntries.Create("DELETED TXT", Fat32DirectoryEntries.AttributeArchive, 3, 10,
            DateTime.Now);
        deleted[0] = Fat32DirectoryEntries.DeletedMarker;
        var file = Fat32DirectoryEntries.Create("FILE    TXT", Fat32DirectoryEntries.AttributeArchive, 4, 10,
            DateTime.Now);
        var data = CreateDirectory([label, deleted], file);

        // act - read entries
        var listing = Fat32DirectoryEntries.Read(data);

        // assert - only file is read
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("FILE.TXT", entry.Name);
        Assert.Equal([0], listing.VolumeLabelIndexes);
    }

    [Theory]
    [InlineData("FILE    TXT", true)]
    [InlineData(".          ", true)]
    [InlineData("..         ", true)]
    [InlineData("FI*E    TXT", false)]
    [InlineData("file    txt", false)]
    [InlineData(" FILE   TXT", false)]
    public void When_ValidatingShortName_Then_InvalidCharactersAreDetected(string shortName, bool expected)
    {
        // arrange - create entry with short name
        var entry = new byte[32];
        Encoding.ASCII.GetBytes(shortName, entry);

        // act - validate short name
        var isValid = Fat32DirectoryEntries.IsValidShortName(entry);

        // assert - short name is valid or invalid
        Assert.Equal(expected, isValid);
    }

    private static byte[] CreateDirectory(byte[][] entries, byte[] shortEntry)
    {
        var data = new byte[512];
        for (var i = 0; i < entries.Length; i++)
        {
            entries[i].CopyTo(data, i * 32);
        }

        shortEntry.CopyTo(data, entries.Length * 32);
        return data;
    }

    /// <summary>
    /// Create long name entries for short name entry in the order they are stored in directory, last part first.
    /// </summary>
    private static byte[][] CreateLongNameEntries(string name, byte[] shortEntry)
    {
        var checksum = Fat32DirectoryEntries.GetChecksum(shortEntry);
        var count = (name.Length + 12) / 13;
        var entries = new byte[count][];
        for (var i = 0; i < count; i++)
        {
            var entry = new byte[32];
            var order = i + 1;
            entry[0] = (byte)(order | (order == count ? 0x40 : 0));
            entry[11] = Fat32DirectoryEntries.AttributeLongName;
            entry[13] = checksum;

            var offsets = new[] { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };
            for (var c = 0; c < 13; c++)
            {
                var position = i * 13 + c;
                var value = position < name.Length ? name[position] : position == name.Length ? '\0' : '￿';
                BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(offsets[c]), value);
            }

            entries[count - 1 - i] = entry;
        }

        return entries;
    }
}

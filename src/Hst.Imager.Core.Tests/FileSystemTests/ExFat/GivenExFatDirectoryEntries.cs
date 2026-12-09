using System;
using System.Buffers.Binary;
using System.Text;
using Hst.Imager.Core.FileSystems.ExFat;
using Xunit;

namespace Hst.Imager.Core.Tests.FileSystemTests.ExFat;

public class GivenExFatDirectoryEntries
{
    private const int EntrySize = ExFatDirectoryEntries.EntrySize;

    [Fact]
    public void When_DecodingRecommendedUpCaseTable_Then_LowerCaseCharactersAreMappedToUpperCase()
    {
        // act - decode recommended up-case table
        var upCase = ExFatDirectoryEntries.DecodeUpCaseTable(ExFatUpCaseTable.CompressedTable);

        // assert - lower case characters are mapped to upper case and other characters to themselves
        Assert.Equal('A', upCase['a']);
        Assert.Equal('Z', upCase['z']);
        Assert.Equal('A', upCase['A']);
        Assert.Equal('1', upCase['1']);
        Assert.Equal(0xC4, upCase[0xE4]);
    }

    [Fact]
    public void When_CalculatingTableChecksumOfRecommendedUpCaseTable_Then_ChecksumIsTableChecksum()
    {
        // act - calculate table checksum of recommended up-case table
        var checksum = ExFatDirectoryEntries.CalculateTableChecksum(ExFatDirectoryEntries.CreateUpCaseTableBytes());

        // assert - checksum is table checksum from exfat specification
        Assert.Equal(ExFatUpCaseTable.TableChecksum, checksum);
    }

    [Fact]
    public void When_CalculatingNameHash_Then_NameHashIsCaseInsensitive()
    {
        // arrange - recommended up-case table
        var upCase = ExFatDirectoryEntries.DecodeUpCaseTable(ExFatUpCaseTable.CompressedTable);

        // act - calculate name hashes of names with different case
        var lowerCase = ExFatDirectoryEntries.CalculateNameHash("file name.txt", upCase);
        var upperCase = ExFatDirectoryEntries.CalculateNameHash("FILE NAME.TXT", upCase);
        var other = ExFatDirectoryEntries.CalculateNameHash("other.txt", upCase);

        // assert - names with different case have same name hash
        Assert.Equal(lowerCase, upperCase);
        Assert.NotEqual(lowerCase, other);
    }

    [Fact]
    public void When_ReadingEntrySet_Then_NameAndAllocationAreRead()
    {
        // arrange - directory with entry set for file with long name
        const string name = "A file with a name longer than 15 characters.bin";
        var data = new byte[4096];
        var entries = CreateEntrySet(data, 0, name, 0x20, 10, 12345, true);

        // act - read directory entries
        var listing = ExFatDirectoryEntries.Read(data);

        // assert - entry set is read with name, allocation and valid checksum
        var set = Assert.Single(listing.Sets);
        Assert.Equal(name, set.Name);
        Assert.Equal(name.Length, set.NameLength);
        Assert.Equal(entries - 1, set.SecondaryCount);
        Assert.True(set.IsComplete);
        Assert.True(set.IsChecksumValid);
        Assert.False(set.IsDirectory);
        Assert.True(set.NoFatChain);
        Assert.Equal(10U, set.FirstCluster);
        Assert.Equal(12345UL, set.DataLength);
        Assert.Equal(12345UL, set.ValidDataLength);
        Assert.Equal(new DateTime(2024, 5, 17, 13, 45, 30), set.LastModified);
        Assert.Equal(entries, listing.EndIndex);
    }

    [Fact]
    public void When_ReadingEntrySetWithMissingSecondaryEntries_Then_SecondaryCountIsLimited()
    {
        // arrange - directory with entry set, which has last file name entry marked as not in use
        var data = new byte[4096];
        var entries = CreateEntrySet(data, 0, "A name longer than 15 characters.txt", 0x20, 10, 100, false);
        data[(entries - 1) * EntrySize] &= 0x7f;

        // act - read directory entries
        var listing = ExFatDirectoryEntries.Read(data);

        // assert - secondary count is limited to secondary entries following file entry and set is incomplete
        var set = Assert.Single(listing.Sets);
        Assert.Equal(entries - 1, set.StoredSecondaryCount);
        Assert.Equal(entries - 2, set.SecondaryCount);
        Assert.False(set.IsComplete);
        Assert.False(set.IsChecksumValid);
    }

    [Fact]
    public void When_ReadingSecondaryEntryWithoutPrimaryEntry_Then_EntryIsOrphan()
    {
        // arrange - directory with entry set, which has file entry marked as not in use
        var data = new byte[4096];
        CreateEntrySet(data, 0, "file.txt", 0x20, 10, 100, false);
        data[0] &= 0x7f;

        // act - read directory entries
        var listing = ExFatDirectoryEntries.Read(data);

        // assert - stream extension and file name entries are orphans
        Assert.Empty(listing.Sets);
        Assert.Equal([1, 2], listing.OrphanSecondaryEntries);
    }

    [Fact]
    public void When_UpdatingSetChecksum_Then_SetChecksumIsValid()
    {
        // arrange - directory with entry set and changed data length
        var data = new byte[4096];
        CreateEntrySet(data, 0, "file.txt", 0x10, 10, 4096, false);
        ExFatDirectoryEntries.WriteDataLength(ExFatDirectoryEntries.GetEntry(data, 1), 8192);
        Assert.False(ExFatDirectoryEntries.Read(data).Sets[0].IsChecksumValid);

        // act - update set checksum
        ExFatDirectoryEntries.UpdateSetChecksum(data, 0);

        // assert - set checksum is valid and entry is a directory
        var set = ExFatDirectoryEntries.Read(data).Sets[0];
        Assert.True(set.IsChecksumValid);
        Assert.True(set.IsDirectory);
        Assert.Equal(8192UL, set.DataLength);
    }

    /// <summary>
    /// Create entry set at index with file entry, stream extension and file name entries. Returns number of entries.
    /// </summary>
    private static int CreateEntrySet(byte[] data, int index, string name, ushort attributes, uint firstCluster,
        ulong dataLength, bool noFatChain)
    {
        var nameEntries = ExFatDirectoryEntries.GetNameEntries(name.Length);
        var entries = 2 + nameEntries;

        var file = ExFatDirectoryEntries.GetEntry(data, index);
        file[0] = ExFatDirectoryEntries.FileEntryType;
        file[1] = (byte)(entries - 1);
        BinaryPrimitives.WriteUInt16LittleEndian(file[4..], attributes);
        BinaryPrimitives.WriteUInt32LittleEndian(file[12..], CreateTimestamp(2024, 5, 17, 13, 45, 30));

        var stream = ExFatDirectoryEntries.GetEntry(data, index + 1);
        stream[0] = ExFatDirectoryEntries.StreamExtensionEntryType;
        stream[1] = (byte)(ExFatDirectoryEntries.FlagAllocationPossible |
                           (noFatChain ? ExFatDirectoryEntries.FlagNoFatChain : 0));
        stream[3] = (byte)name.Length;
        var upCase = ExFatDirectoryEntries.DecodeUpCaseTable(ExFatUpCaseTable.CompressedTable);
        ExFatDirectoryEntries.WriteNameHash(stream, ExFatDirectoryEntries.CalculateNameHash(name, upCase));
        ExFatDirectoryEntries.WriteValidDataLength(stream, dataLength);
        ExFatDirectoryEntries.WriteFirstCluster(stream, firstCluster);
        ExFatDirectoryEntries.WriteDataLength(stream, dataLength);

        for (var i = 0; i < nameEntries; i++)
        {
            var nameEntry = ExFatDirectoryEntries.GetEntry(data, index + 2 + i);
            nameEntry[0] = ExFatDirectoryEntries.FileNameEntryType;
            var part = name.Substring(i * 15, Math.Min(15, name.Length - i * 15));
            Encoding.Unicode.GetBytes(part).CopyTo(nameEntry[2..]);
        }

        ExFatDirectoryEntries.UpdateSetChecksum(data, index);
        return entries;
    }

    private static uint CreateTimestamp(int year, int month, int day, int hour, int minute, int second) =>
        (uint)((year - 1980) << 25 | month << 21 | day << 16 | hour << 11 | minute << 5 | second / 2);
}

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Hst.Imager.Core.FileSystems.Ntfs;
using Hst.Imager.Core.FileSystems.Ntfs.Doctor;
using Xunit;

namespace Hst.Imager.Core.Tests.FileSystemTests.Ntfs;

public class GivenNtfsIndex
{
    private const int ClusterSize = 4096;
    private const int IndexBlockSize = 4096;

    [Fact]
    public void When_ReadingIndexRoot_Then_EntriesAreRead()
    {
        // arrange - index root with two entries
        var root = CreateIndexRoot(CreateEntry(30, 1, 5, "file1.bin"), CreateEntry(31, 2, 5, "Long file name.txt"));

        // act - read index
        var result = NtfsIndex.Read(root, null, null, ClusterSize);

        // assert - entries are read with references and file names
        Assert.Empty(result.Errors);
        Assert.Equal(2, result.Entries.Count);
        Assert.Equal(new NtfsFileReference(30, 1), result.Entries[0].Reference);
        Assert.Equal("file1.bin", result.Entries[0].FileName.Name);
        Assert.Equal(NtfsSystemFile.Root, result.Entries[0].FileName.Parent.Record);
        Assert.Equal(new NtfsFileReference(31, 2), result.Entries[1].Reference);
        Assert.Equal("Long file name.txt", result.Entries[1].FileName.Name);
    }

    [Fact]
    public void When_ReadingIndexBlocks_Then_EntriesInBlocksInUseAreRead()
    {
        // arrange - index root without entries and allocation with 2 index blocks, where only first block is in use
        // according to bitmap
        var root = CreateIndexRoot();
        var allocation = CreateIndexBlock(0, CreateEntry(40, 1, 5, "a.txt"))
            .Concat(CreateIndexBlock(1, CreateEntry(41, 1, 5, "b.txt"))).ToArray();
        byte[] bitmap = [0x01, 0, 0, 0, 0, 0, 0, 0];

        // act - read index
        var result = NtfsIndex.Read(root, allocation, bitmap, ClusterSize);

        // assert - entry in first block is read
        Assert.Empty(result.Errors);
        var entry = Assert.Single(result.Entries);
        Assert.Equal("a.txt", entry.FileName.Name);
    }

    [Fact]
    public void When_ReadingDamagedIndexBlock_Then_ErrorIsReturnedAndOtherBlocksAreRead()
    {
        // arrange - allocation with 2 index blocks in use, where first block doesn't have INDX signature
        var root = CreateIndexRoot();
        var firstBlock = CreateIndexBlock(0, CreateEntry(40, 1, 5, "a.txt"));
        firstBlock[0] = 0;
        var allocation = firstBlock.Concat(CreateIndexBlock(1, CreateEntry(41, 1, 5, "b.txt"))).ToArray();
        byte[] bitmap = [0x03, 0, 0, 0, 0, 0, 0, 0];

        // act - read index
        var result = NtfsIndex.Read(root, allocation, bitmap, ClusterSize);

        // assert - error is returned for first block and entry in second block is read
        var error = Assert.Single(result.Errors);
        Assert.Equal(0, error.Block);
        var entry = Assert.Single(result.Entries);
        Assert.Equal("b.txt", entry.FileName.Name);
    }

    [Fact]
    public void When_ReadingFileNames_Then_Win32NameIsPreferredOverDosName()
    {
        // arrange - dos and win32 file names
        var dosName = NtfsFileName.Parse(CreateFileName(5, "LONGFI~1.TXT", NtfsFileNameNamespace.Dos));
        var win32Name = NtfsFileName.Parse(CreateFileName(5, "Long file name.txt", NtfsFileNameNamespace.Win32));

        // act - get best name
        var best = NtfsFileName.GetBest([dosName, win32Name]);

        // assert - win32 name is used
        Assert.Equal("Long file name.txt", best.Name);
    }

    private static byte[] CreateFileName(long parent, string name,
        NtfsFileNameNamespace nameSpace = NtfsFileNameNamespace.Win32)
    {
        var value = new byte[NtfsFileName.MinLength + name.Length * 2];
        BinaryPrimitives.WriteUInt64LittleEndian(value, (ulong)parent | (1UL << 48));
        value[0x40] = (byte)name.Length;
        value[0x41] = (byte)nameSpace;
        Encoding.Unicode.GetBytes(name).CopyTo(value, NtfsFileName.MinLength);
        return value;
    }

    private static byte[] CreateEntry(long record, ushort sequence, long parent, string name)
    {
        var key = CreateFileName(parent, name);
        var length = (0x10 + key.Length + 7) & ~7;
        var entry = new byte[length];
        BinaryPrimitives.WriteUInt64LittleEndian(entry, (ulong)record | ((ulong)sequence << 48));
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(0x08), (ushort)length);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(0x0a), (ushort)key.Length);
        key.CopyTo(entry, 0x10);
        return entry;
    }

    /// <summary>
    /// Create index node with node header followed by entries and last entry.
    /// </summary>
    private static byte[] CreateNode(int size, IEnumerable<byte[]> entries)
    {
        var node = new byte[size];
        var position = 0x10;
        foreach (var entry in entries)
        {
            entry.CopyTo(node, position);
            position += entry.Length;
        }

        // last entry without key
        BinaryPrimitives.WriteUInt16LittleEndian(node.AsSpan(position + 0x08), 0x10);
        BinaryPrimitives.WriteUInt16LittleEndian(node.AsSpan(position + 0x0c), 0x02);
        position += 0x10;

        BinaryPrimitives.WriteInt32LittleEndian(node, 0x10);
        BinaryPrimitives.WriteInt32LittleEndian(node.AsSpan(0x04), position);
        BinaryPrimitives.WriteInt32LittleEndian(node.AsSpan(0x08), size);
        return node;
    }

    private static byte[] CreateIndexRoot(params byte[][] entries)
    {
        var node = CreateNode(0x10 + entries.Sum(x => x.Length) + 0x10, entries);
        var root = new byte[0x10 + node.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(root, NtfsAttributeType.FileName);
        BinaryPrimitives.WriteInt32LittleEndian(root.AsSpan(0x08), IndexBlockSize);
        root[0x0c] = 1;
        node.CopyTo(root, 0x10);
        return root;
    }

    /// <summary>
    /// Create index block with INDX header, node with entries and update sequence array prepared for writing.
    /// </summary>
    private static byte[] CreateIndexBlock(long vcn, params byte[][] entries)
    {
        const int usaOffset = 0x28;
        const int usaCount = IndexBlockSize / NtfsFixup.BlockSize + 1;
        var block = new byte[IndexBlockSize];
        Encoding.ASCII.GetBytes("INDX").CopyTo(block, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(0x04), usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(0x06), usaCount);
        BinaryPrimitives.WriteInt64LittleEndian(block.AsSpan(0x10), vcn);

        // node starts after header and update sequence array
        var nodeOffset = (usaOffset + usaCount * 2 + 7) & ~7;
        var node = CreateNode(IndexBlockSize - 0x18, entries);
        BinaryPrimitives.WriteInt32LittleEndian(node, nodeOffset - 0x18 + 0x10);
        var entriesLength = BinaryPrimitives.ReadInt32LittleEndian(node.AsSpan(0x04)) - 0x10;
        BinaryPrimitives.WriteInt32LittleEndian(node.AsSpan(0x04), nodeOffset - 0x18 + 0x10 + entriesLength);
        node.AsSpan(0, 0x10).CopyTo(block.AsSpan(0x18));
        node.AsSpan(0x10, entriesLength).CopyTo(block.AsSpan(nodeOffset + 0x10));
        return NtfsFixup.Prepare(block);
    }
}

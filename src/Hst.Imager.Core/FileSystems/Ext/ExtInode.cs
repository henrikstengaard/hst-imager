using System;
using System.Buffers.Binary;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Ext inode backed by its raw bytes, which are inode size bytes from inode table.
/// </summary>
public class ExtInode
{
    public const ushort TypeMask = 0xf000;
    public const ushort TypeRegular = 0x8000;
    public const ushort TypeDirectory = 0x4000;
    public const ushort TypeSymlink = 0xa000;

    public const uint FlagIndex = 0x1000;
    public const uint FlagHugeFile = 0x40000;
    public const uint FlagExtents = 0x80000;
    public const uint FlagEaInode = 0x200000;
    public const uint FlagInlineData = 0x10000000;

    public const int BlockOffset = 0x28;
    public const int BlockSize = 60;

    /// <summary>
    /// Index of double indirect block in i_block.
    /// </summary>
    public const int DoubleIndirectBlock = 13;

    private const int GoodOldInodeSize = 128;
    private const int ChecksumHiExtraEnd = 4;

    public byte[] Data { get; }

    public ExtInode(byte[] data)
    {
        Data = data;
    }

    private ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(offset));
    private uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offset));
    private void SetU16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(offset), value);
    private void SetU32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan(offset), value);

    public ushort Mode => U16(0x0);

    public long Size
    {
        get => U32(0x4) | (long)U32(0x6c) << 32;
        set
        {
            SetU32(0x4, (uint)value);
            SetU32(0x6c, (uint)(value >> 32));
        }
    }

    /// <summary>
    /// Deletion time, which is next inode in orphan list for orphan inodes.
    /// </summary>
    public uint Dtime
    {
        get => U32(0x14);
        set => SetU32(0x14, value);
    }

    public ushort LinksCount
    {
        get => U16(0x1a);
        set => SetU16(0x1a, value);
    }

    public uint Flags
    {
        get => U32(0x20);
        set => SetU32(0x20, value);
    }

    public uint Generation => U32(0x64);
    public int ExtraIsize => Data.Length > GoodOldInodeSize ? U16(0x80) : 0;

    public bool IsDirectory => (Mode & TypeMask) == TypeDirectory;
    public bool IsRegular => (Mode & TypeMask) == TypeRegular;
    public bool IsSymlink => (Mode & TypeMask) == TypeSymlink;
    public bool HasFlag(uint flag) => (Flags & flag) != 0;

    /// <summary>
    /// Inode has a valid file type: regular file, directory, symlink, character device, block device, fifo or
    /// socket.
    /// </summary>
    public bool HasValidType => (Mode & TypeMask) is TypeRegular or TypeDirectory or TypeSymlink or 0x2000 or 0x6000
        or 0x1000 or 0xc000;

    /// <summary>
    /// Get last modification time. Seconds are extended with epoch bits from extra time field, if inode is large
    /// enough to have it.
    /// </summary>
    public DateTime GetModifiedTime()
    {
        long seconds = (int)U32(0x10);
        if (Data.Length > GoodOldInodeSize && ExtraIsize >= 12 && GoodOldInodeSize + 12 <= Data.Length)
        {
            seconds += (long)(U32(0x88) & 3) << 32;
        }

        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
            return default;
        }
    }

    /// <summary>
    /// The 60 bytes i_block with block map or extent tree root.
    /// </summary>
    public Span<byte> Block => Data.AsSpan(BlockOffset, BlockSize);

    public uint GetBlockPointer(int index) => U32(BlockOffset + index * 4);
    public void SetBlockPointer(int index, uint value) => SetU32(BlockOffset + index * 4, value);

    /// <summary>
    /// Get i_blocks, high 16 bits are only used with huge_file feature.
    /// </summary>
    public long GetBlocks(bool hugeFile) => U32(0x1c) | (hugeFile ? (long)U16(0x74) << 32 : 0);

    /// <summary>
    /// Set i_blocks, high 16 bits are only used with huge_file feature.
    /// </summary>
    public void SetBlocks(long blocks, bool hugeFile)
    {
        SetU32(0x1c, (uint)blocks);
        if (hugeFile)
        {
            SetU16(0x74, (ushort)(blocks >> 32));
        }
    }

    /// <summary>
    /// Get number of 512 byte units or file system blocks per file system block in i_blocks, which is file system
    /// blocks for inodes with huge file flag.
    /// </summary>
    public long GetBlocksPerFileSystemBlock(bool hugeFile, int blockSize) =>
        hugeFile && HasFlag(FlagHugeFile) ? 1 : blockSize / 512;

    /// <summary>
    /// Get extended attribute block, high 16 bits are only used with 64bit feature.
    /// </summary>
    public long GetFileAcl(bool is64Bit) => U32(0x68) | (is64Bit ? (long)U16(0x76) << 32 : 0);

    public void SetFileAcl(long block, bool is64Bit)
    {
        SetU32(0x68, (uint)block);
        if (is64Bit)
        {
            SetU16(0x76, (ushort)(block >> 32));
        }
    }

    private bool HasChecksumHi => Data.Length > GoodOldInodeSize && ExtraIsize >= ChecksumHiExtraEnd;

    public uint Checksum => U16(0x7c) | (HasChecksumHi ? (uint)U16(0x82) << 16 : 0);

    /// <summary>
    /// Calculate inode checksum with checksum fields set to zero.
    /// </summary>
    public uint CalculateChecksum(uint csumSeed, uint inodeNumber)
    {
        var data = (byte[])Data.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x7c), 0);
        if (HasChecksumHi)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(0x82), 0);
        }

        var crc = ExtCrc.Crc32C(csumSeed, inodeNumber);
        crc = ExtCrc.Crc32C(crc, Generation);
        return ExtCrc.Crc32C(crc, data);
    }

    public bool IsChecksumValid(uint csumSeed, uint inodeNumber)
    {
        var crc = CalculateChecksum(csumSeed, inodeNumber);
        return Checksum == (HasChecksumHi ? crc : crc & 0xffff);
    }

    public void UpdateChecksum(uint csumSeed, uint inodeNumber)
    {
        var crc = CalculateChecksum(csumSeed, inodeNumber);
        SetU16(0x7c, (ushort)crc);
        if (HasChecksumHi)
        {
            SetU16(0x82, (ushort)(crc >> 16));
        }
    }

    /// <summary>
    /// Seed for checksums of extent tree and directory blocks owned by inode.
    /// </summary>
    public static uint GetInodeSeed(uint csumSeed, uint inodeNumber, uint generation) =>
        ExtCrc.Crc32C(ExtCrc.Crc32C(csumSeed, inodeNumber), generation);
}

using System;
using System.Buffers.Binary;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Ext group descriptor backed by its raw bytes, which are 32 bytes or 64 bytes with 64bit feature.
/// </summary>
public class ExtGroupDescriptor
{
    public const ushort FlagInodeUninit = 0x1;
    public const ushort FlagBlockUninit = 0x2;
    public const ushort FlagInodeZeroed = 0x4;

    private const int BlockBitmapCsumHiEnd = 0x3a;
    private const int InodeBitmapCsumHiEnd = 0x3c;

    public byte[] Data { get; }

    public ExtGroupDescriptor(byte[] data)
    {
        Data = data;
    }

    private bool Is64 => Data.Length >= 64;

    private ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(offset));
    private uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offset));
    private void SetU16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(offset), value);
    private void SetU32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan(offset), value);

    private long Get32(int lo, int hi) => U32(lo) | (Is64 ? (long)U32(hi) << 32 : 0);

    private void Set32(int lo, int hi, long value)
    {
        SetU32(lo, (uint)value);
        if (Is64)
        {
            SetU32(hi, (uint)(value >> 32));
        }
    }

    private uint Get16(int lo, int hi) => U16(lo) | (Is64 ? (uint)U16(hi) << 16 : 0);

    private void Set16(int lo, int hi, uint value)
    {
        SetU16(lo, (ushort)value);
        if (Is64)
        {
            SetU16(hi, (ushort)(value >> 16));
        }
    }

    public long BlockBitmap
    {
        get => Get32(0x0, 0x20);
        set => Set32(0x0, 0x20, value);
    }

    public long InodeBitmap
    {
        get => Get32(0x4, 0x24);
        set => Set32(0x4, 0x24, value);
    }

    public long InodeTable
    {
        get => Get32(0x8, 0x28);
        set => Set32(0x8, 0x28, value);
    }

    public uint FreeBlocksCount
    {
        get => Get16(0xc, 0x2c);
        set => Set16(0xc, 0x2c, value);
    }

    public uint FreeInodesCount
    {
        get => Get16(0xe, 0x2e);
        set => Set16(0xe, 0x2e, value);
    }

    public uint UsedDirsCount
    {
        get => Get16(0x10, 0x30);
        set => Set16(0x10, 0x30, value);
    }

    public ushort Flags
    {
        get => U16(0x12);
        set => SetU16(0x12, value);
    }

    public uint ItableUnused
    {
        get => Get16(0x1c, 0x32);
        set => Set16(0x1c, 0x32, value);
    }

    public ushort Checksum
    {
        get => U16(0x1e);
        set => SetU16(0x1e, value);
    }

    public bool HasFlag(ushort flag) => (Flags & flag) != 0;

    public uint BlockBitmapChecksum =>
        U16(0x18) | (Data.Length >= BlockBitmapCsumHiEnd ? (uint)U16(0x38) << 16 : 0);

    public uint InodeBitmapChecksum =>
        U16(0x1a) | (Data.Length >= InodeBitmapCsumHiEnd ? (uint)U16(0x3a) << 16 : 0);

    /// <summary>
    /// Set block bitmap checksum. High 16 bits are only stored in 64 byte group descriptors.
    /// </summary>
    public void SetBlockBitmapChecksum(uint crc)
    {
        SetU16(0x18, (ushort)crc);
        if (Data.Length >= BlockBitmapCsumHiEnd)
        {
            SetU16(0x38, (ushort)(crc >> 16));
        }
    }

    /// <summary>
    /// Set inode bitmap checksum. High 16 bits are only stored in 64 byte group descriptors.
    /// </summary>
    public void SetInodeBitmapChecksum(uint crc)
    {
        SetU16(0x1a, (ushort)crc);
        if (Data.Length >= InodeBitmapCsumHiEnd)
        {
            SetU16(0x3a, (ushort)(crc >> 16));
        }
    }

    /// <summary>
    /// Compare block bitmap checksum with crc, where high 16 bits are only compared in 64 byte group descriptors.
    /// </summary>
    public bool IsBlockBitmapChecksum(uint crc) =>
        BlockBitmapChecksum == (Data.Length >= BlockBitmapCsumHiEnd ? crc : crc & 0xffff);

    /// <summary>
    /// Compare inode bitmap checksum with crc, where high 16 bits are only compared in 64 byte group descriptors.
    /// </summary>
    public bool IsInodeBitmapChecksum(uint crc) =>
        InodeBitmapChecksum == (Data.Length >= InodeBitmapCsumHiEnd ? crc : crc & 0xffff);

    public ExtGroupDescriptor Copy() => new((byte[])Data.Clone());
}

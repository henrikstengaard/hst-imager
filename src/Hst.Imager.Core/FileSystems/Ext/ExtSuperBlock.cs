using System;
using System.Buffers.Binary;
using System.Text;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Ext superblock backed by its raw bytes, so fields not used by resizer are kept, when superblock is written.
/// </summary>
public class ExtSuperBlock
{
    /// <summary>
    /// Offset of primary superblock from start of file system.
    /// </summary>
    public const int Offset = 1024;

    public const int Size = 1024;
    public const ushort MagicValue = 0xef53;
    public const ushort StateValid = 0x1;
    public const ushort StateErrors = 0x2;
    public const ushort StateOrphans = 0x4;

    /// <summary>
    /// Journal backup type, where superblock has copy of journal inode blocks and size.
    /// </summary>
    public const byte JournalBackupBlocks = 1;

    public const int MaxVolumeNameLength = 16;

    private const int VolumeNameOffset = 0x78;
    private const int ChecksumOffset = 0x3fc;

    public byte[] Data { get; }

    public ExtSuperBlock(byte[] data)
    {
        if (data.Length != Size)
        {
            throw new ArgumentException($"Superblock must be {Size} bytes", nameof(data));
        }

        Data = data;
    }

    private ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(Data.AsSpan(offset));
    private uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(Data.AsSpan(offset));
    private void SetU16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(offset), value);
    private void SetU32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Data.AsSpan(offset), value);

    private long Get64(int lo, int hi) => U32(lo) | (Is64Bit ? (long)U32(hi) << 32 : 0);

    private void Set64(int lo, int hi, long value)
    {
        SetU32(lo, (uint)value);
        if (Is64Bit)
        {
            SetU32(hi, (uint)(value >> 32));
        }
    }

    public uint InodesCount
    {
        get => U32(0x0);
        set => SetU32(0x0, value);
    }

    public long BlocksCount
    {
        get => Get64(0x4, 0x150);
        set => Set64(0x4, 0x150, value);
    }

    public long ReservedBlocksCount
    {
        get => Get64(0x8, 0x154);
        set => Set64(0x8, 0x154, value);
    }

    public long FreeBlocksCount
    {
        get => Get64(0xc, 0x158);
        set => Set64(0xc, 0x158, value);
    }

    public uint FreeInodesCount
    {
        get => U32(0x10);
        set => SetU32(0x10, value);
    }

    public uint FirstDataBlock => U32(0x14);
    public uint LogBlockSize => U32(0x18);
    public uint LogClusterSize => U32(0x1c);
    public uint BlocksPerGroup => U32(0x20);
    public uint ClustersPerGroup => U32(0x24);
    public uint InodesPerGroup => U32(0x28);
    public ushort Magic => U16(0x38);

    public ushort State
    {
        get => U16(0x3a);
        set => SetU16(0x3a, value);
    }

    public uint RevLevel => U32(0x4c);
    public uint FirstInode => RevLevel == 0 ? 11 : U32(0x54);
    public int InodeSize => RevLevel == 0 ? 128 : U16(0x58);

    public ushort BlockGroupNumber
    {
        get => U16(0x5a);
        set => SetU16(0x5a, value);
    }

    public uint FeatureCompat => U32(0x5c);
    public uint FeatureIncompat => U32(0x60);

    public uint FeatureRoCompat
    {
        get => U32(0x64);
        set => SetU32(0x64, value);
    }

    public ReadOnlySpan<byte> Uuid => Data.AsSpan(0x68, 16);

    /// <summary>
    /// Volume name, which is max 16 bytes encoded as UTF-8.
    /// </summary>
    public string VolumeName
    {
        get => Encoding.UTF8.GetString(Data, VolumeNameOffset, MaxVolumeNameLength).Split('\0')[0];
        set
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length > MaxVolumeNameLength)
            {
                throw new ArgumentException($"Volume name must be max {MaxVolumeNameLength} bytes", nameof(value));
            }

            Data.AsSpan(VolumeNameOffset, MaxVolumeNameLength).Clear();
            bytes.CopyTo(Data, VolumeNameOffset);
        }
    }

    public ushort ReservedGdtBlocks
    {
        get => U16(0xce);
        set => SetU16(0xce, value);
    }

    public uint JournalInode => U32(0xe0);
    public uint JournalDevice => U32(0xe4);
    public uint LastOrphan
    {
        get => U32(0xe8);
        set => SetU32(0xe8, value);
    }

    public byte JournalBackupType => Data[0xfd];

    /// <summary>
    /// Size of group descriptors, which is 32 bytes unless file system has 64bit feature.
    /// </summary>
    public int DescriptorSize => Is64Bit ? U16(0xfe) : 32;

    public uint GetJournalBlock(int index) => U32(0x10c + index * 4);
    public void SetJournalBlock(int index, uint value) => SetU32(0x10c + index * 4, value);

    public int LogGroupsPerFlex => Data[0x174];

    public uint UserQuotaInode
    {
        get => U32(0x240);
        set => SetU32(0x240, value);
    }

    public uint GroupQuotaInode
    {
        get => U32(0x244);
        set => SetU32(0x244, value);
    }

    public uint OverheadClusters
    {
        get => U32(0x248);
        set => SetU32(0x248, value);
    }

    public uint LostAndFoundInode
    {
        get => U32(0x268);
        set => SetU32(0x268, value);
    }

    public uint ProjectQuotaInode
    {
        get => U32(0x26c);
        set => SetU32(0x26c, value);
    }

    public uint ChecksumSeed => U32(0x270);

    public uint OrphanFileInode
    {
        get => U32(0x280);
        set => SetU32(0x280, value);
    }

    public uint Checksum => U32(ChecksumOffset);

    public int BlockSize => 1024 << (int)LogBlockSize;

    public bool HasCompat(uint feature) => (FeatureCompat & feature) != 0;
    public bool HasIncompat(uint feature) => (FeatureIncompat & feature) != 0;
    public bool HasRoCompat(uint feature) => (FeatureRoCompat & feature) != 0;

    public bool Is64Bit => HasIncompat(ExtFeatures.Incompat64Bit);
    public bool HasMetadataCsum => HasRoCompat(ExtFeatures.RoCompatMetadataCsum);

    /// <summary>
    /// File system has group descriptor checksums (uninit_bg or metadata_csum), which makes group descriptor flags
    /// and unused inodes valid.
    /// </summary>
    public bool HasGroupDescCsum => HasMetadataCsum || HasRoCompat(ExtFeatures.RoCompatGdtCsum);

    /// <summary>
    /// Seed for metadata checksums.
    /// </summary>
    public uint CsumSeed => HasIncompat(ExtFeatures.IncompatCsumSeed) ? ChecksumSeed : ExtCrc.Crc32C(~0U, Uuid);

    public uint CalculateChecksum() => ExtCrc.Crc32C(~0U, Data.AsSpan(0, ChecksumOffset));

    /// <summary>
    /// Update checksum, if file system has metadata_csum feature.
    /// </summary>
    public void UpdateChecksum()
    {
        if (HasMetadataCsum)
        {
            SetU32(ChecksumOffset, CalculateChecksum());
        }
    }

    public ExtSuperBlock Copy() => new((byte[])Data.Clone());
}

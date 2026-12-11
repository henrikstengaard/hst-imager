using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Ext file system volume with superblock, group descriptors and layout, which reads and writes blocks in stream at
/// offset. Only file systems with features supported for moving and resizing can be read.
/// </summary>
public class ExtVolume
{
    public Stream Stream { get; }
    public long Offset { get; }
    public ExtSuperBlock SuperBlock { get; }
    public IReadOnlyList<ExtGroupDescriptor> Groups { get; }

    public int BlockSize { get; }
    public long BlocksCount { get; }
    public uint FirstDataBlock { get; }
    public uint BlocksPerGroup { get; }
    public uint InodesPerGroup { get; }
    public int InodeSize { get; }
    public int DescriptorSize { get; }
    public uint GroupCount { get; }
    public uint DescriptorBlocks { get; }
    public uint InodeBlocksPerGroup { get; }
    public uint CsumSeed { get; }
    public bool HasMetadataCsum { get; }
    public bool HasGroupDescCsum { get; }
    public bool HasHugeFile { get; }
    public bool Is64Bit { get; }
    public bool HasResizeInode { get; }
    public bool HasSparseSuper { get; }

    private ExtVolume(Stream stream, long offset, ExtSuperBlock superBlock, IReadOnlyList<ExtGroupDescriptor> groups)
    {
        Stream = stream;
        Offset = offset;
        SuperBlock = superBlock;
        Groups = groups;
        BlockSize = superBlock.BlockSize;
        BlocksCount = superBlock.BlocksCount;
        FirstDataBlock = superBlock.FirstDataBlock;
        BlocksPerGroup = superBlock.BlocksPerGroup;
        InodesPerGroup = superBlock.InodesPerGroup;
        InodeSize = superBlock.InodeSize;
        DescriptorSize = superBlock.DescriptorSize;
        GroupCount = GetGroupCount(BlocksCount, FirstDataBlock, BlocksPerGroup);
        DescriptorBlocks = GetDescriptorBlocks(GroupCount, DescriptorSize, BlockSize);
        InodeBlocksPerGroup = (uint)((InodesPerGroup * (long)InodeSize + BlockSize - 1) / BlockSize);
        CsumSeed = superBlock.CsumSeed;
        HasMetadataCsum = superBlock.HasMetadataCsum;
        HasGroupDescCsum = superBlock.HasGroupDescCsum;
        HasHugeFile = superBlock.HasRoCompat(ExtFeatures.RoCompatHugeFile);
        Is64Bit = superBlock.Is64Bit;
        HasResizeInode = superBlock.HasCompat(ExtFeatures.CompatResizeInode);
        HasSparseSuper = superBlock.HasRoCompat(ExtFeatures.RoCompatSparseSuper);
    }

    /// <summary>
    /// Create volume with superblock and group descriptors, which are not checked. Used by ext doctor and salvager
    /// reading damaged file systems.
    /// </summary>
    public static ExtVolume Create(Stream stream, long offset, ExtSuperBlock superBlock,
        IReadOnlyList<ExtGroupDescriptor> groups) => new(stream, offset, superBlock, groups);

    /// <summary>
    /// Read superblock at offset in stream. Returns error, if stream doesn't have an ext file system at offset.
    /// </summary>
    public static async Task<Result<ExtSuperBlock>> ReadSuperBlock(Stream stream, long offset,
        CancellationToken token)
    {
        if (stream.Length < offset + ExtSuperBlock.Offset + ExtSuperBlock.Size)
        {
            return new Result<ExtSuperBlock>(new Error("Ext superblock is outside stream"));
        }

        var data = new byte[ExtSuperBlock.Size];
        stream.Seek(offset + ExtSuperBlock.Offset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(data, token);
        var superBlock = new ExtSuperBlock(data);
        return superBlock.Magic != ExtSuperBlock.MagicValue || superBlock.LogBlockSize > 6 ||
               superBlock.BlocksPerGroup == 0 || superBlock.InodesPerGroup == 0
            ? new Result<ExtSuperBlock>(new Error("Ext superblock not found"))
            : new Result<ExtSuperBlock>(superBlock);
    }

    /// <summary>
    /// Read ext file system at offset in stream. Superblock is checked to be clean and only have features
    /// supported for moving and resizing. Group descriptors are checked to have valid checksums.
    /// </summary>
    public static async Task<Result<ExtVolume>> Read(Stream stream, long offset, CancellationToken token)
    {
        var superBlockResult = await ReadSuperBlock(stream, offset, token);
        if (superBlockResult.IsFaulted)
        {
            return new Result<ExtVolume>(superBlockResult.Error);
        }

        var superBlock = superBlockResult.Value;
        var checkResult = CheckSuperBlock(superBlock);
        if (checkResult.IsFaulted)
        {
            return new Result<ExtVolume>(checkResult.Error);
        }

        var blockSize = superBlock.BlockSize;
        var blocksCount = superBlock.BlocksCount;
        if (stream.Length < offset + blocksCount * blockSize)
        {
            return new Result<ExtVolume>(new Error(
                $"Ext file system size {blocksCount * blockSize} bytes is larger than partition"));
        }

        var groupCount = GetGroupCount(blocksCount, superBlock.FirstDataBlock, superBlock.BlocksPerGroup);
        var descriptorSize = superBlock.DescriptorSize;
        var descriptorBlocks = GetDescriptorBlocks(groupCount, descriptorSize, blockSize);
        var gdt = new byte[descriptorBlocks * blockSize];
        stream.Seek(offset + (superBlock.FirstDataBlock + 1L) * blockSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(gdt, token);

        var groups = new List<ExtGroupDescriptor>((int)groupCount);
        for (var group = 0; group < groupCount; group++)
        {
            groups.Add(new ExtGroupDescriptor(gdt.AsSpan(group * descriptorSize, descriptorSize).ToArray()));
        }

        var volume = new ExtVolume(stream, offset, superBlock, groups);
        for (var group = 0U; group < groupCount; group++)
        {
            var descriptor = groups[(int)group];
            if (volume.HasGroupDescCsum && descriptor.Checksum != volume.CalculateGroupChecksum(group, descriptor))
            {
                return new Result<ExtVolume>(CreateError($"Group descriptor {group} has invalid checksum"));
            }

            if (!volume.IsValidBlock(descriptor.BlockBitmap) || !volume.IsValidBlock(descriptor.InodeBitmap) ||
                !volume.IsValidBlock(descriptor.InodeTable) ||
                !volume.IsValidBlock(descriptor.InodeTable + volume.InodeBlocksPerGroup - 1))
            {
                return new Result<ExtVolume>(CreateError(
                    $"Group descriptor {group} has block bitmap, inode bitmap or inode table outside file system"));
            }
        }

        return new Result<ExtVolume>(volume);
    }

    /// <summary>
    /// Create error for inconsistent file system.
    /// </summary>
    public static Error CreateError(string message) =>
        new($"Ext file system has errors: {message}. Check file system with e2fsck in Linux");

    /// <summary>
    /// Check superblock is valid, clean and only has features supported for moving and resizing.
    /// </summary>
    public static Result CheckSuperBlock(ExtSuperBlock superBlock)
    {
        if (superBlock.Magic != ExtSuperBlock.MagicValue)
        {
            return new Result(new Error("Ext superblock not found"));
        }

        if (superBlock.RevLevel > 1)
        {
            return new Result(new Error($"Ext revision {superBlock.RevLevel} isn't supported"));
        }

        if (superBlock.HasMetadataCsum && superBlock.Checksum != superBlock.CalculateChecksum())
        {
            return new Result(CreateError("Superblock has invalid checksum"));
        }

        if (superBlock.HasIncompat(ExtFeatures.IncompatRecover))
        {
            return new Result(new Error(
                "Ext file system journal needs recovery. Mount and unmount file system in Linux or check it with e2fsck before moving or resizing it"));
        }

        if (superBlock.HasRoCompat(ExtFeatures.RoCompatOrphanPresent) || superBlock.LastOrphan != 0 ||
            (superBlock.State & ExtSuperBlock.StateOrphans) != 0)
        {
            return new Result(new Error(
                "Ext file system has orphan inodes, which are deleted but still open. Mount and unmount file system in Linux or check it with e2fsck before moving or resizing it"));
        }

        if ((superBlock.State & ExtSuperBlock.StateErrors) != 0)
        {
            return new Result(CreateError("File system state has errors"));
        }

        if ((superBlock.State & ExtSuperBlock.StateValid) == 0)
        {
            return new Result(new Error(
                "Ext file system isn't cleanly unmounted. Unmount file system in Linux or check it with e2fsck before moving or resizing it"));
        }

        var unsupported = ExtFeatures.GetNames(superBlock.FeatureCompat & ~ExtFeatures.SupportedCompat,
            superBlock.FeatureIncompat & ~ExtFeatures.SupportedIncompat,
            superBlock.FeatureRoCompat & ~ExtFeatures.SupportedRoCompat).ToList();
        if (unsupported.Count > 0)
        {
            return new Result(new Error(
                $"Ext file system has feature{(unsupported.Count > 1 ? "s" : string.Empty)} '{string.Join(", ", unsupported)}', which {(unsupported.Count > 1 ? "aren't" : "isn't")} supported for moving and resizing"));
        }

        if (superBlock.HasCompat(ExtFeatures.CompatHasJournal) && superBlock.JournalInode == 0)
        {
            return new Result(new Error(
                "Ext file system with external journal isn't supported for moving and resizing"));
        }

        return CheckLayout(superBlock);
    }

    /// <summary>
    /// Check superblock has a valid layout: block size, blocks and inodes per group, inode size, group descriptor
    /// size, first data block, inodes count and reserved group descriptor table blocks.
    /// </summary>
    public static Result CheckLayout(ExtSuperBlock superBlock)
    {
        if (superBlock.Magic != ExtSuperBlock.MagicValue || superBlock.LogBlockSize > 6)
        {
            return new Result(new Error("Ext superblock not found"));
        }

        var blockSize = superBlock.BlockSize;
        var inodeSize = superBlock.InodeSize;
        var descriptorSize = superBlock.DescriptorSize;
        var blocksPerGroup = superBlock.BlocksPerGroup;
        var inodesPerGroup = superBlock.InodesPerGroup;
        if (superBlock.LogClusterSize != superBlock.LogBlockSize ||
            superBlock.ClustersPerGroup != blocksPerGroup ||
            superBlock.FirstDataBlock != (blockSize == 1024 ? 1U : 0U) ||
            blocksPerGroup == 0 || inodesPerGroup == 0 ||
            blocksPerGroup % 8 != 0 || blocksPerGroup > blockSize * 8L ||
            inodesPerGroup % 8 != 0 || inodesPerGroup > blockSize * 8L ||
            inodeSize < 128 || inodeSize > blockSize || (inodeSize & (inodeSize - 1)) != 0 ||
            descriptorSize < 32 || descriptorSize > 1024 || (descriptorSize & (descriptorSize - 1)) != 0 ||
            (superBlock.Is64Bit && descriptorSize < 64) ||
            superBlock.BlocksCount <= superBlock.FirstDataBlock)
        {
            return new Result(CreateError("Superblock has invalid layout"));
        }

        var groupCount = GetGroupCount(superBlock.BlocksCount, superBlock.FirstDataBlock, blocksPerGroup);
        if ((long)groupCount * inodesPerGroup != superBlock.InodesCount)
        {
            return new Result(CreateError("Superblock has invalid inodes count"));
        }

        if (superBlock.HasCompat(ExtFeatures.CompatResizeInode) &&
            superBlock.ReservedGdtBlocks > blockSize / 4)
        {
            return new Result(CreateError("Superblock has invalid reserved GDT blocks"));
        }

        return new Result();
    }

    public static uint GetGroupCount(long blocksCount, uint firstDataBlock, uint blocksPerGroup) =>
        (uint)((blocksCount - firstDataBlock + blocksPerGroup - 1) / blocksPerGroup);

    public static uint GetDescriptorBlocks(uint groupCount, int descriptorSize, int blockSize) =>
        (uint)(((long)groupCount * descriptorSize + blockSize - 1) / blockSize);

    public bool IsValidBlock(long block) => block >= FirstDataBlock && block < BlocksCount;

    public long GetGroupFirstBlock(uint group) => FirstDataBlock + (long)group * BlocksPerGroup;

    /// <summary>
    /// Get number of blocks in group for file system with blocks count.
    /// </summary>
    public long GetGroupBlocks(uint group, long blocksCount) =>
        Math.Min(BlocksPerGroup, blocksCount - GetGroupFirstBlock(group));

    /// <summary>
    /// Group has a superblock and group descriptor table backup, which is every group without sparse_super
    /// feature or groups 0, 1 and powers of 3, 5 and 7 with sparse_super feature.
    /// </summary>
    public bool HasSuper(uint group)
    {
        if (group <= 1 || !HasSparseSuper)
        {
            return true;
        }

        if ((group & 1) == 0)
        {
            return false;
        }

        return IsPowerOf(group, 3) || IsPowerOf(group, 5) || IsPowerOf(group, 7);
    }

    private static bool IsPowerOf(uint value, uint root)
    {
        var power = (ulong)root;
        while (power < value)
        {
            power *= root;
        }

        return power == value;
    }

    /// <summary>
    /// Get number of blocks used by superblock, group descriptor table and reserved group descriptor table blocks
    /// at start of group.
    /// </summary>
    public uint GetSuperBlocks(uint group, uint descriptorBlocks, uint reservedGdtBlocks) =>
        HasSuper(group) ? 1 + descriptorBlocks + reservedGdtBlocks : 0;

    public ushort CalculateGroupChecksum(uint group, ExtGroupDescriptor descriptor)
    {
        var data = descriptor.Data;
        Span<byte> groupBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(groupBytes, group);
        if (HasMetadataCsum)
        {
            var copy = (byte[])data.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(0x1e), 0);
            var crc32 = ExtCrc.Crc32C(CsumSeed, group);
            crc32 = ExtCrc.Crc32C(crc32, copy);
            return (ushort)(crc32 & 0xffff);
        }

        var crc = ExtCrc.Crc16(0xffff, SuperBlock.Uuid);
        crc = ExtCrc.Crc16(crc, groupBytes);
        crc = ExtCrc.Crc16(crc, data.AsSpan(0, 0x1e));
        if (data.Length > 0x20)
        {
            crc = ExtCrc.Crc16(crc, data.AsSpan(0x20));
        }

        return crc;
    }

    public uint CalculateBitmapChecksum(ReadOnlySpan<byte> bitmap) => ExtCrc.Crc32C(CsumSeed, bitmap);

    public async Task<byte[]> ReadBlocks(long block, long count, CancellationToken token)
    {
        var data = new byte[count * BlockSize];
        Stream.Seek(Offset + block * BlockSize, SeekOrigin.Begin);
        await Stream.ReadExactlyAsync(data, token);
        return data;
    }

    public Task<byte[]> ReadBlock(long block, CancellationToken token) => ReadBlocks(block, 1, token);

    public async Task WriteBlocks(long block, byte[] data, int offset, int count)
    {
        Stream.Seek(Offset + block * BlockSize, SeekOrigin.Begin);
        await Stream.WriteAsync(data.AsMemory(offset, count * BlockSize), CancellationToken.None);
    }

    public Task WriteBlock(long block, byte[] data) => WriteBlocks(block, data, 0, 1);

    /// <summary>
    /// Write superblock for group, which is primary superblock for group 0 or a backup superblock. Group number
    /// and checksum are updated in a copy of superblock.
    /// </summary>
    public async Task WriteSuperBlock(ExtSuperBlock superBlock, uint group)
    {
        var copy = superBlock.Copy();
        copy.BlockGroupNumber = (ushort)group;
        copy.UpdateChecksum();

        long block;
        int offset;
        if (group == 0)
        {
            block = ExtSuperBlock.Offset / BlockSize;
            offset = ExtSuperBlock.Offset % BlockSize;
        }
        else
        {
            block = GetGroupFirstBlock(group);
            offset = 0;
        }

        var data = await ReadBlock(block, CancellationToken.None);
        Array.Copy(copy.Data, 0, data, offset, ExtSuperBlock.Size);
        await WriteBlock(block, data);
    }

    /// <summary>
    /// Write group descriptor table at block.
    /// </summary>
    public async Task WriteGroupDescriptors(IReadOnlyList<ExtGroupDescriptor> groups, long block,
        uint descriptorBlocks)
    {
        var data = new byte[descriptorBlocks * BlockSize];
        for (var group = 0; group < groups.Count; group++)
        {
            Array.Copy(groups[group].Data, 0, data, group * DescriptorSize, DescriptorSize);
        }

        await WriteBlocks(block, data, 0, (int)descriptorBlocks);
    }

    /// <summary>
    /// Get block and offset in block of inode in inode table.
    /// </summary>
    public (long Block, int Offset) GetInodeLocation(uint inodeNumber, IReadOnlyList<ExtGroupDescriptor> groups)
    {
        var group = (inodeNumber - 1) / InodesPerGroup;
        var index = (inodeNumber - 1) % InodesPerGroup;
        var byteOffset = (long)index * InodeSize;
        return (groups[(int)group].InodeTable + byteOffset / BlockSize, (int)(byteOffset % BlockSize));
    }

    public async Task<ExtInode> ReadInode(uint inodeNumber, CancellationToken token)
    {
        var (block, offset) = GetInodeLocation(inodeNumber, Groups);
        var data = await ReadBlock(block, token);
        return new ExtInode(data.AsSpan(offset, InodeSize).ToArray());
    }
}

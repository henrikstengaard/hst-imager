using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Blocks used by an inode: data extents, extent tree or indirect blocks and extended attribute block. Resize inode
/// only has its double indirect block, as its other blocks are reserved group descriptor table blocks.
/// </summary>
public class ExtInodeBlocks
{
    public uint Inode { get; init; }
    public uint Generation { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsIndexed { get; init; }
    public bool IsExtents { get; init; }
    public bool IsResizeInode { get; init; }
    public ExtExtent[] Extents { get; init; } = [];
    public long[] MetaBlocks { get; init; } = [];
    public long XattrBlock { get; init; }
}

/// <summary>
/// State of an ext file system read for shrinking: block and inode bitmaps, metadata blocks and blocks used by
/// inodes. Reading state checks file system is consistent: blocks used by inodes are marked used in block bitmap
/// and are only used once, checksums are valid.
/// </summary>
public class ExtFileSystemState
{
    private const uint XattrMagic = 0xea020000;
    private const int XattrChecksumOffset = 0x10;
    private const int ChunkBlocks = 256;

    public ExtVolume Volume { get; }

    /// <summary>
    /// Blocks used according to block bitmaps. Bitmaps of groups with block uninit flag are calculated.
    /// </summary>
    public ExtBitmap UsedBlocks { get; }

    /// <summary>
    /// Blocks used by superblocks, group descriptor tables, reserved group descriptor tables, bitmaps and inode
    /// tables.
    /// </summary>
    public ExtBitmap MetadataBlocks { get; }

    /// <summary>
    /// Blocks used by inodes.
    /// </summary>
    public ExtBitmap OwnedBlocks { get; }

    /// <summary>
    /// Inodes used according to inode bitmaps, index is inode number - 1.
    /// </summary>
    public ExtBitmap UsedInodes { get; }

    /// <summary>
    /// Inodes using blocks.
    /// </summary>
    public List<ExtInodeBlocks> Inodes { get; } = [];

    public Dictionary<uint, ExtInodeBlocks> InodesByNumber { get; } = new();

    private readonly HashSet<long> _xattrBlocks = [];

    private ExtFileSystemState(ExtVolume volume)
    {
        Volume = volume;
        UsedBlocks = new ExtBitmap(volume.BlocksCount);
        MetadataBlocks = new ExtBitmap(volume.BlocksCount);
        OwnedBlocks = new ExtBitmap(volume.BlocksCount);
        UsedInodes = new ExtBitmap((long)volume.GroupCount * volume.InodesPerGroup);
    }

    public static async Task<Result<ExtFileSystemState>> Read(ExtVolume volume,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        progress?.Report(new FileSystemResizeProgress("Checking file system", 0, 0));

        var state = new ExtFileSystemState(volume);
        for (var group = 0U; group < volume.GroupCount; group++)
        {
            token.ThrowIfCancellationRequested();
            var result = await ReadBlockBitmap(volume, group, state.UsedBlocks, token);
            if (result.IsFaulted)
            {
                return new Result<ExtFileSystemState>(result.Error);
            }

            state.MarkMetadata(group);
        }

        var metadataResult = state.CheckMetadata();
        if (metadataResult.IsFaulted)
        {
            return new Result<ExtFileSystemState>(metadataResult.Error);
        }

        for (var group = 0U; group < volume.GroupCount; group++)
        {
            token.ThrowIfCancellationRequested();
            var result = await state.ReadInodes(group, token);
            if (result.IsFaulted)
            {
                return new Result<ExtFileSystemState>(result.Error);
            }
        }

        return new Result<ExtFileSystemState>(state);
    }

    /// <summary>
    /// Read block bitmap of group into bitmap of used blocks. Bitmap of a group with block uninit flag is
    /// calculated from metadata in group.
    /// </summary>
    public static async Task<Result> ReadBlockBitmap(ExtVolume volume, uint group, ExtBitmap usedBlocks,
        CancellationToken token)
    {
        var descriptor = volume.Groups[(int)group];
        var start = volume.GetGroupFirstBlock(group);
        var count = volume.GetGroupBlocks(group, volume.BlocksCount);
        if (volume.HasGroupDescCsum && descriptor.HasFlag(ExtGroupDescriptor.FlagBlockUninit))
        {
            usedBlocks.SetRange(start, volume.GetSuperBlocks(group, volume.DescriptorBlocks,
                volume.SuperBlock.ReservedGdtBlocks), true);
            foreach (var (block, blocks) in GetGroupTables(volume, descriptor))
            {
                if (block >= start && block + blocks <= start + count)
                {
                    usedBlocks.SetRange(block, blocks, true);
                }
            }

            return new Result();
        }

        var bitmap = await volume.ReadBlock(descriptor.BlockBitmap, token);
        if (volume.HasMetadataCsum && !descriptor.IsBlockBitmapChecksum(
                volume.CalculateBitmapChecksum(bitmap.AsSpan(0, (int)(volume.BlocksPerGroup / 8)))))
        {
            return new Result(ExtVolume.CreateError($"Block bitmap of group {group} has invalid checksum"));
        }

        usedBlocks.CopyFrom(bitmap, start, count);
        return new Result();
    }

    /// <summary>
    /// Get block bitmap, inode bitmap and inode table of group as start block and number of blocks.
    /// </summary>
    public static IEnumerable<(long Block, long Blocks)> GetGroupTables(ExtVolume volume,
        ExtGroupDescriptor descriptor)
    {
        yield return (descriptor.BlockBitmap, 1);
        yield return (descriptor.InodeBitmap, 1);
        yield return (descriptor.InodeTable, volume.InodeBlocksPerGroup);
    }

    private void MarkMetadata(uint group)
    {
        MetadataBlocks.SetRange(Volume.GetGroupFirstBlock(group),
            Volume.GetSuperBlocks(group, Volume.DescriptorBlocks, Volume.SuperBlock.ReservedGdtBlocks), true);
        foreach (var (block, blocks) in GetGroupTables(Volume, Volume.Groups[(int)group]))
        {
            MetadataBlocks.SetRange(block, blocks, true);
        }
    }

    private Result CheckMetadata()
    {
        var firstDataBlock = Volume.FirstDataBlock;
        var notUsed = MetadataBlocks.NextSetExcept(firstDataBlock, Volume.BlocksCount, UsedBlocks);
        return notUsed >= 0
            ? new Result(ExtVolume.CreateError($"Metadata block {notUsed} isn't marked used in block bitmap"))
            : new Result();
    }

    private async Task<Result> ReadInodes(uint group, CancellationToken token)
    {
        var volume = Volume;
        var descriptor = volume.Groups[(int)group];
        if (volume.HasGroupDescCsum && descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit))
        {
            return new Result();
        }

        var inodesPerGroup = volume.InodesPerGroup;
        var bitmap = await volume.ReadBlock(descriptor.InodeBitmap, token);
        if (volume.HasMetadataCsum && !descriptor.IsInodeBitmapChecksum(
                volume.CalculateBitmapChecksum(bitmap.AsSpan(0, (int)(inodesPerGroup / 8)))))
        {
            return new Result(ExtVolume.CreateError($"Inode bitmap of group {group} has invalid checksum"));
        }

        var firstIndex = (long)group * inodesPerGroup;
        UsedInodes.CopyFrom(bitmap, firstIndex, inodesPerGroup);

        var itableUnused = volume.HasGroupDescCsum ? descriptor.ItableUnused : 0;
        if (itableUnused > inodesPerGroup)
        {
            return new Result(ExtVolume.CreateError($"Group {group} has invalid unused inodes count"));
        }

        var usedInodes = inodesPerGroup - itableUnused;
        if (UsedInodes.NextSet(firstIndex + usedInodes, firstIndex + inodesPerGroup) >= 0)
        {
            return new Result(ExtVolume.CreateError($"Group {group} has used inodes marked unused"));
        }

        var inodesPerBlock = volume.BlockSize / volume.InodeSize;
        var tableBlocks = (usedInodes + inodesPerBlock - 1) / inodesPerBlock;
        for (var blockIndex = 0L; blockIndex < tableBlocks; blockIndex += ChunkBlocks)
        {
            var blocks = Math.Min(ChunkBlocks, tableBlocks - blockIndex);
            var firstChunkIndex = blockIndex * inodesPerBlock;
            if (UsedInodes.NextSet(firstIndex + firstChunkIndex,
                    firstIndex + Math.Min(usedInodes, firstChunkIndex + blocks * inodesPerBlock)) < 0)
            {
                continue;
            }

            var data = await volume.ReadBlocks(descriptor.InodeTable + blockIndex, blocks, token);
            for (var i = 0L; i < blocks * inodesPerBlock && firstChunkIndex + i < usedInodes; i++)
            {
                var index = firstChunkIndex + i;
                if (!UsedInodes[firstIndex + index])
                {
                    continue;
                }

                var inodeNumber = (uint)(firstIndex + index + 1);
                var inode = new ExtInode(data.AsSpan((int)(i * volume.InodeSize), volume.InodeSize).ToArray());
                var result = await ReadInode(inodeNumber, inode, token);
                if (result.IsFaulted)
                {
                    return result;
                }
            }
        }

        return new Result();
    }

    private async Task<Result> ReadInode(uint inodeNumber, ExtInode inode, CancellationToken token)
    {
        var volume = Volume;
        if (volume.HasMetadataCsum && !inode.IsChecksumValid(volume.CsumSeed, inodeNumber))
        {
            return new Result(ExtVolume.CreateError($"Inode {inodeNumber} has invalid checksum"));
        }

        if (inodeNumber == 1)
        {
            return inode.GetBlocks(volume.HasHugeFile) != 0
                ? new Result(new Error(
                    "Ext file system has bad blocks, which isn't supported for moving and resizing"))
                : new Result();
        }

        if (inodeNumber == 7 && volume.HasResizeInode)
        {
            var doubleIndirect = inode.GetBlockPointer(ExtInode.DoubleIndirectBlock);
            if (!volume.IsValidBlock(doubleIndirect))
            {
                return new Result(ExtVolume.CreateError("Resize inode is invalid"));
            }

            var ownResult = Own(inodeNumber, doubleIndirect, 1);
            if (ownResult.IsFaulted)
            {
                return ownResult;
            }

            Add(new ExtInodeBlocks { Inode = inodeNumber, IsResizeInode = true, MetaBlocks = [doubleIndirect] });
            return new Result();
        }

        if (inode.HasFlag(ExtInode.FlagInlineData))
        {
            return new Result(new Error(
                "Ext file system has inodes with inline data, which isn't supported for moving and resizing"));
        }

        var xattrBlock = inode.GetFileAcl(volume.Is64Bit);
        if (xattrBlock != 0 && !_xattrBlocks.Contains(xattrBlock))
        {
            var xattrResult = await ReadXattrBlock(inodeNumber, xattrBlock, token);
            if (xattrResult.IsFaulted)
            {
                return xattrResult;
            }
        }

        var extents = new List<ExtExtent>();
        var metaBlocks = new List<long>();
        if (HasBlocks(inode, xattrBlock))
        {
            var readResult = inode.HasFlag(ExtInode.FlagExtents)
                ? await ExtExtentTree.Read(volume, inodeNumber, inode, extents, metaBlocks, token)
                : await ExtBlockMap.Read(volume, inodeNumber, inode, extents, metaBlocks, token);
            if (readResult.IsFaulted)
            {
                return readResult;
            }

            foreach (var extent in extents)
            {
                var ownResult = Own(inodeNumber, extent.Physical, extent.Length);
                if (ownResult.IsFaulted)
                {
                    return ownResult;
                }
            }

            foreach (var block in metaBlocks)
            {
                var ownResult = Own(inodeNumber, block, 1);
                if (ownResult.IsFaulted)
                {
                    return ownResult;
                }
            }
        }

        if (extents.Count == 0 && metaBlocks.Count == 0 && xattrBlock == 0)
        {
            return new Result();
        }

        Add(new ExtInodeBlocks
        {
            Inode = inodeNumber,
            Generation = inode.Generation,
            IsDirectory = inode.IsDirectory,
            IsIndexed = inode.IsDirectory && inode.HasFlag(ExtInode.FlagIndex) &&
                        volume.SuperBlock.HasCompat(ExtFeatures.CompatDirIndex),
            IsExtents = inode.HasFlag(ExtInode.FlagExtents),
            Extents = extents.ToArray(),
            MetaBlocks = metaBlocks.ToArray(),
            XattrBlock = xattrBlock
        });
        return new Result();
    }

    /// <summary>
    /// Inode has data blocks, which are regular files, directories and symlinks, which aren't fast symlinks with
    /// target stored in inode.
    /// </summary>
    private bool HasBlocks(ExtInode inode, long xattrBlock)
    {
        if (inode.IsRegular || inode.IsDirectory)
        {
            return true;
        }

        if (!inode.IsSymlink)
        {
            return false;
        }

        if (inode.HasFlag(ExtInode.FlagExtents))
        {
            return true;
        }

        var xattrBlocks = xattrBlock != 0 ? inode.GetBlocksPerFileSystemBlock(Volume.HasHugeFile, Volume.BlockSize) : 0;
        return inode.GetBlocks(Volume.HasHugeFile) - xattrBlocks != 0;
    }

    private async Task<Result> ReadXattrBlock(uint inodeNumber, long block, CancellationToken token)
    {
        var volume = Volume;
        if (!volume.IsValidBlock(block))
        {
            return new Result(ExtVolume.CreateError($"Inode {inodeNumber} has extended attribute block outside file system"));
        }

        var data = await volume.ReadBlock(block, token);
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != XattrMagic)
        {
            return new Result(ExtVolume.CreateError($"Extended attribute block {block} is invalid"));
        }

        if (volume.HasMetadataCsum && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(XattrChecksumOffset)) !=
            CalculateXattrChecksum(volume, data, block))
        {
            return new Result(ExtVolume.CreateError($"Extended attribute block {block} has invalid checksum"));
        }

        _xattrBlocks.Add(block);
        return Own(inodeNumber, block, 1);
    }

    /// <summary>
    /// Calculate checksum of extended attribute block, which includes block number.
    /// </summary>
    public static uint CalculateXattrChecksum(ExtVolume volume, byte[] data, long block)
    {
        var copy = (byte[])data.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(XattrChecksumOffset), 0);
        var crc = ExtCrc.Crc32C(volume.CsumSeed, (ulong)block);
        return ExtCrc.Crc32C(crc, copy);
    }

    /// <summary>
    /// Update checksum of extended attribute block at block.
    /// </summary>
    public static void UpdateXattrChecksum(ExtVolume volume, byte[] data, long block) =>
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(XattrChecksumOffset),
            CalculateXattrChecksum(volume, data, block));

    private Result Own(uint inodeNumber, long block, long blocks)
    {
        var end = block + blocks;
        if (UsedBlocks.NextClear(block, end) >= 0 || MetadataBlocks.NextSet(block, end) >= 0 ||
            OwnedBlocks.NextSet(block, end) >= 0)
        {
            return new Result(ExtVolume.CreateError(
                $"Inode {inodeNumber} uses blocks {block}-{end - 1}, which are free, metadata or used by another inode"));
        }

        OwnedBlocks.SetRange(block, blocks, true);
        return new Result();
    }

    private void Add(ExtInodeBlocks inodeBlocks)
    {
        Inodes.Add(inodeBlocks);
        InodesByNumber[inodeBlocks.Inode] = inodeBlocks;
    }
}

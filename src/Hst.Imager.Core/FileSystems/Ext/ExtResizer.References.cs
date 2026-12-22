using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Updating checksums and directory entries referring to relocated blocks and inodes.
/// </summary>
public static partial class ExtResizer
{
    /// <summary>
    /// Update checksums of relocated extended attribute blocks, which include block number.
    /// </summary>
    private static async Task UpdateXattrChecksums(ExtVolume volume, ExtFileSystemState state, ShrinkPlan plan)
    {
        foreach (var block in state.Inodes.Select(x => x.XattrBlock).Where(x => x != 0).Distinct())
        {
            var newBlock = plan.Map(block);
            if (newBlock == block)
            {
                continue;
            }

            var data = await volume.ReadBlock(newBlock, CancellationToken.None);
            ExtFileSystemState.UpdateXattrChecksum(volume, data, newBlock);
            await volume.WriteBlock(newBlock, data);
        }
    }

    /// <summary>
    /// Update checksums of orphan file blocks, which include block number and inode number.
    /// </summary>
    private static async Task UpdateOrphanFileChecksums(ExtVolume volume, ExtFileSystemState state, ShrinkPlan plan)
    {
        var inodeNumber = volume.SuperBlock.OrphanFileInode;
        if (!volume.SuperBlock.HasCompat(ExtFeatures.CompatOrphanFile) || inodeNumber == 0 ||
            !state.InodesByNumber.TryGetValue(inodeNumber, out var inodeBlocks))
        {
            return;
        }

        var newInodeNumber = plan.MapInode(inodeNumber);
        if (newInodeNumber == inodeNumber &&
            inodeBlocks.Extents.All(x => x.Physical + x.Length <= plan.Layout.BlocksCount))
        {
            return;
        }

        var blockSize = volume.BlockSize;
        var seed = ExtInode.GetInodeSeed(volume.CsumSeed, newInodeNumber, inodeBlocks.Generation);
        var entriesSize = (blockSize - OrphanBlockTailSize) / 4 * 4;
        foreach (var extent in inodeBlocks.Extents)
        {
            for (var i = 0L; i < extent.Length; i++)
            {
                var block = plan.Map(extent.Physical + i);
                var data = await volume.ReadBlock(block, CancellationToken.None);
                if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(blockSize - OrphanBlockTailSize)) !=
                    OrphanBlockMagic)
                {
                    continue;
                }

                var crc = ExtCrc.Crc32C(seed, (ulong)block);
                crc = ExtCrc.Crc32C(crc, data.AsSpan(0, entriesSize));
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(blockSize - 4), crc);
                await volume.WriteBlock(block, data);
            }
        }
    }

    /// <summary>
    /// Update directory entries of directory with new inode numbers and update checksums of directory blocks,
    /// if directory entries or inode number of directory are changed. Without plan directory blocks are only
    /// checked to have valid directory entries and checksums.
    /// </summary>
    private static async Task<Result> UpdateDirectory(ExtVolume volume, ShrinkPlan plan, ExtInodeBlocks directory,
        bool write, CancellationToken token)
    {
        var blockSize = volume.BlockSize;
        var inodeNumber = plan?.MapInode(directory.Inode) ?? directory.Inode;
        var isMoved = inodeNumber != directory.Inode;
        var seed = volume.HasMetadataCsum
            ? ExtInode.GetInodeSeed(volume.CsumSeed, inodeNumber, directory.Generation)
            : 0;
        var inodeMap = plan?.InodeMap ?? new Dictionary<uint, uint>();
        var blocks = new Dictionary<long, long>();
        foreach (var extent in directory.Extents.Where(x => !x.Uninit))
        {
            for (var i = 0L; i < extent.Length; i++)
            {
                var block = extent.Physical + i;
                blocks[extent.Logical + i] = plan?.Map(block) ?? block;
            }
        }

        // find hashed directory index nodes, which have different checksums than leaf blocks
        var indexBlocks = new HashSet<long>();
        if (directory.IsIndexed && volume.HasMetadataCsum && blocks.TryGetValue(0, out var rootBlock))
        {
            var root = await volume.ReadBlock(rootBlock, token);
            var rootCountLimit = ExtDirectory.GetDxCountLimit(root, true, blockSize, true);
            if (rootCountLimit == null)
            {
                return new Result(ExtVolume.CreateError($"Directory inode {directory.Inode} has invalid index"));
            }

            indexBlocks.Add(0);
            var level = ExtDirectory.GetDxChildBlocks(root, rootCountLimit.Value.CountOffset,
                rootCountLimit.Value.Count).ToList();
            for (var depth = 0; depth < ExtDirectory.GetDxIndirectLevels(root); depth++)
            {
                var next = new List<long>();
                foreach (var logical in level)
                {
                    if (!blocks.TryGetValue(logical, out var nodeBlock) || !indexBlocks.Add(logical))
                    {
                        return new Result(ExtVolume.CreateError(
                            $"Directory inode {directory.Inode} has invalid index"));
                    }

                    var node = await volume.ReadBlock(nodeBlock, token);
                    var nodeCountLimit = ExtDirectory.GetDxCountLimit(node, false, blockSize, true);
                    if (nodeCountLimit == null)
                    {
                        return new Result(ExtVolume.CreateError(
                            $"Directory inode {directory.Inode} has invalid index"));
                    }

                    next.AddRange(ExtDirectory.GetDxChildBlocks(node, nodeCountLimit.Value.CountOffset,
                        nodeCountLimit.Value.Count));
                }

                level = next;
            }
        }

        foreach (var (logical, block) in blocks)
        {
            var data = await volume.ReadBlock(block, token);
            var changed = ExtDirectory.RemapEntries(data, blockSize, inodeMap);
            if (changed == null)
            {
                return new Result(ExtVolume.CreateError(
                    $"Directory inode {directory.Inode} has invalid directory entries in block {block}"));
            }

            var isIndex = indexBlocks.Contains(logical);
            (int CountOffset, int Limit, int Count)? countLimit = null;
            if (isIndex)
            {
                countLimit = ExtDirectory.GetDxCountLimit(data, logical == 0, blockSize, true);
            }

            if (!write)
            {
                if (volume.HasMetadataCsum && !IsDirectoryChecksumValid(data, blockSize, seed, countLimit))
                {
                    return new Result(ExtVolume.CreateError(
                        $"Directory inode {directory.Inode} has invalid checksum in block {block}"));
                }

                continue;
            }

            if (volume.HasMetadataCsum && (changed.Value || isMoved))
            {
                if (countLimit.HasValue)
                {
                    ExtDirectory.UpdateDxChecksum(data, countLimit.Value.CountOffset, countLimit.Value.Limit,
                        countLimit.Value.Count, seed);
                }
                else if (ExtDirectory.HasTail(data, blockSize))
                {
                    ExtDirectory.UpdateTailChecksum(data, blockSize, seed);
                }

                await volume.WriteBlock(block, data);
            }
            else if (changed.Value)
            {
                await volume.WriteBlock(block, data);
            }
        }

        return new Result();
    }

    private static bool IsDirectoryChecksumValid(byte[] data, int blockSize, uint seed,
        (int CountOffset, int Limit, int Count)? countLimit)
    {
        if (countLimit.HasValue)
        {
            var (countOffset, limit, count) = countLimit.Value;
            return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(countOffset + limit * 8 + 4)) ==
                   ExtDirectory.CalculateDxChecksum(data, countOffset, limit, count, seed);
        }

        return !ExtDirectory.HasTail(data, blockSize) || ExtDirectory.IsTailChecksumValid(data, blockSize, seed);
    }
}

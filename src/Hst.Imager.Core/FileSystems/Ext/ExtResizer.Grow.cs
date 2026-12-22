using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Expanding ext file systems by adding block groups.
/// </summary>
public static partial class ExtResizer
{
    private static async Task<Result<FileSystemResizeResult>> Grow(ExtVolume volume, Layout layout, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, List<string> messages)
    {
        var usedBlocks = new ExtBitmap(layout.BlocksCount);
        var lastGroup = volume.GroupCount - 1;
        var bitmapResult = await ExtFileSystemState.ReadBlockBitmap(volume, lastGroup, usedBlocks,
            CancellationToken.None);
        if (bitmapResult.IsFaulted)
        {
            return new Result<FileSystemResizeResult>(bitmapResult.Error);
        }

        if (layout.GroupCount > volume.GroupCount)
        {
            messages.Add($"Adding {layout.GroupCount - volume.GroupCount} block groups");
        }

        var result = CreateResult(volume, layout, 0, messages);
        if (dryRun)
        {
            return new Result<FileSystemResizeResult>(result);
        }

        progress?.Report(new FileSystemResizeProgress("Adding block groups", 0, 0));

        var groups = volume.Groups.Select(x => x.Copy()).ToList();
        var blockSize = volume.BlockSize;
        var inodesPerGroup = volume.InodesPerGroup;

        // last group is expanded with free blocks
        if (volume.GetGroupBlocks(lastGroup, layout.BlocksCount) > volume.GetGroupBlocks(lastGroup, volume.BlocksCount))
        {
            await WriteBlockBitmap(volume, groups[(int)lastGroup], lastGroup, usedBlocks, layout.BlocksCount);
        }

        var zeroInodeTable = !volume.HasGroupDescCsum;
        var zeroBlocks = zeroInodeTable ? new byte[Math.Max(1, CopyChunkSize / blockSize) * blockSize] : null;
        var usedInodes = new ExtBitmap((long)layout.GroupCount * inodesPerGroup);
        for (var group = volume.GroupCount; group < layout.GroupCount; group++)
        {
            var start = volume.GetGroupFirstBlock(group);
            var superBlocks = volume.GetSuperBlocks(group, layout.DescriptorBlocks, layout.ReservedGdtBlocks);
            var blockBitmap = start + superBlocks;
            usedBlocks.SetRange(start, superBlocks + 2 + volume.InodeBlocksPerGroup, true);

            var descriptor = new ExtGroupDescriptor(new byte[volume.DescriptorSize])
            {
                BlockBitmap = blockBitmap,
                InodeBitmap = blockBitmap + 1,
                InodeTable = blockBitmap + 2,
                FreeInodesCount = inodesPerGroup,
                UsedDirsCount = 0,
                Flags = volume.HasGroupDescCsum ? ExtGroupDescriptor.FlagInodeUninit : (ushort)0,
                ItableUnused = volume.HasGroupDescCsum ? inodesPerGroup : 0
            };
            groups.Add(descriptor);

            if (zeroInodeTable)
            {
                for (var block = 0L; block < volume.InodeBlocksPerGroup; block += zeroBlocks.Length / blockSize)
                {
                    var blocks = (int)Math.Min(zeroBlocks.Length / blockSize, volume.InodeBlocksPerGroup - block);
                    await volume.WriteBlocks(descriptor.InodeTable + block, zeroBlocks, 0, blocks);
                }
            }

            await WriteInodeBitmap(volume, descriptor, group, usedInodes);
            await WriteBlockBitmap(volume, descriptor, group, usedBlocks, layout.BlocksCount);
        }

        if (volume.HasResizeInode)
        {
            var inode = await volume.ReadInode(7, CancellationToken.None);
            await RebuildResizeInode(volume, inode, inode.GetBlockPointer(ExtInode.DoubleIndirectBlock), layout);
            await WriteInodes(volume, groups, [(7, inode)], new Dictionary<long, byte[]>());
        }

        await WriteMetadata(volume, layout, groups, volume.SuperBlock.Copy());
        await volume.Stream.FlushAsync(CancellationToken.None);
        return new Result<FileSystemResizeResult>(result);
    }
}

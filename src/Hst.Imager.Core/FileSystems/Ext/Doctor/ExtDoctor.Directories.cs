using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Check directory blocks, directory entries and hashed directory indexes.
/// </summary>
public partial class ExtDoctor
{
    private async Task CheckDirectories(InodeState root, CancellationToken token)
    {
        root.Parent = RootInode;
        var queue = new List<InodeState> { root };
        var queued = new HashSet<uint> { RootInode };
        var index = 0;
        while (true)
        {
            while (index < queue.Count)
            {
                token.ThrowIfCancellationRequested();
                var directory = queue[index++];
                if (_inodes.ContainsKey(directory.Number))
                {
                    await CheckDirectory(directory, queue, queued, token);
                }
            }

            var remaining = _inodes.Values.Where(x => x.IsDirectory && !queued.Contains(x.Number))
                .OrderBy(x => x.Number).ToList();
            if (remaining.Count == 0)
            {
                break;
            }

            foreach (var directory in remaining)
            {
                queued.Add(directory.Number);
                queue.Add(directory);
            }
        }
    }

    /// <summary>
    /// Get physical blocks of directory by logical block.
    /// </summary>
    private static IEnumerable<(long Logical, long Physical)> GetBlocks(InodeState directory)
    {
        foreach (var extent in directory.Extents ?? [])
        {
            for (var i = 0L; i < extent.Length; i++)
            {
                yield return (extent.Logical + i, extent.Physical + i);
            }
        }
    }

    private long GetPhysical(InodeState directory, long logical)
    {
        foreach (var extent in directory.Extents ?? [])
        {
            if (logical >= extent.Logical && logical < extent.Logical + extent.Length)
            {
                return extent.Physical + logical - extent.Logical;
            }
        }

        return -1;
    }

    private async Task<byte[]> TryReadBlock(long block, CancellationToken token)
    {
        try
        {
            return await ReadBlock(block, token);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }
    }

    private async Task CheckDirectory(InodeState directory, List<InodeState> queue, HashSet<uint> queued,
        CancellationToken token)
    {
        if ((directory.Flags & ExtInode.FlagInlineData) != 0)
        {
            return;
        }

        var path = GetPath(directory.Number);
        var seed = _volume.HasMetadataCsum
            ? ExtInode.GetInodeSeed(_volume.CsumSeed, directory.Number, directory.Generation)
            : 0;
        await CheckHtree(directory, path, seed, token);

        var hasBlock0 = false;
        foreach (var (logical, physical) in GetBlocks(directory))
        {
            var data = await TryReadBlock(physical, token);
            if (data == null)
            {
                AddIssue("DirectoryBlock", physical, path,
                    $"Directory inode {directory.Number} block {physical} can't be read", canFix: false);
                continue;
            }

            hasBlock0 |= logical == 0;
            if (directory.DxBlocks != null && directory.DxBlocks.Contains(logical))
            {
                CheckDxBlock(directory, path, logical, physical, data, seed);
                continue;
            }

            await CheckLeafBlock(directory, path, logical, physical, data, seed, queue, queued, token);
        }

        if (!hasBlock0)
        {
            AddIssue("DotEntry", directory.Number, path,
                $"Directory inode {directory.Number} doesn't have a first block with '.' and '..' entries",
                canFix: false);
        }
    }

    /// <summary>
    /// Check hashed directory index of directory. Invalid indexes and indexes on file systems without dir_index
    /// feature are cleared by clearing index flag and converting index blocks to empty directory blocks.
    /// </summary>
    private async Task CheckHtree(InodeState directory, string path, uint seed, CancellationToken token)
    {
        if ((directory.Flags & ExtInode.FlagIndex) == 0)
        {
            return;
        }

        string problem;
        HashSet<long> dxBlocks = null;
        if (!SuperBlock.HasCompat(ExtFeatures.CompatDirIndex))
        {
            problem = "has hashed directory index, but file system doesn't have dir_index feature";
        }
        else
        {
            (dxBlocks, problem) = await ReadHtree(directory, token);
        }

        if (problem == null)
        {
            directory.DxBlocks = dxBlocks;
            return;
        }

        AddIssue("HtreeIndex", directory.Number, path,
            $"Directory inode {directory.Number} {problem}, hashed directory index is cleared");
        var inode = await GetInode(directory.Number, token);
        inode.Flags &= ~ExtInode.FlagIndex;
        directory.Flags = inode.Flags;
        MarkInodeDirty(directory.Number, inode);

        if (!_volume.HasMetadataCsum)
        {
            return;
        }

        // convert index root and node blocks to directory blocks with checksum tail
        foreach (var (logical, physical) in GetBlocks(directory))
        {
            var data = await TryReadBlock(physical, token);
            if (data == null || ExtDirectory.HasTail(data, BlockSize))
            {
                continue;
            }

            var offset = -1;
            if (logical == 0)
            {
                var (entries, _) = ExtDirectoryEntries.Parse(data, 0, BlockSize, BlockSize, _hasFileType);
                if (entries.Count == 2 && entries[1].Offset + entries[1].RecordLength == BlockSize)
                {
                    offset = entries[1].Offset;
                }
            }
            else if (BinaryPrimitives.ReadUInt32LittleEndian(data) == 0 &&
                     ExtDirectory.GetRecordLength(data, 0, BlockSize) == BlockSize)
            {
                offset = 0;
            }

            if (offset < 0)
            {
                continue;
            }

            data = (byte[])data.Clone();
            ExtDirectory.SetRecordLength(data, offset, BlockSize, BlockSize - ExtDirectory.TailSize - offset);
            WriteTail(data);
            ExtDirectory.UpdateTailChecksum(data, BlockSize, seed);
            MarkBlockDirty(physical, data);
        }
    }

    /// <summary>
    /// Read hashed directory index root and nodes. Returns logical blocks of root and nodes or a problem, if index
    /// is invalid.
    /// </summary>
    private async Task<(HashSet<long> DxBlocks, string Problem)> ReadHtree(InodeState directory,
        CancellationToken token)
    {
        var blockCount = directory.Extents == null || directory.Extents.Count == 0
            ? 0
            : directory.Extents.Max(x => x.Logical + x.Length);
        var rootPhysical = GetPhysical(directory, 0);
        var root = rootPhysical < 0 ? null : await TryReadBlock(rootPhysical, token);
        if (root == null)
        {
            return (null, "has hashed directory index without a root block");
        }

        var infoLength = root[DxRootInfoOffset + 5];
        var levels = root[DxRootInfoOffset + 6];
        var maxLevels = SuperBlock.HasIncompat(ExtFeatures.IncompatLargeDir) ? 3 : 2;
        if (BinaryPrimitives.ReadUInt32LittleEndian(root.AsSpan(DxRootInfoOffset)) != 0 || infoLength != 8 ||
            levels >= maxLevels || root[DxRootInfoOffset + 4] > 6)
        {
            return (null, "has invalid hashed directory index root");
        }

        var dxBlocks = new HashSet<long> { 0 };
        var current = new List<long> { 0 };
        for (var level = 0; level <= levels; level++)
        {
            var next = new List<long>();
            foreach (var logical in current)
            {
                var isRoot = level == 0;
                var data = isRoot ? root : await TryReadBlock(GetPhysical(directory, logical), token);
                if (data == null)
                {
                    return (null, $"has hashed directory index node at logical block {logical}, which can't be read");
                }

                if (!isRoot && (BinaryPrimitives.ReadUInt32LittleEndian(data) != 0 ||
                                ExtDirectory.GetRecordLength(data, 0, BlockSize) != BlockSize))
                {
                    return (null, $"has invalid hashed directory index node at logical block {logical}");
                }

                var countLimit = ExtDirectory.GetDxCountLimit(data, isRoot, BlockSize, _volume.HasMetadataCsum);
                if (countLimit == null)
                {
                    return (null, $"has invalid hashed directory index count or limit at logical block {logical}");
                }

                var (countOffset, limit, count) = countLimit.Value;
                var expectedLimit = (BlockSize - countOffset - (_volume.HasMetadataCsum ? DxTailSize : 0)) /
                                    DxEntrySize;
                if (limit != expectedLimit)
                {
                    return (null, $"has invalid hashed directory index limit at logical block {logical}");
                }

                foreach (var child in ExtDirectory.GetDxChildBlocks(data, countOffset, count))
                {
                    if (child == 0 || child >= blockCount || dxBlocks.Contains(child) ||
                        GetPhysical(directory, child) < 0)
                    {
                        return (null, $"has hashed directory index pointing to invalid logical block {child}");
                    }

                    if (level < levels)
                    {
                        dxBlocks.Add(child);
                        next.Add(child);
                    }
                }
            }

            current = next;
        }

        return (dxBlocks, null);
    }

    private void WriteTail(byte[] data)
    {
        var offset = BlockSize - ExtDirectory.TailSize;
        Array.Clear(data, offset, ExtDirectory.TailSize);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset + 4), ExtDirectory.TailSize);
        data[offset + 7] = 0xde;
    }

    /// <summary>
    /// Update checksum of directory block, which is checksum tail of leaf blocks or dx tail of hashed directory
    /// index blocks.
    /// </summary>
    private void UpdateDirectoryChecksum(InodeState directory, long logical, byte[] data)
    {
        if (!_volume.HasMetadataCsum)
        {
            return;
        }

        var seed = ExtInode.GetInodeSeed(_volume.CsumSeed, directory.Number, directory.Generation);
        if (directory.DxBlocks != null && directory.DxBlocks.Contains(logical))
        {
            var countLimit = ExtDirectory.GetDxCountLimit(data, logical == 0, BlockSize, true);
            if (countLimit != null)
            {
                var (countOffset, limit, count) = countLimit.Value;
                ExtDirectory.UpdateDxChecksum(data, countOffset, limit, count, seed);
            }

            return;
        }

        if (ExtDirectory.HasTail(data, BlockSize))
        {
            ExtDirectory.UpdateTailChecksum(data, BlockSize, seed);
        }
    }

    private void CheckDxBlock(InodeState directory, string path, long logical, long physical, byte[] data,
        uint seed)
    {
        var changed = false;
        data = (byte[])data.Clone();
        if (logical == 0)
        {
            var (entries, _) = ExtDirectoryEntries.Parse(data, 0, BlockSize, BlockSize, _hasFileType);
            changed |= CheckDotEntries(directory, path, physical, data, entries);
        }

        if (_volume.HasMetadataCsum)
        {
            var countLimit = ExtDirectory.GetDxCountLimit(data, logical == 0, BlockSize, true);
            if (countLimit != null)
            {
                var (countOffset, limit, count) = countLimit.Value;
                var stored = BinaryPrimitives.ReadUInt32LittleEndian(
                    data.AsSpan(countOffset + limit * DxEntrySize + 4));
                if (stored != ExtDirectory.CalculateDxChecksum(data, countOffset, limit, count, seed))
                {
                    AddIssue("DirectoryChecksum", physical, path,
                        $"Directory inode {directory.Number} index block {physical} has invalid checksum");
                    changed = true;
                }
            }
        }

        if (changed)
        {
            UpdateDirectoryChecksum(directory, logical, data);
            MarkBlockDirty(physical, data);
        }
    }

    /// <summary>
    /// Check '.' and '..' entries, which must be first and second entry in first block of directory. Returns true,
    /// if block was changed.
    /// </summary>
    private bool CheckDotEntries(InodeState directory, string path, long physical, byte[] data,
        List<ExtDirectoryEntry> entries)
    {
        var changed = false;
        if (entries.Count == 0 || !ExtDirectoryEntries.IsDot(data, entries[0]))
        {
            AddIssue("DotEntry", directory.Number, path, $"Directory inode {directory.Number} is missing '.' entry",
                canFix: false);
        }
        else
        {
            if (entries[0].Inode != directory.Number)
            {
                AddIssue("DotEntry", directory.Number, path,
                    $"Directory inode {directory.Number} has '.' entry pointing to inode {entries[0].Inode}");
                ExtDirectoryEntries.SetInode(data, entries[0].Offset, directory.Number);
                changed = true;
            }

            changed |= CheckDotFileType(directory, path, data, entries[0]);
        }

        if (entries.Count < 2 || !ExtDirectoryEntries.IsDotDot(data, entries[1]))
        {
            AddIssue("DotDotEntry", directory.Number, path,
                $"Directory inode {directory.Number} is missing '..' entry", canFix: false);
            return changed;
        }

        directory.DotDot = entries[1].Inode;
        directory.DotDotPhysical = physical;
        directory.DotDotOffset = entries[1].Offset;
        changed |= CheckDotFileType(directory, path, data, entries[1]);
        return changed;
    }

    private bool CheckDotFileType(InodeState directory, string path, byte[] data, ExtDirectoryEntry entry)
    {
        if (!_hasFileType || entry.FileType == ExtDirectoryEntries.FileTypeDirectory)
        {
            return false;
        }

        AddIssue("FileType", directory.Number, path,
            $"Directory inode {directory.Number} has '{ExtDirectoryEntries.GetName(data, entry)}' entry with file type {entry.FileType}, should be {ExtDirectoryEntries.FileTypeDirectory}");
        data[entry.Offset + 7] = ExtDirectoryEntries.FileTypeDirectory;
        return true;
    }

    private async Task CheckLeafBlock(InodeState directory, string path, long logical, long physical, byte[] data,
        uint seed, List<InodeState> queue, HashSet<uint> queued, CancellationToken token)
    {
        data = (byte[])data.Clone();
        var changed = false;
        var limit = BlockSize;
        var hasTail = false;
        if (_volume.HasMetadataCsum)
        {
            if (ExtDirectory.HasTail(data, BlockSize))
            {
                limit = BlockSize - ExtDirectory.TailSize;
                hasTail = true;
                if (!ExtDirectory.IsTailChecksumValid(data, BlockSize, seed))
                {
                    AddIssue("DirectoryChecksum", physical, path,
                        $"Directory inode {directory.Number} block {physical} has invalid checksum");
                    changed = true;
                }
            }
        }

        var (entries, invalidOffset) = ExtDirectoryEntries.Parse(data, 0, limit, BlockSize, _hasFileType);
        if (invalidOffset >= 0)
        {
            AddIssue("DirectoryEntry", physical, path,
                $"Directory inode {directory.Number} block {physical} has invalid directory entry at offset {invalidOffset}, remaining entries in block are removed");
            ExtDirectoryEntries.Truncate(data, BlockSize, entries.Count > 0 ? entries[^1].Offset : -1,
                invalidOffset, limit);
            (entries, _) = ExtDirectoryEntries.Parse(data, 0, limit, BlockSize, _hasFileType);
            changed = true;
        }

        if (_volume.HasMetadataCsum && !hasTail)
        {
            var last = entries.Count > 0 ? entries[^1] : default;
            var minLength = last.Inode == 0 ? ExtDirectoryEntries.HeaderSize
                : ExtDirectoryEntries.GetMinRecordLength(last.NameLength);
            if (entries.Count > 0 && last.RecordLength - ExtDirectory.TailSize >= minLength)
            {
                AddIssue("DirectoryTail", physical, path,
                    $"Directory inode {directory.Number} block {physical} is missing checksum tail");
                ExtDirectory.SetRecordLength(data, last.Offset, BlockSize,
                    last.RecordLength - ExtDirectory.TailSize);
                WriteTail(data);
                limit = BlockSize - ExtDirectory.TailSize;
                (entries, _) = ExtDirectoryEntries.Parse(data, 0, limit, BlockSize, _hasFileType);
                changed = true;
            }
            else
            {
                AddIssue("DirectoryTail", physical, path,
                    $"Directory inode {directory.Number} block {physical} is missing checksum tail and has no room for it",
                    canFix: false);
            }
        }

        var start = 0;
        if (logical == 0)
        {
            changed |= CheckDotEntries(directory, path, physical, data, entries);
            start = Math.Min(entries.Count, (entries.Count > 0 && ExtDirectoryEntries.IsDot(data, entries[0]) ? 1 : 0) +
                                            (entries.Count > 1 && ExtDirectoryEntries.IsDotDot(data, entries[1])
                                                ? 1
                                                : 0));
        }

        var encrypted = (directory.Flags & FlagEncrypt) != 0;
        var lastKept = start > 0 ? entries[start - 1].Offset : -1;
        for (var i = start; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Inode == 0)
            {
                lastKept = entry.Offset;
                continue;
            }

            var name = ExtDirectoryEntries.GetName(data, entry);
            var entryPath = CombinePath(path, name);
            var (target, problem) = await GetEntryTarget(directory, data, entry, token);
            if (problem != null)
            {
                AddIssue(problem.Value.Type, entry.Inode, entryPath,
                    $"Directory inode {directory.Number} entry '{name}' {problem.Value.Message}, entry is removed");
                ExtDirectoryEntries.Remove(data, BlockSize, lastKept, entry.Offset);
                if (lastKept < 0)
                {
                    lastKept = entry.Offset;
                }

                changed = true;
                continue;
            }

            lastKept = entry.Offset;

            if (!encrypted && ExtDirectoryEntries.GetNameBytes(data, entry).IndexOfAny((byte)'/', (byte)0) >= 0)
            {
                AddIssue("IllegalName", entry.Inode, entryPath,
                    $"Directory inode {directory.Number} entry has illegal characters in name, which are replaced with '.'");
                var nameBytes = data.AsSpan(entry.Offset + ExtDirectoryEntries.HeaderSize, entry.NameLength);
                nameBytes.Replace((byte)'/', (byte)'.');
                nameBytes.Replace((byte)0, (byte)'.');
                name = ExtDirectoryEntries.GetName(data, entry);
                changed = true;
            }

            var fileType = ExtDirectoryEntries.GetFileType(target.Mode);
            if (_hasFileType && entry.FileType != fileType)
            {
                AddIssue("FileType", entry.Inode, entryPath,
                    $"Directory inode {directory.Number} entry '{name}' has file type {entry.FileType}, should be {fileType}");
                data[entry.Offset + 7] = fileType;
                changed = true;
            }

            if (!target.IsDirectory)
            {
                target.References++;
                continue;
            }

            target.DirectoryReferences.Add(new DirectoryReference(directory.Number, logical, physical, entry.Offset,
                name));
            if (target.Parent == 0)
            {
                target.Parent = directory.Number;
                target.Name = name;
            }

            if (directory.Number == RootInode && ExtDirectoryEntries.GetNameBytes(data, entry)
                    .SequenceEqual(LostAndFoundName))
            {
                _lostAndFound = target.Number;
            }

            if (queued.Add(target.Number))
            {
                queue.Add(target);
            }
        }

        if (changed)
        {
            if (_volume.HasMetadataCsum && ExtDirectory.HasTail(data, BlockSize))
            {
                ExtDirectory.UpdateTailChecksum(data, BlockSize, seed);
            }

            MarkBlockDirty(physical, data);
        }
    }

    /// <summary>
    /// Get inode in use, which directory entry points to. Returns problem, if directory entry is invalid.
    /// </summary>
    private async Task<(InodeState Target, (string Type, string Message)? Problem)> GetEntryTarget(
        InodeState directory, byte[] data, ExtDirectoryEntry entry, CancellationToken token)
    {
        if (entry.NameLength == 0)
        {
            return (null, ("DirectoryEntry", "has empty name"));
        }

        if (ExtDirectoryEntries.IsDot(data, entry) || ExtDirectoryEntries.IsDotDot(data, entry))
        {
            return (null, ("DirectoryEntry", "is a duplicate '.' or '..' entry"));
        }

        if (entry.Inode > SuperBlock.InodesCount)
        {
            return (null, ("InvalidInode", $"points to invalid inode {entry.Inode}"));
        }

        if (entry.Inode == RootInode)
        {
            return (null, ("ReservedInode", "is a link to root directory"));
        }

        if (entry.Inode < SuperBlock.FirstInode)
        {
            return (null, ("ReservedInode", $"points to reserved inode {entry.Inode}"));
        }

        var target = await GetInodeInUse(entry.Inode, token);
        if (target == null)
        {
            return (null, ("UnusedInode", $"points to unused inode {entry.Inode}"));
        }

        if (target.IsSystem)
        {
            return (null, ("ReservedInode", $"points to file system inode {entry.Inode}"));
        }

        return target.Number == directory.Number
            ? (null, ("DirectoryHardLink", "is a link to directory itself"))
            : (target, null);
    }

    /// <summary>
    /// Remove directory entry referencing child at offset in directory block.
    /// </summary>
    private async Task RemoveEntry(DirectoryReference reference, uint child, CancellationToken token)
    {
        if (!_inodes.TryGetValue(reference.Parent, out var parent))
        {
            return;
        }

        var data = await TryReadBlock(reference.Physical, token);
        if (data == null)
        {
            return;
        }

        data = (byte[])data.Clone();
        var limit = _volume.HasMetadataCsum && ExtDirectory.HasTail(data, BlockSize)
            ? BlockSize - ExtDirectory.TailSize
            : BlockSize;
        var (entries, _) = ExtDirectoryEntries.Parse(data, 0, limit, BlockSize, _hasFileType);
        var entry = entries.FirstOrDefault(x => x.Offset == reference.Offset && x.Inode == child);
        if (entry.Inode == 0)
        {
            return;
        }

        ExtDirectoryEntries.Remove(data, BlockSize, entry.PreviousOffset, entry.Offset);
        UpdateDirectoryChecksum(parent, reference.Logical, data);
        MarkBlockDirty(reference.Physical, data);
    }
}

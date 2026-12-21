using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Check directory links, connectivity, link counts and extended attribute block reference counts.
/// </summary>
public partial class ExtDoctor
{
    /// <summary>
    /// Remove directory entries making a directory referenced by more than one directory. Entry in directory,
    /// which '..' entry points to, is kept.
    /// </summary>
    private async Task CheckDirectoryLinks(CancellationToken token)
    {
        foreach (var directory in _inodes.Values.Where(x => x.IsDirectory && x.DirectoryReferences.Count > 1)
                     .OrderBy(x => x.Number).ToList())
        {
            var keep = directory.DirectoryReferences.FirstOrDefault(x => x.Parent == directory.DotDot) ??
                       directory.DirectoryReferences[0];
            foreach (var reference in directory.DirectoryReferences.Where(x => x != keep))
            {
                AddIssue("DirectoryHardLink", directory.Number,
                    CombinePath(GetPath(reference.Parent), reference.Name),
                    $"Directory inode {reference.Parent} entry '{reference.Name}' is a link to directory inode {directory.Number}, which is already in another directory, entry is removed");
                await RemoveEntry(reference, directory.Number, token);
            }

            directory.DirectoryReferences.Clear();
            directory.DirectoryReferences.Add(keep);
            directory.Parent = keep.Parent;
            directory.Name = keep.Name;
        }
    }

    private async Task CheckConnectivity(InodeState root, CancellationToken token)
    {
        var children = new Dictionary<uint, List<uint>>();
        foreach (var directory in _inodes.Values.Where(x => x.IsDirectory && x.Number != RootInode))
        {
            if (directory.Parent == 0)
            {
                continue;
            }

            if (!children.TryGetValue(directory.Parent, out var list))
            {
                list = [];
                children[directory.Parent] = list;
            }

            list.Add(directory.Number);
        }

        var reached = new HashSet<uint>();
        MarkReached(root.Number, children, reached);

        foreach (var directory in _inodes.Values.Where(x => x.IsDirectory).OrderBy(x => x.Number).ToList())
        {
            if (reached.Contains(directory.Number))
            {
                continue;
            }

            // find top of unconnected directory tree or loop
            var top = directory;
            var chain = new HashSet<uint> { top.Number };
            while (top.Parent != 0 && _inodes.TryGetValue(top.Parent, out var parent) && parent.IsDirectory &&
                   !reached.Contains(parent.Number) && chain.Add(parent.Number))
            {
                top = parent;
            }

            var path = GetPath(top.Number);
            if (top.Parent != 0 && children.TryGetValue(top.Parent, out var siblings))
            {
                siblings.Remove(top.Number);
            }

            foreach (var reference in top.DirectoryReferences)
            {
                await RemoveEntry(reference, top.Number, token);
            }

            top.DirectoryReferences.Clear();
            var connected = await ConnectToLostAndFound(top, token);
            AddIssue("UnconnectedDirectory", top.Number, path,
                $"Directory inode {top.Number} isn't connected to root directory and is moved to lost+found",
                canFix: connected);
            if (connected)
            {
                top.Parent = _lostAndFound;
                if (!children.TryGetValue(_lostAndFound, out var list))
                {
                    list = [];
                    children[_lostAndFound] = list;
                }

                list.Add(top.Number);
            }
            else
            {
                top.Parent = 0;
            }

            MarkReached(top.Number, children, reached);
        }
    }

    private static void MarkReached(uint start, Dictionary<uint, List<uint>> children, HashSet<uint> reached)
    {
        var stack = new Stack<uint>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!reached.Add(current) || !children.TryGetValue(current, out var list))
            {
                continue;
            }

            foreach (var child in list)
            {
                stack.Push(child);
            }
        }
    }

    /// <summary>
    /// Add entry named with inode number to lost+found directory for inode. Returns false, if lost+found doesn't
    /// exist, is indexed or doesn't have room for entry.
    /// </summary>
    private async Task<bool> ConnectToLostAndFound(InodeState state, CancellationToken token)
    {
        if (_lostAndFound == 0 || !_inodes.TryGetValue(_lostAndFound, out var lostAndFound) ||
            lostAndFound.DxBlocks != null || (lostAndFound.Flags & ExtInode.FlagInlineData) != 0)
        {
            if (_lostAndFound == 0)
            {
                AddIssue("LostAndFound", 0, "/lost+found", "Directory lost+found doesn't exist", canFix: false);
            }

            return false;
        }

        var name = Encoding.ASCII.GetBytes($"#{state.Number}");
        foreach (var (logical, physical) in GetBlocks(lostAndFound))
        {
            var data = await TryReadBlock(physical, token);
            if (data == null)
            {
                continue;
            }

            data = (byte[])data.Clone();
            var limit = _volume.HasMetadataCsum && ExtDirectory.HasTail(data, BlockSize)
                ? BlockSize - ExtDirectory.TailSize
                : BlockSize;
            var start = 0;
            if (logical == 0)
            {
                var (entries, _) = ExtDirectoryEntries.Parse(data, 0, limit, BlockSize, _hasFileType);
                if (entries.Count < 2)
                {
                    continue;
                }

                // keep '.' and '..' entries as first entries
                if (!ExtDirectoryEntries.Add(data, entries[1].Offset, limit, BlockSize, _hasFileType, state.Number,
                        name, ExtDirectoryEntries.GetFileType(state.Mode)))
                {
                    continue;
                }
            }
            else if (!ExtDirectoryEntries.Add(data, start, limit, BlockSize, _hasFileType, state.Number, name,
                         ExtDirectoryEntries.GetFileType(state.Mode)))
            {
                continue;
            }

            UpdateDirectoryChecksum(lostAndFound, logical, data);
            MarkBlockDirty(physical, data);
            state.DirectoryReferences.Add(new DirectoryReference(_lostAndFound, logical, physical, -1,
                $"#{state.Number}"));
            state.Name = $"#{state.Number}";
            return true;
        }

        AddIssue("LostAndFound", _lostAndFound, "/lost+found",
            $"Directory lost+found doesn't have room for inode {state.Number}", canFix: false);
        return false;
    }

    private async Task CheckDotDot(CancellationToken token)
    {
        foreach (var directory in _inodes.Values.Where(x => x.IsDirectory).OrderBy(x => x.Number))
        {
            var expected = directory.Number == RootInode ? RootInode : directory.Parent;
            if (expected == 0 || directory.DotDot == expected || directory.DotDotOffset < 0)
            {
                continue;
            }

            AddIssue("DotDotEntry", directory.Number, GetPath(directory.Number),
                $"Directory inode {directory.Number} has '..' entry pointing to inode {directory.DotDot}, should be {expected}");
            var data = await TryReadBlock(directory.DotDotPhysical, token);
            if (data == null)
            {
                continue;
            }

            data = (byte[])data.Clone();
            ExtDirectoryEntries.SetInode(data, directory.DotDotOffset, expected);
            UpdateDirectoryChecksum(directory, 0, data);
            MarkBlockDirty(directory.DotDotPhysical, data);
            directory.DotDot = expected;
        }
    }

    private async Task CheckLinkCounts(CancellationToken token)
    {
        foreach (var directory in _inodes.Values.Where(x => x.IsDirectory && x.Number != RootInode))
        {
            if (directory.Parent != 0 && _inodes.TryGetValue(directory.Parent, out var parent))
            {
                parent.SubDirectories++;
            }
        }

        foreach (var state in _inodes.Values.OrderBy(x => x.Number).ToList())
        {
            token.ThrowIfCancellationRequested();
            if (state.IsSystem && state.Number != RootInode)
            {
                continue;
            }

            int expected;
            if (state.IsDirectory)
            {
                expected = 2 + state.SubDirectories;
            }
            else
            {
                if (state.References == 0)
                {
                    if (!state.HasData)
                    {
                        AddIssue("UnattachedInode", state.Number, null,
                            $"Inode {state.Number} isn't in any directory and is empty, inode is cleared");
                        await ClearInode(state, token);
                        continue;
                    }

                    var connected = await ConnectToLostAndFound(state, token);
                    AddIssue("UnattachedInode", state.Number, null,
                        $"Inode {state.Number} isn't in any directory and is moved to lost+found",
                        canFix: connected);
                    if (!connected)
                    {
                        continue;
                    }

                    state.References = 1;
                }

                expected = state.References;
            }

            var stored = state.IsDirectory && expected >= LinkMax &&
                         SuperBlock.HasRoCompat(ExtFeatures.RoCompatDirNlink)
                ? 1
                : Math.Min(expected, ushort.MaxValue);
            if (state.LinksCount == stored)
            {
                continue;
            }

            AddIssue("LinkCount", state.Number, state.IsDirectory ? GetPath(state.Number) : null,
                $"Inode {state.Number} has link count {state.LinksCount}, should be {stored}");
            var inode = await GetInode(state.Number, token);
            inode.LinksCount = (ushort)stored;
            state.LinksCount = (ushort)stored;
            MarkInodeDirty(state.Number, inode);
        }
    }

    private async Task CheckXattrRefCounts(CancellationToken token)
    {
        foreach (var (block, xattr) in _xattrBlocks.Where(x => x.Value.Valid).OrderBy(x => x.Key))
        {
            if (xattr.References == 0 || xattr.References == xattr.RefCount)
            {
                continue;
            }

            AddIssue("XattrRefCount", block, null,
                $"Extended attribute block {block} has reference count {xattr.RefCount}, should be {xattr.References}");
            var data = (byte[])(await ReadBlock(block, token)).Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)xattr.References);
            if (_volume.HasMetadataCsum)
            {
                ExtFileSystemState.UpdateXattrChecksum(_volume, data, block);
            }

            MarkBlockDirty(block, data);
        }
    }
}

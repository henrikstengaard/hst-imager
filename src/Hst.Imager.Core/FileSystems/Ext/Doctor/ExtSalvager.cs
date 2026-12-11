using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems;
using Hst.Amiga.FileSystems.Salvage;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Salvages directories and files from ext2, ext3 and ext4 file systems to a salvage target. File system is never
/// written to. Backup superblock and group descriptors are used, if primary superblock or group descriptors are
/// damaged. Directory blocks and entries are read leniently and checksums are ignored. Files with invalid extents
/// or block pointers are salvaged partially. Inodes in use, which are not in any directory, can be salvaged to a
/// lost directory. Symbolic links, devices, fifos and sockets are skipped.
/// </summary>
public class ExtSalvager
{
    /// <summary>
    /// Max directory depth to prevent endless recursion in damaged file systems.
    /// </summary>
    private const int MaxDepth = 256;

    private const uint RootInode = 2;
    private const int ChunkBlocks = 256;
    private const uint IbodyXattrMagic = 0xea020000;
    private const byte XattrIndexSystem = 7;
    private const int InlineDataSize = 60;

    private readonly ExtDoctorVolume _doctorVolume;
    private readonly ExtVolume _volume;
    private readonly ISalvageTarget _target;
    private readonly SalvageOptions _options;
    private readonly SalvageResult _result = new();
    private readonly ExtInodeBlockReader _reader;
    private readonly HashSet<uint> _invalidGroups;
    private readonly HashSet<uint> _systemInodes = [];
    private readonly HashSet<uint> _salvaged = [];
    private readonly bool _hasFileType;
    private bool _lostDirectoryCreated;

    private ExtSalvager(ExtDoctorVolume volume, ISalvageTarget target, SalvageOptions options)
    {
        _doctorVolume = volume;
        _volume = volume.Volume;
        _target = target;
        _options = options ?? new SalvageOptions();
        _reader = new ExtInodeBlockReader(_volume, (block, token) => _volume.ReadBlock(block, token));
        _invalidGroups = volume.InvalidDescriptorGroups.ToHashSet();
        _hasFileType = _volume.SuperBlock.HasIncompat(ExtFeatures.IncompatFileType);

        var superBlock = _volume.SuperBlock;
        if (superBlock.HasCompat(ExtFeatures.CompatHasJournal))
        {
            _systemInodes.Add(superBlock.JournalInode);
        }

        _systemInodes.Add(superBlock.UserQuotaInode);
        _systemInodes.Add(superBlock.GroupQuotaInode);
        _systemInodes.Add(superBlock.ProjectQuotaInode);
        if (superBlock.HasCompat(ExtFeatures.CompatOrphanFile))
        {
            _systemInodes.Add(superBlock.OrphanFileInode);
        }

        _systemInodes.Remove(0);
    }

    private int BlockSize => _volume.BlockSize;

    /// <summary>
    /// Salvage directories and files from ext file system at offset in stream to target. Size of partition is
    /// used to find backup superblocks.
    /// </summary>
    public static async Task<SalvageResult> Salvage(Stream stream, long offset, long size, ISalvageTarget target,
        SalvageOptions options, CancellationToken token)
    {
        var volumeResult = await ExtDoctorVolume.Open(stream, offset, size, token);
        if (volumeResult.IsFaulted)
        {
            var result = new SalvageResult { Errors = 1 };
            result.Messages.Add(volumeResult.Error.Message);
            return result;
        }

        var unsupported = ExtDoctorVolume.GetUnsupportedFeatures(volumeResult.Value.SuperBlock, true);
        if (unsupported != null)
        {
            var result = new SalvageResult { Errors = 1 };
            result.Messages.Add(unsupported);
            return result;
        }

        var salvager = new ExtSalvager(volumeResult.Value, target, options);
        await salvager.Salvage(token);
        return salvager._result;
    }

    private async Task Salvage(CancellationToken token)
    {
        if (_doctorVolume.BackupSuperBlockGroup.HasValue)
        {
            _result.Messages.Add(
                $"{_doctorVolume.PrimarySuperBlockError}, backup superblock in group {_doctorVolume.BackupSuperBlockGroup} is used");
        }

        if (_invalidGroups.Count > 0)
        {
            _result.Messages.Add(
                $"Group descriptors of groups {string.Join(", ", _invalidGroups.Take(10))} are invalid, inodes in these groups can't be salvaged");
        }

        if (_volume.SuperBlock.HasIncompat(ExtFeatures.IncompatRecover))
        {
            _result.Messages.Add(
                "File system journal needs recovery, recent changes in journal aren't salvaged");
        }

        var root = await TryReadInode(RootInode, token);
        if (root is { IsDirectory: true })
        {
            _result.RootBlockFound = true;
            _salvaged.Add(RootInode);
            await SalvageDirectory(RootInode, root, [], 0, token);
        }
        else
        {
            _result.Errors++;
            _result.Messages.Add("Root directory inode 2 is invalid");
        }

        if (_options.SalvageOrphans)
        {
            await SalvageLost(token);
        }

        await _target.Flush(token);
    }

    private async Task<ExtInode> TryReadInode(uint inodeNumber, CancellationToken token)
    {
        if (inodeNumber == 0 || inodeNumber > _volume.SuperBlock.InodesCount ||
            _invalidGroups.Contains((inodeNumber - 1) / _volume.InodesPerGroup))
        {
            return null;
        }

        try
        {
            return await _volume.ReadInode(inodeNumber, token);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }
    }

    private static string FormatPath(IEnumerable<string> path) => string.Join("/", path);

    /// <summary>
    /// Read directory entries of directory except '.' and '..' entries. Invalid entries end reading block.
    /// </summary>
    private async Task<List<(uint Inode, string Name)>> ReadEntries(uint inodeNumber, ExtInode inode,
        IReadOnlyList<string> path, CancellationToken token)
    {
        var entries = new List<(uint Inode, string Name)>();
        if (inode.HasFlag(ExtInode.FlagInlineData))
        {
            var data = inode.Block.ToArray();
            AddEntries(entries, data, 4, InlineDataSize, InlineDataSize);
            var value = GetInlineDataValue(inode);
            if (value is { Length: > 0 })
            {
                AddEntries(entries, value, 0, value.Length, value.Length);
            }

            return entries;
        }

        var list = await _reader.Read(inodeNumber, new ExtInode((byte[])inode.Data.Clone()), token);
        if (list.Problems.Count > 0)
        {
            _result.Messages.Add(
                $"Directory '{FormatPath(path)}' has invalid extents or block pointers, directory entries might be missing");
        }

        foreach (var extent in list.Extents)
        {
            for (var i = 0L; i < extent.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                byte[] data;
                try
                {
                    data = await _volume.ReadBlock(extent.Physical + i, token);
                }
                catch (Exception e) when (e is IOException or EndOfStreamException)
                {
                    _result.Errors++;
                    _result.Messages.Add(
                        $"Directory '{FormatPath(path)}' block {extent.Physical + i} can't be read: {e.Message}");
                    continue;
                }

                var limit = _volume.HasMetadataCsum && ExtDirectory.HasTail(data, BlockSize)
                    ? BlockSize - ExtDirectory.TailSize
                    : BlockSize;
                AddEntries(entries, data, 0, limit, BlockSize);
            }
        }

        return entries;
    }

    private void AddEntries(List<(uint Inode, string Name)> entries, byte[] data, int start, int limit,
        int blockSize)
    {
        var (parsed, _) = ExtDirectoryEntries.Parse(data, start, limit, blockSize, _hasFileType);
        foreach (var entry in parsed)
        {
            if (entry.Inode == 0 || entry.NameLength == 0 || entry.Inode > _volume.SuperBlock.InodesCount ||
                ExtDirectoryEntries.IsDot(data, entry) || ExtDirectoryEntries.IsDotDot(data, entry))
            {
                continue;
            }

            entries.Add((entry.Inode, ExtDirectoryEntries.GetName(data, entry)));
        }
    }

    /// <summary>
    /// Get value of system.data extended attribute in inode body with inline data after first 60 bytes stored in
    /// i_block. Returns null, if inode doesn't have it.
    /// </summary>
    private byte[] GetInlineDataValue(ExtInode inode)
    {
        var data = inode.Data;
        var start = 128 + inode.ExtraIsize;
        if (data.Length <= 128 || start + 4 > data.Length ||
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start)) != IbodyXattrMagic)
        {
            return null;
        }

        var first = start + 4;
        var offset = first;
        while (offset + 16 <= data.Length && BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)) != 0)
        {
            var nameLength = data[offset];
            var nameIndex = data[offset + 1];
            var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 2));
            var valueInode = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
            var valueSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 8));
            if (offset + 16 + nameLength > data.Length)
            {
                return null;
            }

            if (nameIndex == XattrIndexSystem && nameLength == 4 && valueInode == 0 &&
                data.AsSpan(offset + 16, 4).SequenceEqual("data"u8))
            {
                return valueSize >= 0 && first + valueOffset + valueSize <= data.Length
                    ? data.AsSpan(first + valueOffset, valueSize).ToArray()
                    : null;
            }

            offset += (16 + nameLength + 3) & ~3;
        }

        return null;
    }

    private async Task SalvageDirectory(uint inodeNumber, ExtInode inode, IReadOnlyList<string> path, int depth,
        CancellationToken token)
    {
        if (depth > MaxDepth)
        {
            _result.Skipped++;
            _result.Messages.Add($"Directory '{FormatPath(path)}' is nested too deep, skipped");
            return;
        }

        foreach (var (childNumber, name) in await ReadEntries(inodeNumber, inode, path, token))
        {
            token.ThrowIfCancellationRequested();
            var childPath = path.Append(name).ToList();
            var child = await TryReadInode(childNumber, token);
            if (child == null || child.Mode == 0 || !child.HasValidType)
            {
                _result.Skipped++;
                _result.Messages.Add($"Entry '{FormatPath(childPath)}' points to invalid inode {childNumber}, skipped");
                continue;
            }

            if (child.IsDirectory)
            {
                if (!_salvaged.Add(childNumber))
                {
                    _result.Skipped++;
                    _result.Messages.Add(
                        $"Directory '{FormatPath(childPath)}' is already salvaged or is a link to a parent directory, skipped");
                    continue;
                }

                await SalvageSubdirectory(childNumber, child, path, name, depth, token);
                continue;
            }

            if (child.IsRegular)
            {
                _salvaged.Add(childNumber);
                await SalvageFile(path, name, childNumber, child, token);
                continue;
            }

            _salvaged.Add(childNumber);
            _result.Skipped++;
            _result.Messages.Add(child.IsSymlink
                ? $"Entry '{FormatPath(childPath)}' is a symbolic link, skipped"
                : $"Entry '{FormatPath(childPath)}' is a device, fifo or socket, skipped");
        }
    }

    private async Task SalvageSubdirectory(uint inodeNumber, ExtInode inode, IReadOnlyList<string> path,
        string name, int depth, CancellationToken token)
    {
        var directoryPath = path.Append(name).ToList();
        var entry = CreateEntry(name, EntryType.Dir, 0, inode.GetModifiedTime());
        try
        {
            await _target.CreateDirectory(path, entry, token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _result.Errors++;
            _result.Messages.Add($"Directory '{FormatPath(directoryPath)}' can't be created: {e.Message}");
            return;
        }

        _result.Directories++;
        await SalvageDirectory(inodeNumber, inode, directoryPath, depth + 1, token);
        await _target.SetDirectoryMetadata(path, entry, token);
    }

    private async Task SalvageFile(IReadOnlyList<string> path, string name, uint inodeNumber, ExtInode inode,
        CancellationToken token)
    {
        var filePath = FormatPath(path.Append(name));
        var size = inode.Size;
        Stream stream;
        var isPartial = false;
        if (inode.HasFlag(ExtInode.FlagInlineData))
        {
            var data = inode.Block.ToArray().Concat(GetInlineDataValue(inode) ?? []).ToArray();
            if (data.Length < size)
            {
                isPartial = true;
                size = data.Length;
            }

            stream = new MemoryStream(data, 0, (int)Math.Max(0, size));
        }
        else
        {
            var list = await _reader.Read(inodeNumber, new ExtInode((byte[])inode.Data.Clone()), token);
            isPartial = list.RootInvalid || list.Problems.Count > 0;
            stream = new ExtentStream(_volume, list.Extents, size);
        }

        if (isPartial)
        {
            _result.Messages.Add(
                $"File '{filePath}' is partial, data of invalid extents or block pointers is salvaged as zeros");
        }

        await WriteFile(path, CreateEntry(name, EntryType.File, size, inode.GetModifiedTime()), stream, size,
            isPartial, token);
    }

    private async Task WriteFile(IReadOnlyList<string> path, SalvageEntry entry, Stream stream, long size,
        bool isPartial, CancellationToken token)
    {
        try
        {
            await using (stream)
            {
                await _target.WriteFile(path, entry, stream, token);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _result.Errors++;
            _result.Messages.Add($"File '{FormatPath(path.Append(entry.Name))}' can't be salvaged: {e.Message}");
            return;
        }

        _result.Files++;
        _result.Bytes += size;
        if (isPartial)
        {
            _result.PartialFiles++;
        }
    }

    private static SalvageEntry CreateEntry(string name, EntryType type, long size, DateTime date) => new()
    {
        Name = name,
        Type = type,
        Size = size,
        Date = date == default ? new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Local) : date,
        Comment = string.Empty
    };

    /// <summary>
    /// Salvage inodes in use, which are not in any salvaged directory, to lost directory. Lost directories are
    /// salvaged with their directories and files, lost regular files are salvaged as files. Lost directories
    /// and files are named with '#' and inode number like e2fsck names them in lost+found.
    /// </summary>
    private async Task SalvageLost(CancellationToken token)
    {
        var lostDirectories = new List<(uint Inode, ExtInode Data)>();
        var lostFiles = new List<(uint Inode, ExtInode Data)>();
        await FindLost(lostDirectories, lostFiles, token);

        // lost directories referenced by another lost directory are salvaged as part of that directory
        var referenced = new HashSet<uint>();
        foreach (var (inodeNumber, inode) in lostDirectories)
        {
            foreach (var (child, _) in await ReadEntries(inodeNumber, inode, [$"#{inodeNumber}"], token))
            {
                referenced.Add(child);
            }
        }

        var lostPath = new[] { _options.LostDirectoryName };
        foreach (var (inodeNumber, inode) in lostDirectories.Where(x => !referenced.Contains(x.Inode))
                     .Concat(lostDirectories.Where(x => referenced.Contains(x.Inode))))
        {
            token.ThrowIfCancellationRequested();
            if (!_salvaged.Add(inodeNumber))
            {
                continue;
            }

            if (!await CreateLostDirectory(token))
            {
                return;
            }

            _result.OrphanedDirectories++;
            await SalvageSubdirectory(inodeNumber, inode, lostPath, $"#{inodeNumber}", 0, token);
        }

        foreach (var (inodeNumber, inode) in lostFiles)
        {
            token.ThrowIfCancellationRequested();
            if (!_salvaged.Add(inodeNumber))
            {
                continue;
            }

            if (!await CreateLostDirectory(token))
            {
                return;
            }

            await SalvageFile(lostPath, $"#{inodeNumber}", inodeNumber, inode, token);
        }
    }

    /// <summary>
    /// Find directories and regular files in use, which are not salvaged, in initialized parts of inode tables.
    /// </summary>
    private async Task FindLost(List<(uint Inode, ExtInode Data)> lostDirectories,
        List<(uint Inode, ExtInode Data)> lostFiles, CancellationToken token)
    {
        var inodesPerGroup = _volume.InodesPerGroup;
        var inodeSize = _volume.InodeSize;
        var inodesPerBlock = BlockSize / inodeSize;
        var firstInode = _volume.SuperBlock.FirstInode;
        for (var group = 0U; group < _volume.GroupCount; group++)
        {
            if (_invalidGroups.Contains(group))
            {
                continue;
            }

            var descriptor = _doctorVolume.Groups[(int)group];
            long scanned = inodesPerGroup;
            if (_volume.HasGroupDescCsum)
            {
                scanned = descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit)
                    ? 0
                    : inodesPerGroup - Math.Min(descriptor.ItableUnused, inodesPerGroup);
            }

            var tableBlocks = (scanned + inodesPerBlock - 1) / inodesPerBlock;
            for (var blockIndex = 0L; blockIndex < tableBlocks; blockIndex += ChunkBlocks)
            {
                token.ThrowIfCancellationRequested();
                var blocks = Math.Min(ChunkBlocks, tableBlocks - blockIndex);
                byte[] data;
                try
                {
                    data = await _volume.ReadBlocks(descriptor.InodeTable + blockIndex, blocks, token);
                }
                catch (Exception e) when (e is IOException or EndOfStreamException)
                {
                    _result.Errors++;
                    _result.Messages.Add($"Inode table of group {group} can't be read: {e.Message}");
                    continue;
                }

                var firstIndex = (long)group * inodesPerGroup + blockIndex * inodesPerBlock;
                for (var i = 0L; i < blocks * inodesPerBlock && blockIndex * inodesPerBlock + i < scanned; i++)
                {
                    var inodeNumber = (uint)(firstIndex + i + 1);
                    if (inodeNumber < firstInode || _salvaged.Contains(inodeNumber) ||
                        _systemInodes.Contains(inodeNumber))
                    {
                        continue;
                    }

                    var inode = new ExtInode(data.AsSpan((int)(i * inodeSize), inodeSize).ToArray());
                    if (inode.LinksCount == 0 || inode.HasFlag(ExtInode.FlagEaInode))
                    {
                        continue;
                    }

                    if (inode.IsDirectory)
                    {
                        lostDirectories.Add((inodeNumber, inode));
                    }
                    else if (inode.IsRegular)
                    {
                        lostFiles.Add((inodeNumber, inode));
                    }
                }
            }
        }
    }

    private async Task<bool> CreateLostDirectory(CancellationToken token)
    {
        if (_lostDirectoryCreated)
        {
            return true;
        }

        try
        {
            await _target.CreateDirectory([], CreateEntry(_options.LostDirectoryName, EntryType.Dir, 0, DateTime.Now),
                token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _result.Errors++;
            _result.Messages.Add($"Lost directory '{_options.LostDirectoryName}' can't be created: {e.Message}");
            return false;
        }

        _lostDirectoryCreated = true;
        return true;
    }

    /// <summary>
    /// Read only stream reading file data from extents. Holes and uninitialized extents are read as zeros.
    /// </summary>
    private class ExtentStream(ExtVolume volume, List<ExtExtent> extents, long length) : Stream
    {
        private long _position;
        private long _cachedBlock = -1;
        private byte[] _cachedData;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, length);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var blockSize = volume.BlockSize;
            var total = 0;
            while (buffer.Length > 0 && _position < length)
            {
                var logical = _position / blockSize;
                var blockOffset = (int)(_position % blockSize);
                var count = (int)Math.Min(Math.Min(buffer.Length, blockSize - blockOffset), length - _position);
                var physical = FindPhysical(logical);
                if (physical < 0)
                {
                    buffer.Span[..count].Clear();
                }
                else
                {
                    if (physical != _cachedBlock)
                    {
                        _cachedData = await volume.ReadBlock(physical, cancellationToken);
                        _cachedBlock = physical;
                    }

                    _cachedData.AsMemory(blockOffset, count).CopyTo(buffer);
                }

                buffer = buffer[count..];
                _position += count;
                total += count;
            }

            return total;
        }

        /// <summary>
        /// Find physical block of logical block. Returns -1 for holes and uninitialized extents.
        /// </summary>
        private long FindPhysical(long logical)
        {
            var low = 0;
            var high = extents.Count - 1;
            while (low <= high)
            {
                var middle = (low + high) / 2;
                var extent = extents[middle];
                if (logical < extent.Logical)
                {
                    high = middle - 1;
                }
                else if (logical >= extent.Logical + extent.Length)
                {
                    low = middle + 1;
                }
                else
                {
                    return extent.Uninit ? -1 : extent.Physical + logical - extent.Logical;
                }
            }

            return -1;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => length + offset
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

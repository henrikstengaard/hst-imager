using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

public enum ExtDoctorMode
{
    Check,
    Repair
}

/// <summary>
/// Issue found by ext doctor.
/// </summary>
/// <param name="Type">Type of issue, e.g. "LinkCount".</param>
/// <param name="Block">Inode or block issue was found in, 0 if not related to an inode or block.</param>
/// <param name="Path">Path to directory or file, if issue is related to a directory or file.</param>
/// <param name="Message">Message.</param>
/// <param name="Warning">Issue is a warning, not an error.</param>
/// <param name="Fixed">Issue was fixed by repair.</param>
/// <param name="Info">Issue is information, e.g. file system wasn't cleanly unmounted, which doesn't affect result.</param>
public record ExtIssue(string Type, long Block, string Path, string Message, bool Warning, bool Fixed,
    bool Info = false);

public class ExtDoctorStats
{
    public int Directories { get; set; }
    public int Files { get; set; }
    public int Symlinks { get; set; }
    public int BlockSize { get; set; }
    public long Blocks { get; set; }
    public long FreeBlocks { get; set; }
    public long Inodes { get; set; }
    public long FreeInodes { get; set; }
}

public class ExtDoctorResult
{
    public List<ExtIssue> Issues { get; } = [];
    public ExtDoctorStats Stats { get; } = new();

    /// <summary>
    /// File system couldn't be checked, e.g. no valid superblock was found.
    /// </summary>
    public bool Failed { get; set; }

    /// <summary>
    /// Changes were written to file system by repair.
    /// </summary>
    public bool Written { get; set; }
}

/// <summary>
/// Checks and repairs ext2, ext3 and ext4 file systems like e2fsck: superblock and group descriptors with backups,
/// inodes with checksums, extent trees and block maps, extended attribute blocks, block counts and sizes of inodes,
/// directory blocks, directory entries and hashed directory indexes, directory connectivity, link counts, block
/// and inode bitmaps and free counts. Check runs the same repairs in memory without writing anything, so issues
/// found by check and repair are the same. Repair removes invalid extents, block pointers and directory entries,
/// connects unconnected directories and unattached inodes to lost+found, fixes link counts, rebuilds bitmaps and
/// free counts and marks file system clean. Blocks used by more than one inode, missing '.' and '..' entries and
/// invalid extent tree roots are reported, but not repaired. File systems with a journal, which needs recovery,
/// can only be checked.
/// </summary>
public class ExtDoctor
{
    /// <summary>
    /// Max number of issues of same type added. Remaining issues are summarized in one issue.
    /// </summary>
    private const int MaxIssuesPerType = 50;

    private const int ChunkBlocks = 256;
    private const uint BadBlocksInode = 1;
    private const uint RootInode = 2;
    private const uint ResizeInode = 7;
    private const uint FlagEncrypt = 0x800;
    private const int LinkMax = 65000;
    private const uint JournalMagic = 0xc03b3998;
    private const uint XattrMagic = 0xea020000;
    private const uint OrphanBlockMagic = 0x0b10ca04;
    private const int OrphanBlockTailSize = 8;
    private const int DxRootInfoOffset = 24;
    private const int DxEntrySize = 8;
    private const int DxTailSize = 8;
    private static readonly byte[] LostAndFoundName = "lost+found"u8.ToArray();

    private readonly ExtDoctorVolume _doctorVolume;
    private readonly ExtVolume _volume;
    private readonly bool _repair;
    private readonly Action<string> _log;
    private readonly Action<long, long> _progress;
    private readonly ExtDoctorResult _result = new();
    private readonly Dictionary<string, int> _issueCounts = new();
    private readonly ExtInodeBlockReader _reader;
    private readonly Dictionary<long, byte[]> _dirtyBlocks = new();
    private readonly Dictionary<uint, ExtInode> _dirtyInodes = new();
    private readonly Dictionary<uint, InodeState> _inodes = new();
    private readonly Dictionary<long, XattrState> _xattrBlocks = new();
    private readonly HashSet<uint> _lazyChecked = [];
    private readonly HashSet<uint> _systemInodes = [];
    private readonly ExtBitmap _metadata;
    private readonly ExtBitmap _owned;
    private readonly ExtBitmap _diskInodeBitmap;
    private readonly bool[] _inodeBitmapChecksumInvalid;
    private readonly bool[] _inodeBitmapPaddingInvalid;
    private readonly bool _hasFileType;
    private bool _blocksUnknown;
    private bool _hasUnfixedErrors;
    private bool _descriptorsChanged;
    private bool _superBlockChanged;
    private bool _orphansFound;
    private uint _lostAndFound;
    private long _inodesChecked;
    private long _inodesInUse;

    private ExtDoctor(ExtDoctorVolume volume, bool repair, Action<string> log, Action<long, long> progress)
    {
        _doctorVolume = volume;
        _volume = volume.Volume;
        _repair = repair;
        _log = log ?? (_ => { });
        _progress = progress ?? ((_, _) => { });
        _reader = new ExtInodeBlockReader(_volume, ReadBlock);
        _metadata = new ExtBitmap(_volume.BlocksCount);
        _owned = new ExtBitmap(_volume.BlocksCount);
        _diskInodeBitmap = new ExtBitmap((long)_volume.GroupCount * _volume.InodesPerGroup);
        _inodeBitmapChecksumInvalid = new bool[_volume.GroupCount];
        _inodeBitmapPaddingInvalid = new bool[_volume.GroupCount];
        _hasFileType = SuperBlock.HasIncompat(ExtFeatures.IncompatFileType);
    }

    private ExtSuperBlock SuperBlock => _volume.SuperBlock;

    private int BlockSize => _volume.BlockSize;

    private IReadOnlyList<ExtGroupDescriptor> Groups => _volume.Groups;

    /// <summary>
    /// Reference to a directory from an entry in another directory.
    /// </summary>
    private record DirectoryReference(uint Parent, long Logical, long Physical, int Offset, string Name);

    /// <summary>
    /// Inode in use with blocks claimed by it and directory structure found.
    /// </summary>
    private class InodeState(uint number, ExtInode inode)
    {
        public uint Number { get; } = number;
        public ushort Mode { get; } = inode.Mode;
        public uint Flags { get; set; } = inode.Flags;
        public uint Generation { get; } = inode.Generation;
        public ushort LinksCount { get; set; } = inode.LinksCount;
        public long Size { get; set; } = inode.Size;
        public bool IsDirectory => (Mode & ExtInode.TypeMask) == ExtInode.TypeDirectory;
        public bool IsRegular => (Mode & ExtInode.TypeMask) == ExtInode.TypeRegular;
        public bool IsSymlink => (Mode & ExtInode.TypeMask) == ExtInode.TypeSymlink;
        public bool IsSystem { get; init; }
        public List<(long Start, long Count)> Claimed { get; } = [];
        public List<ExtExtent> Extents { get; set; }
        public long XattrBlock { get; set; }
        public int References { get; set; }
        public uint Parent { get; set; }
        public string Name { get; set; }
        public uint DotDot { get; set; }
        public long DotDotPhysical { get; set; } = -1;
        public int DotDotOffset { get; set; } = -1;
        public int SubDirectories { get; set; }
        public HashSet<long> DxBlocks { get; set; }
        public List<DirectoryReference> DirectoryReferences { get; } = [];
        public bool HasData => Claimed.Count > 0 || Size > 0;
    }

    private class XattrState
    {
        public bool Valid { get; init; }
        public int References { get; set; }
        public uint RefCount { get; init; }
    }

    /// <summary>
    /// Check or repair ext file system at offset in stream. Size of partition is used to find backup superblocks.
    /// </summary>
    public static async Task<ExtDoctorResult> Run(Stream stream, long offset, long size, ExtDoctorMode mode,
        Action<string> log, Action<long, long> progress, CancellationToken token)
    {
        var volumeResult = await ExtDoctorVolume.Open(stream, offset, size, token);
        if (volumeResult.IsFaulted)
        {
            return CreateFailed("SuperBlock", volumeResult.Error.Message);
        }

        var volume = volumeResult.Value;
        var unsupported = ExtDoctorVolume.GetUnsupportedFeatures(volume.SuperBlock, false);
        if (unsupported != null)
        {
            return CreateFailed("Features", $"{unsupported}, only salvaging is supported");
        }

        if (volume.IsLargerThanPartition)
        {
            return CreateFailed("Size",
                $"Ext file system size {volume.Volume.BlocksCount * volume.Volume.BlockSize} bytes is larger than partition size {volume.Size} bytes. Either superblock or partition table is damaged");
        }

        if (volume.InvalidDescriptorGroups.Count > 0)
        {
            return CreateFailed("GroupDescriptor",
                $"Group descriptor{(volume.InvalidDescriptorGroups.Count > 1 ? "s" : string.Empty)} for group{(volume.InvalidDescriptorGroups.Count > 1 ? "s" : string.Empty)} {string.Join(", ", volume.InvalidDescriptorGroups.Take(10))} {(volume.InvalidDescriptorGroups.Count > 1 ? "are" : "is")} invalid and no valid backup was found");
        }

        if (mode == ExtDoctorMode.Repair && volume.SuperBlock.HasIncompat(ExtFeatures.IncompatRecover))
        {
            return CreateFailed("JournalNeedsRecovery",
                "Ext file system journal needs recovery and can't be repaired. Mount and unmount file system in Linux or check it with e2fsck to recover journal first");
        }

        var doctor = new ExtDoctor(volume, mode == ExtDoctorMode.Repair, log, progress);
        await doctor.Run(token);
        return doctor._result;
    }

    private static ExtDoctorResult CreateFailed(string type, string message)
    {
        var result = new ExtDoctorResult { Failed = true };
        result.Issues.Add(new ExtIssue(type, 0, null, message, false, false));
        return result;
    }

    private async Task Run(CancellationToken token)
    {
        _log($"Ext file system with {_volume.BlocksCount} blocks of {BlockSize} bytes, {_volume.GroupCount} groups, {SuperBlock.InodesCount} inodes of {_volume.InodeSize} bytes, features '{string.Join(", ", ExtFeatures.GetNames(SuperBlock.FeatureCompat, SuperBlock.FeatureIncompat, SuperBlock.FeatureRoCompat))}'");

        CheckSuperBlock();
        MarkMetadata();
        FindSystemInodes();

        _log("Checking inodes");
        await CheckInodes(token);

        if (!_inodes.TryGetValue(RootInode, out var root) || !root.IsDirectory)
        {
            _result.Failed = true;
            AddIssue("RootDirectory", RootInode, null, "Root directory inode 2 is not a directory", canFix: false);
            AddSummaries();
            return;
        }

        await CheckJournal(token);
        await CheckOrphans(token);

        _log("Checking directories");
        await CheckDirectories(root, token);
        await CheckDirectoryLinks(token);

        _log("Checking directory connectivity");
        await CheckConnectivity(root, token);
        await CheckDotDot(token);

        _log("Checking link counts");
        await CheckLinkCounts(token);
        await CheckXattrRefCounts(token);

        _log("Checking block and inode bitmaps");
        await CheckBitmaps(token);
        UpdateSuperBlockState();

        if (_repair)
        {
            await WriteChanges(token);
        }

        UpdateStats();
        AddSummaries();
    }

    private void AddIssue(string type, long block, string path, string message, bool warning = false,
        bool canFix = true)
    {
        var isFixed = _repair && canFix;
        if (!warning && !canFix)
        {
            _hasUnfixedErrors = true;
        }

        _issueCounts[type] = _issueCounts.GetValueOrDefault(type) + 1;
        _log($"{(warning ? "Warning" : "Error")}: {message}{(path == null ? string.Empty : $" '{path}'")}{(isFixed ? " (fixed)" : string.Empty)}");
        if (_issueCounts[type] <= MaxIssuesPerType)
        {
            _result.Issues.Add(new ExtIssue(type, block, path, message, warning, isFixed));
        }
    }

    private void AddInfo(string type, string message)
    {
        _log($"Info: {message}");
        _result.Issues.Add(new ExtIssue(type, 0, null, message, false, false, true));
    }

    private void AddSummaries()
    {
        foreach (var (type, count) in _issueCounts.Where(x => x.Value > MaxIssuesPerType))
        {
            var first = _result.Issues.First(x => x.Type == type);
            _result.Issues.Add(new ExtIssue(type, 0, null,
                $"{count - MaxIssuesPerType} more issue(s) of type '{type}', see log for details", first.Warning,
                first.Fixed));
        }
    }

    private void CheckSuperBlock()
    {
        if (_doctorVolume.BackupSuperBlockGroup.HasValue)
        {
            AddIssue("SuperBlock", 0, null,
                $"{_doctorVolume.PrimarySuperBlockError}, backup superblock in group {_doctorVolume.BackupSuperBlockGroup} is used");
            _superBlockChanged = true;
            _descriptorsChanged = true;
        }
        else if (_doctorVolume.SuperBlockChecksumInvalid)
        {
            AddIssue("SuperBlockChecksum", 0, null, "Superblock has invalid checksum");
            _superBlockChanged = true;
        }

        foreach (var group in _doctorVolume.BackupDescriptorGroups)
        {
            AddIssue("GroupDescriptor", group, null,
                $"Group descriptor of group {group} is invalid, group descriptor from backup group descriptor table is used");
            _descriptorsChanged = true;
        }

        foreach (var group in _doctorVolume.DescriptorChecksumGroups)
        {
            AddIssue("GroupDescriptorChecksum", group, null, $"Group descriptor of group {group} has invalid checksum");
            _descriptorsChanged = true;
        }

        if (SuperBlock.HasIncompat(ExtFeatures.IncompatRecover))
        {
            AddInfo("JournalNeedsRecovery",
                "File system journal needs recovery, as file system wasn't cleanly unmounted. Issues found might be fixed by recovering journal, when file system is mounted in Linux");
        }

        if ((SuperBlock.State & ExtSuperBlock.StateValid) == 0)
        {
            AddInfo("NotClean", "File system wasn't cleanly unmounted");
        }

        if ((SuperBlock.State & ExtSuperBlock.StateErrors) != 0)
        {
            AddInfo("FileSystemErrors", "File system is marked with errors found by Linux kernel");
        }
    }

    private void MarkMetadata()
    {
        for (var group = 0U; group < _volume.GroupCount; group++)
        {
            _metadata.SetRange(_volume.GetGroupFirstBlock(group),
                _volume.GetSuperBlocks(group, _volume.DescriptorBlocks, SuperBlock.ReservedGdtBlocks), true);
            var descriptor = Groups[(int)group];
            _metadata[descriptor.BlockBitmap] = true;
            _metadata[descriptor.InodeBitmap] = true;
            _metadata.SetRange(descriptor.InodeTable, _volume.InodeBlocksPerGroup, true);
        }
    }

    /// <summary>
    /// Find inodes used by file system, which are not in directories: journal, quota and orphan file inodes.
    /// </summary>
    private void FindSystemInodes()
    {
        if (SuperBlock.HasCompat(ExtFeatures.CompatHasJournal))
        {
            _systemInodes.Add(SuperBlock.JournalInode);
        }

        _systemInodes.Add(SuperBlock.UserQuotaInode);
        _systemInodes.Add(SuperBlock.GroupQuotaInode);
        _systemInodes.Add(SuperBlock.ProjectQuotaInode);
        if (SuperBlock.HasCompat(ExtFeatures.CompatOrphanFile))
        {
            _systemInodes.Add(SuperBlock.OrphanFileInode);
        }

        _systemInodes.Remove(0);
    }

    private string GetPath(uint inodeNumber)
    {
        var names = new List<string>();
        var visited = new HashSet<uint>();
        var current = inodeNumber;
        while (current != RootInode)
        {
            if (!visited.Add(current) || !_inodes.TryGetValue(current, out var state) || state.Parent == 0)
            {
                names.Add($"<inode {current}>");
                break;
            }

            names.Add(state.Name ?? $"<inode {current}>");
            current = state.Parent;
        }

        names.Reverse();
        return "/" + string.Join("/", names);
    }

    private static string CombinePath(string directory, string name) =>
        directory.EndsWith('/') ? directory + name : $"{directory}/{name}";

    private async Task<byte[]> ReadBlock(long block, CancellationToken token) =>
        _dirtyBlocks.TryGetValue(block, out var data) ? data : await _volume.ReadBlock(block, token);

    private void MarkBlockDirty(long block, byte[] data) => _dirtyBlocks[block] = data;

    private async Task<ExtInode> GetInode(uint inodeNumber, CancellationToken token) =>
        _dirtyInodes.TryGetValue(inodeNumber, out var inode)
            ? inode
            : await _volume.ReadInode(inodeNumber, token);

    private void MarkInodeDirty(uint inodeNumber, ExtInode inode) => _dirtyInodes[inodeNumber] = inode;

    private bool HasGroupDescCsum => _volume.HasGroupDescCsum;

    /// <summary>
    /// Get number of inodes in group, which are initialized and scanned. Inodes after unused inodes count and
    /// inodes in groups with inode uninit flag are not initialized.
    /// </summary>
    private long GetScannedInodes(uint group)
    {
        var descriptor = Groups[(int)group];
        if (!HasGroupDescCsum)
        {
            return _volume.InodesPerGroup;
        }

        if (descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit))
        {
            return 0;
        }

        return _volume.InodesPerGroup - Math.Min(descriptor.ItableUnused, _volume.InodesPerGroup);
    }

    private async Task CheckInodes(CancellationToken token)
    {
        _inodesInUse = Math.Max(1, SuperBlock.InodesCount - SuperBlock.FreeInodesCount);
        var inodesPerGroup = _volume.InodesPerGroup;
        var inodeSize = _volume.InodeSize;
        var inodesPerBlock = BlockSize / inodeSize;
        for (var group = 0U; group < _volume.GroupCount; group++)
        {
            token.ThrowIfCancellationRequested();
            var descriptor = Groups[(int)group];
            var firstIndex = (long)group * inodesPerGroup;
            if (!HasGroupDescCsum || !descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit))
            {
                try
                {
                    var bitmap = await _volume.ReadBlock(descriptor.InodeBitmap, token);
                    _diskInodeBitmap.CopyFrom(bitmap, firstIndex, inodesPerGroup);
                    _inodeBitmapChecksumInvalid[group] = _volume.HasMetadataCsum &&
                                                         !descriptor.IsInodeBitmapChecksum(
                                                             _volume.CalculateBitmapChecksum(
                                                                 bitmap.AsSpan(0, (int)(inodesPerGroup / 8))));

                    // bits after inodes in group to end of block must be set
                    for (var i = inodesPerGroup; i < BlockSize * 8L; i++)
                    {
                        if ((bitmap[i >> 3] & (1 << (int)(i & 7))) == 0)
                        {
                            _inodeBitmapPaddingInvalid[group] = true;
                            break;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or EndOfStreamException)
                {
                    AddIssue("InodeBitmap", descriptor.InodeBitmap, null,
                        $"Inode bitmap of group {group} at block {descriptor.InodeBitmap} can't be read: {e.Message}");
                    _inodeBitmapChecksumInvalid[group] = true;
                }
            }

            var scanned = GetScannedInodes(group);
            var tableBlocks = (scanned + inodesPerBlock - 1) / inodesPerBlock;
            for (var blockIndex = 0L; blockIndex < tableBlocks; blockIndex += ChunkBlocks)
            {
                var blocks = Math.Min(ChunkBlocks, tableBlocks - blockIndex);
                byte[] data;
                try
                {
                    data = await _volume.ReadBlocks(descriptor.InodeTable + blockIndex, blocks, token);
                }
                catch (Exception e) when (e is IOException or EndOfStreamException)
                {
                    AddIssue("InodeTable", descriptor.InodeTable + blockIndex, null,
                        $"Inode table blocks {descriptor.InodeTable + blockIndex}-{descriptor.InodeTable + blockIndex + blocks - 1} of group {group} can't be read: {e.Message}",
                        canFix: false);
                    _blocksUnknown = true;
                    continue;
                }

                var firstChunkIndex = blockIndex * inodesPerBlock;
                for (var i = 0L; i < blocks * inodesPerBlock && firstChunkIndex + i < scanned; i++)
                {
                    var inodeNumber = (uint)(firstIndex + firstChunkIndex + i + 1);
                    var inode = new ExtInode(data.AsSpan((int)(i * inodeSize), inodeSize).ToArray());
                    await CheckInode(inodeNumber, inode, token);
                }
            }
        }
    }

    /// <summary>
    /// Inode has data blocks, which are regular files, directories and symlinks, which aren't fast symlinks with
    /// target stored in inode.
    /// </summary>
    private bool HasBlocks(ExtInode inode, long xattrBlock)
    {
        if (inode.HasFlag(ExtInode.FlagInlineData))
        {
            return false;
        }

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

        var xattrBlocks = xattrBlock != 0
            ? inode.GetBlocksPerFileSystemBlock(_volume.HasHugeFile, BlockSize)
            : 0;
        return inode.GetBlocks(_volume.HasHugeFile) - xattrBlocks != 0;
    }

    /// <summary>
    /// Deleted inode without links must have deletion time set like e2fsck expects. Deletion time of an orphan inode
    /// is inode number of next orphan in orphan list, which is cleared, so deletion time is also set for orphans.
    /// </summary>
    private void CheckDeletedInodeDtime(uint inodeNumber, ExtInode inode)
    {
        var isOrphanLink = inode.Dtime < SuperBlock.InodesCount;
        if (!isOrphanLink)
        {
            return;
        }

        var hasOrphanList = SuperBlock.LastOrphan != 0 || (SuperBlock.State & ExtSuperBlock.StateOrphans) != 0 ||
                            SuperBlock.HasRoCompat(ExtFeatures.RoCompatOrphanPresent);
        if (!hasOrphanList)
        {
            AddIssue("Dtime", inodeNumber, null, inode.Dtime == 0
                ? $"Deleted inode {inodeNumber} has zero deletion time"
                : $"Deleted inode {inodeNumber} has deletion time {inode.Dtime}, which is an orphan inode list link without an orphan inode list");
        }

        inode.Dtime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        MarkInodeDirty(inodeNumber, inode);
    }

    private async Task CheckInode(uint inodeNumber, ExtInode inode, CancellationToken token)
    {
        var reserved = inodeNumber < SuperBlock.FirstInode;
        if (inodeNumber == BadBlocksInode)
        {
            await CheckBadBlocksInode(inode, token);
            return;
        }

        if (inodeNumber == ResizeInode && _volume.HasResizeInode)
        {
            CheckResizeInode(inode);
            return;
        }

        if (reserved)
        {
            if (inode.Mode == 0 || !inode.HasValidType || (inodeNumber != RootInode && inode.LinksCount == 0 &&
                                                          !_systemInodes.Contains(inodeNumber)))
            {
                return;
            }
        }
        else
        {
            if (inode.LinksCount == 0 && inode.Mode != 0)
            {
                CheckDeletedInodeDtime(inodeNumber, inode);
                return;
            }

            if (inode.Mode == 0)
            {
                return;
            }

            if (!inode.HasValidType)
            {
                AddIssue("InodeMode", inodeNumber, null,
                    $"Inode {inodeNumber} has invalid mode 0x{inode.Mode:x4} and is cleared");
                ClearInode(inodeNumber, inode);
                return;
            }
        }

        _inodesChecked++;
        if (_inodesChecked % 1000 == 0)
        {
            _progress(Math.Min(_inodesChecked, _inodesInUse), _inodesInUse);
        }

        if (_volume.HasMetadataCsum && !inode.IsChecksumValid(_volume.CsumSeed, inodeNumber))
        {
            AddIssue("InodeChecksum", inodeNumber, null, $"Inode {inodeNumber} has invalid checksum");
            MarkInodeDirty(inodeNumber, inode);
        }

        if (!reserved && inode.Dtime != 0)
        {
            if (inode.Dtime < SuperBlock.InodesCount && SuperBlock.LastOrphan != 0)
            {
                _orphansFound = true;
            }
            else
            {
                AddIssue("Dtime", inodeNumber, null,
                    $"Inode {inodeNumber} is in use, but has deletion time set");
                inode.Dtime = 0;
                MarkInodeDirty(inodeNumber, inode);
            }
        }

        var state = new InodeState(inodeNumber, inode)
        {
            IsSystem = reserved || _systemInodes.Contains(inodeNumber) || inode.HasFlag(ExtInode.FlagEaInode)
        };
        _inodes[inodeNumber] = state;

        if (inode.HasFlag(ExtInode.FlagInlineData))
        {
            AddIssue("InlineData", inodeNumber, null,
                $"Inode {inodeNumber} has inline data flag, but file system doesn't have inline_data feature",
                canFix: false);
        }

        var xattrBlock = inode.GetFileAcl(_volume.Is64Bit);
        ExtInodeBlockList list = null;
        if (HasBlocks(inode, xattrBlock))
        {
            list = await _reader.Read(inodeNumber, inode, token);
            foreach (var problem in list.Problems)
            {
                AddIssue(problem.Type, problem.Block == 0 ? inodeNumber : problem.Block, null,
                    $"Inode {inodeNumber}: {problem.Message}", canFix: problem.Type != "ExtentHeader");
            }

            if (list.RootInvalid)
            {
                _blocksUnknown = true;
            }

            if (list.InodeChanged)
            {
                MarkInodeDirty(inodeNumber, inode);
            }

            foreach (var (block, data) in list.ChangedBlocks)
            {
                MarkBlockDirty(block, data);
            }

            foreach (var extent in list.Extents)
            {
                Claim(state, extent.Physical, extent.Length);
            }

            foreach (var block in list.MetaBlocks)
            {
                Claim(state, block, 1);
            }

            if (state.IsDirectory || state.IsSystem)
            {
                state.Extents = list.Extents;
            }
        }

        if (xattrBlock != 0)
        {
            await CheckXattrBlock(state, inode, xattrBlock, token);
        }

        if (list is { RootInvalid: true })
        {
            return;
        }

        CheckBlocksCount(state, inode, list);
        CheckSize(state, inode, list);
    }

    private async Task CheckBadBlocksInode(ExtInode inode, CancellationToken token)
    {
        if (Enumerable.Range(0, 15).All(i => inode.GetBlockPointer(i) == 0))
        {
            return;
        }

        var state = new InodeState(BadBlocksInode, inode) { IsSystem = true };
        _inodes[BadBlocksInode] = state;
        var list = await _reader.Read(BadBlocksInode, inode, token);
        foreach (var problem in list.Problems)
        {
            AddIssue(problem.Type, BadBlocksInode, null, $"Bad blocks inode: {problem.Message}");
        }

        if (list.InodeChanged)
        {
            MarkInodeDirty(BadBlocksInode, inode);
        }

        foreach (var (block, data) in list.ChangedBlocks)
        {
            MarkBlockDirty(block, data);
        }

        foreach (var extent in list.Extents)
        {
            Claim(state, extent.Physical, extent.Length);
        }

        foreach (var block in list.MetaBlocks)
        {
            Claim(state, block, 1);
        }
    }

    private void CheckResizeInode(ExtInode inode)
    {
        var state = new InodeState(ResizeInode, inode) { IsSystem = true };
        _inodes[ResizeInode] = state;
        var doubleIndirect = inode.GetBlockPointer(ExtInode.DoubleIndirectBlock);
        if (doubleIndirect == 0)
        {
            return;
        }

        if (!_volume.IsValidBlock(doubleIndirect))
        {
            AddIssue("ResizeInode", ResizeInode, null,
                $"Resize inode has double indirect block {doubleIndirect} outside file system", canFix: false);
            return;
        }

        Claim(state, doubleIndirect, 1);
    }

    /// <summary>
    /// Claim blocks for inode. Blocks used by metadata or another inode are reported and not claimed.
    /// </summary>
    private void Claim(InodeState state, long start, long count)
    {
        var end = start + count;
        var block = start;
        var conflicts = new List<(long Start, long End)>();
        while (block < end)
        {
            var conflict = NextUsed(block, end);
            if (conflict < 0)
            {
                ClaimRange(state, block, end - block);
                break;
            }

            if (conflict > block)
            {
                ClaimRange(state, block, conflict - block);
            }

            var conflictEnd = conflict;
            while (conflictEnd < end && (_metadata[conflictEnd] || _owned[conflictEnd]))
            {
                conflictEnd++;
            }

            conflicts.Add((conflict, conflictEnd));
            block = conflictEnd;
        }

        foreach (var (conflictStart, conflictEnd) in conflicts)
        {
            AddIssue("DuplicateBlocks", state.Number, null,
                $"Inode {state.Number} uses blocks {conflictStart}-{conflictEnd - 1}, which are used by file system metadata or another inode",
                canFix: false);
        }
    }

    private long NextUsed(long start, long end)
    {
        var metadata = _metadata.NextSet(start, end);
        var owned = _owned.NextSet(start, end);
        if (metadata < 0)
        {
            return owned;
        }

        return owned < 0 ? metadata : Math.Min(metadata, owned);
    }

    private void ClaimRange(InodeState state, long start, long count)
    {
        _owned.SetRange(start, count, true);
        state.Claimed.Add((start, count));
    }

    private void Unclaim(InodeState state)
    {
        foreach (var (start, count) in state.Claimed)
        {
            _owned.SetRange(start, count, false);
        }

        state.Claimed.Clear();
        if (state.XattrBlock != 0 && _xattrBlocks.TryGetValue(state.XattrBlock, out var xattr) &&
            --xattr.References == 0)
        {
            _owned[state.XattrBlock] = false;
        }
    }

    private async Task CheckXattrBlock(InodeState state, ExtInode inode, long block, CancellationToken token)
    {
        if (_xattrBlocks.TryGetValue(block, out var xattr))
        {
            if (xattr.Valid)
            {
                xattr.References++;
                state.XattrBlock = block;
                return;
            }

            ClearXattrBlock(state, inode, block, "is invalid");
            return;
        }

        byte[] data = null;
        if (_volume.IsValidBlock(block) && !_metadata[block] && !_owned[block])
        {
            try
            {
                data = await ReadBlock(block, token);
            }
            catch (Exception e) when (e is IOException or EndOfStreamException)
            {
                data = null;
            }
        }

        if (data == null || BinaryPrimitives.ReadUInt32LittleEndian(data) != XattrMagic ||
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8)) != 1)
        {
            _xattrBlocks[block] = new XattrState { Valid = false };
            ClearXattrBlock(state, inode, block, "is invalid, outside file system or used by another inode");
            return;
        }

        if (_volume.HasMetadataCsum &&
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x10)) !=
            ExtFileSystemState.CalculateXattrChecksum(_volume, data, block))
        {
            AddIssue("XattrChecksum", block, null,
                $"Extended attribute block {block} of inode {state.Number} has invalid checksum");
            data = (byte[])data.Clone();
            ExtFileSystemState.UpdateXattrChecksum(_volume, data, block);
            MarkBlockDirty(block, data);
        }

        _owned[block] = true;
        _xattrBlocks[block] = new XattrState
        {
            Valid = true,
            References = 1,
            RefCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4))
        };
        state.XattrBlock = block;
    }

    private void ClearXattrBlock(InodeState state, ExtInode inode, long block, string reason)
    {
        AddIssue("XattrBlock", state.Number, null,
            $"Inode {state.Number} has extended attribute block {block}, which {reason}, and extended attribute block is cleared");
        inode.SetFileAcl(0, _volume.Is64Bit);
        MarkInodeDirty(state.Number, inode);
    }

    private void CheckBlocksCount(InodeState state, ExtInode inode, ExtInodeBlockList list)
    {
        var blocks = (list?.DataBlocks ?? 0) + (list?.MetaBlocks.Count ?? 0) + (state.XattrBlock != 0 ? 1 : 0);
        var expected = blocks * inode.GetBlocksPerFileSystemBlock(_volume.HasHugeFile, BlockSize);
        var actual = inode.GetBlocks(_volume.HasHugeFile);
        if (actual == expected)
        {
            return;
        }

        AddIssue("InodeBlocks", state.Number, null, $"Inode {state.Number} has i_blocks {actual}, should be {expected}");
        inode.SetBlocks(expected, _volume.HasHugeFile);
        MarkInodeDirty(state.Number, inode);
    }

    private void CheckSize(InodeState state, ExtInode inode, ExtInodeBlockList list)
    {
        if (list == null || (!state.IsDirectory && !state.IsRegular))
        {
            return;
        }

        var end = list.Extents.Count == 0 ? 0 : list.Extents.Max(x => x.Logical + x.Length);
        long expected;
        if (state.IsDirectory)
        {
            expected = end * BlockSize;
            if (inode.Size == expected)
            {
                return;
            }
        }
        else
        {
            var initialized = list.Extents.Where(x => !x.Uninit).ToList();
            if (initialized.Count == 0)
            {
                return;
            }

            var lastInitialized = initialized.Max(x => x.Logical + x.Length) - 1;
            if (inode.Size >= lastInitialized * BlockSize)
            {
                return;
            }

            expected = end * BlockSize;
        }

        AddIssue("InodeSize", state.Number, null, $"Inode {state.Number} has i_size {inode.Size}, should be {expected}");
        inode.Size = expected;
        state.Size = expected;
        MarkInodeDirty(state.Number, inode);
    }

    private void ClearInode(uint inodeNumber, ExtInode inode)
    {
        inode.LinksCount = 0;
        inode.Dtime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        MarkInodeDirty(inodeNumber, inode);
    }

    private async Task ClearInode(InodeState state, CancellationToken token)
    {
        ClearInode(state.Number, await GetInode(state.Number, token));
        Unclaim(state);
        _inodes.Remove(state.Number);
    }

    private async Task CheckJournal(CancellationToken token)
    {
        if (!SuperBlock.HasCompat(ExtFeatures.CompatHasJournal) || SuperBlock.JournalInode == 0)
        {
            return;
        }

        var journalInode = SuperBlock.JournalInode;
        if (!_inodes.TryGetValue(journalInode, out var journal) || !journal.IsRegular || journal.Extents == null ||
            journal.Extents.Count == 0 || journal.Extents[0].Logical != 0)
        {
            AddIssue("Journal", journalInode, null, $"Journal inode {journalInode} is invalid", canFix: false);
            return;
        }

        byte[] data;
        try
        {
            data = await ReadBlock(journal.Extents[0].Physical, token);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            AddIssue("Journal", journalInode, null, $"Journal superblock can't be read: {e.Message}", canFix: false);
            return;
        }

        var blockType = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
        if (BinaryPrimitives.ReadUInt32BigEndian(data) != JournalMagic || blockType is not (3 or 4))
        {
            AddIssue("Journal", journal.Extents[0].Physical, null, "Journal superblock is invalid", canFix: false);
            return;
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(28)) != 0 &&
            !SuperBlock.HasIncompat(ExtFeatures.IncompatRecover))
        {
            AddIssue("JournalHasData", journal.Extents[0].Physical, null,
                "Journal has data, but file system isn't marked as needing journal recovery", true, false);
        }

        if (SuperBlock.JournalBackupType != ExtSuperBlock.JournalBackupBlocks)
        {
            return;
        }

        var inode = await GetInode(journalInode, token);
        var differs = Enumerable.Range(0, 15).Any(i => SuperBlock.GetJournalBlock(i) != inode.GetBlockPointer(i)) ||
                      SuperBlock.GetJournalBlock(15) != (uint)(inode.Size >> 32) ||
                      SuperBlock.GetJournalBlock(16) != (uint)inode.Size;
        if (!differs)
        {
            return;
        }

        AddIssue("JournalBackup", 0, null, "Backup of journal inode blocks in superblock is outdated", true);
        for (var i = 0; i < 15; i++)
        {
            SuperBlock.SetJournalBlock(i, inode.GetBlockPointer(i));
        }

        SuperBlock.SetJournalBlock(15, (uint)(inode.Size >> 32));
        SuperBlock.SetJournalBlock(16, (uint)inode.Size);
        _superBlockChanged = true;
    }

    private async Task CheckOrphans(CancellationToken token)
    {
        if (SuperBlock.LastOrphan != 0 || (SuperBlock.State & ExtSuperBlock.StateOrphans) != 0 ||
            SuperBlock.HasRoCompat(ExtFeatures.RoCompatOrphanPresent))
        {
            _orphansFound = true;
        }

        var orphanFileInode = SuperBlock.OrphanFileInode;
        if (SuperBlock.HasCompat(ExtFeatures.CompatOrphanFile) && orphanFileInode != 0 &&
            _inodes.TryGetValue(orphanFileInode, out var orphanFile) && orphanFile.Extents != null)
        {
            var seed = ExtInode.GetInodeSeed(_volume.CsumSeed, orphanFileInode, orphanFile.Generation);
            var entriesSize = (BlockSize - OrphanBlockTailSize) / 4 * 4;
            foreach (var extent in orphanFile.Extents)
            {
                for (var i = 0L; i < extent.Length; i++)
                {
                    var block = extent.Physical + i;
                    byte[] data;
                    try
                    {
                        data = await ReadBlock(block, token);
                    }
                    catch (Exception e) when (e is IOException or EndOfStreamException)
                    {
                        AddIssue("OrphanFile", block, null, $"Orphan file block {block} can't be read: {e.Message}",
                            canFix: false);
                        continue;
                    }

                    var changed = false;
                    if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(BlockSize - OrphanBlockTailSize)) !=
                        OrphanBlockMagic)
                    {
                        AddIssue("OrphanFile", block, null, $"Orphan file block {block} is invalid and is cleared");
                        data = new byte[BlockSize];
                        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(BlockSize - OrphanBlockTailSize),
                            OrphanBlockMagic);
                        changed = true;
                    }
                    else if (data.AsSpan(0, entriesSize).IndexOfAnyExcept((byte)0) >= 0)
                    {
                        _orphansFound = true;
                        data = (byte[])data.Clone();
                        Array.Clear(data, 0, entriesSize);
                        changed = true;
                    }

                    var crc = _volume.HasMetadataCsum
                        ? ExtCrc.Crc32C(ExtCrc.Crc32C(seed, (ulong)block), data.AsSpan(0, entriesSize))
                        : 0;
                    if (_volume.HasMetadataCsum &&
                        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(BlockSize - 4)) != crc)
                    {
                        if (!changed)
                        {
                            AddIssue("OrphanFile", block, null, $"Orphan file block {block} has invalid checksum");
                            data = (byte[])data.Clone();
                        }

                        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(BlockSize - 4), crc);
                        changed = true;
                    }

                    if (changed)
                    {
                        MarkBlockDirty(block, data);
                    }
                }
            }
        }

        if (_orphansFound)
        {
            AddIssue("Orphans", 0, null,
                "File system has orphan inodes, which were deleted or truncated while open, when file system wasn't cleanly unmounted. Deleted orphan inodes are freed",
                true);
            if (SuperBlock.LastOrphan != 0 || (SuperBlock.State & ExtSuperBlock.StateOrphans) != 0 ||
                SuperBlock.HasRoCompat(ExtFeatures.RoCompatOrphanPresent))
            {
                SuperBlock.LastOrphan = 0;
                SuperBlock.State = (ushort)(SuperBlock.State & ~ExtSuperBlock.StateOrphans);
                SuperBlock.FeatureRoCompat &= ~ExtFeatures.RoCompatOrphanPresent;
                _superBlockChanged = true;
            }
        }
    }

    /// <summary>
    /// Get inode in use. Inodes in groups with inode uninit flag or after unused inodes count are read, if they
    /// are referenced by a directory entry and are checked, if they are in use.
    /// </summary>
    private async Task<InodeState> GetInodeInUse(uint inodeNumber, CancellationToken token)
    {
        if (_inodes.TryGetValue(inodeNumber, out var state))
        {
            return state;
        }

        var group = (inodeNumber - 1) / _volume.InodesPerGroup;
        var index = (inodeNumber - 1) % _volume.InodesPerGroup;
        if (index < GetScannedInodes(group) || !_lazyChecked.Add(inodeNumber))
        {
            return null;
        }

        ExtInode inode;
        try
        {
            inode = await _volume.ReadInode(inodeNumber, token);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }

        if (inode.LinksCount == 0 || inode.Mode == 0 || !inode.HasValidType)
        {
            return null;
        }

        AddIssue("InodeInUnusedArea", inodeNumber, null,
            $"Inode {inodeNumber} is in use, but is in unused inodes area of group {group}");
        await CheckInode(inodeNumber, inode, token);
        return _inodes.GetValueOrDefault(inodeNumber);
    }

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

    /// <summary>
    /// Set group bitmap to block bitmap of group in block uninit state, which only has superblock, group
    /// descriptor table and tables of group in group marked used. Bit 0 of bitmap is first block of group.
    /// </summary>
    private void SetUninitBlockBitmap(uint group, ExtBitmap bitmap)
    {
        var start = _volume.GetGroupFirstBlock(group);
        var count = _volume.GetGroupBlocks(group, _volume.BlocksCount);
        bitmap.SetRange(0, _volume.GetSuperBlocks(group, _volume.DescriptorBlocks, SuperBlock.ReservedGdtBlocks),
            true);
        foreach (var (block, blocks) in ExtFileSystemState.GetGroupTables(_volume, Groups[(int)group]))
        {
            if (block >= start && block + blocks <= start + count)
            {
                bitmap.SetRange(block - start, blocks, true);
            }
        }
    }

    private async Task CheckBitmaps(CancellationToken token)
    {
        var blocksPerGroup = _volume.BlocksPerGroup;
        var inodesPerGroup = _volume.InodesPerGroup;
        var expectedInodes = new ExtBitmap((long)_volume.GroupCount * inodesPerGroup);
        expectedInodes.SetRange(0, Math.Min(SuperBlock.FirstInode - 1, expectedInodes.Length), true);
        foreach (var inodeNumber in _inodes.Keys)
        {
            expectedInodes[inodeNumber - 1] = true;
        }

        long totalFreeBlocks = 0;
        long totalFreeInodes = 0;
        long unusedBlocksNotFreed = 0;
        for (var group = 0U; group < _volume.GroupCount; group++)
        {
            token.ThrowIfCancellationRequested();
            var descriptor = Groups[(int)group];
            var start = _volume.GetGroupFirstBlock(group);
            var count = _volume.GetGroupBlocks(group, _volume.BlocksCount);

            // block bitmap with bit 0 as first block of group
            var disk = new ExtBitmap(count);
            var rewriteBlockBitmap = false;
            var paddingValid = true;
            if (HasGroupDescCsum && descriptor.HasFlag(ExtGroupDescriptor.FlagBlockUninit))
            {
                SetUninitBlockBitmap(group, disk);
            }
            else
            {
                byte[] bitmap = null;
                try
                {
                    bitmap = await _volume.ReadBlock(descriptor.BlockBitmap, token);
                }
                catch (Exception e) when (e is IOException or EndOfStreamException)
                {
                    AddIssue("BlockBitmap", descriptor.BlockBitmap, null,
                        $"Block bitmap of group {group} at block {descriptor.BlockBitmap} can't be read: {e.Message}");
                    rewriteBlockBitmap = true;
                }

                if (bitmap != null)
                {
                    disk.CopyFrom(bitmap, 0, count);
                    for (var i = count; i < blocksPerGroup && paddingValid; i++)
                    {
                        paddingValid = (bitmap[i >> 3] & (1 << (int)(i & 7))) != 0;
                    }

                    if (_volume.HasMetadataCsum && !descriptor.IsBlockBitmapChecksum(
                            _volume.CalculateBitmapChecksum(bitmap.AsSpan(0, (int)(blocksPerGroup / 8)))))
                    {
                        AddIssue("BitmapChecksum", descriptor.BlockBitmap, null,
                            $"Block bitmap of group {group} has invalid checksum");
                        rewriteBlockBitmap = true;
                    }
                }
            }

            var expected = new ExtBitmap(count);
            long notMarked = 0;
            long notUsed = 0;
            for (var index = 0L; index < count; index++)
            {
                var block = start + index;
                var used = _metadata[block] || _owned[block];
                if (used && !disk[index])
                {
                    notMarked++;
                }
                else if (!used && disk[index])
                {
                    if (_blocksUnknown)
                    {
                        used = true;
                        unusedBlocksNotFreed++;
                    }
                    else
                    {
                        notUsed++;
                    }
                }

                expected[index] = used;
            }

            if (notMarked > 0 || notUsed > 0 || !paddingValid)
            {
                AddIssue("BlockBitmap", group, null,
                    $"Block bitmap of group {group} has {notMarked} block(s) used, but not marked used and {notUsed} block(s) marked used, but not used{(paddingValid ? string.Empty : ", padding isn't set")}");
                rewriteBlockBitmap = true;
            }

            var freeBlocks = count - expected.CountSet(0, count);
            totalFreeBlocks += freeBlocks;
            if (rewriteBlockBitmap)
            {
                var data = CreateBitmapBlock(expected, 0, count);
                MarkBlockDirty(descriptor.BlockBitmap, data);
                if (_volume.HasMetadataCsum)
                {
                    descriptor.SetBlockBitmapChecksum(
                        _volume.CalculateBitmapChecksum(data.AsSpan(0, (int)(blocksPerGroup / 8))));
                }

                descriptor.Flags = (ushort)(descriptor.Flags & ~ExtGroupDescriptor.FlagBlockUninit);
                _descriptorsChanged = true;
            }

            // inode bitmap
            var firstIndex = (long)group * inodesPerGroup;
            var inodeUninit = HasGroupDescCsum && descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit);
            var rewriteInodeBitmap = _inodeBitmapChecksumInvalid[group];
            if (_inodeBitmapChecksumInvalid[group] && _volume.HasMetadataCsum && !inodeUninit)
            {
                AddIssue("BitmapChecksum", descriptor.InodeBitmap, null,
                    $"Inode bitmap of group {group} has invalid checksum");
            }

            long inodesNotMarked = 0;
            long inodesNotUsed = 0;
            var lastUsed = -1L;
            var directories = 0L;
            for (var index = 0L; index < inodesPerGroup; index++)
            {
                var used = expectedInodes[firstIndex + index];
                var marked = !inodeUninit && _diskInodeBitmap[firstIndex + index];
                if (used && !marked)
                {
                    inodesNotMarked++;
                }
                else if (!used && marked)
                {
                    inodesNotUsed++;
                }

                if (used)
                {
                    lastUsed = index;
                    if (_inodes.TryGetValue((uint)(firstIndex + index + 1), out var state) && state.IsDirectory)
                    {
                        directories++;
                    }
                }
            }

            var inodePaddingValid = inodeUninit || !_inodeBitmapPaddingInvalid[group];
            if (inodesNotMarked > 0 || inodesNotUsed > 0 || !inodePaddingValid)
            {
                AddIssue("InodeBitmap", group, null,
                    $"Inode bitmap of group {group} has {inodesNotMarked} inode(s) used, but not marked used and {inodesNotUsed} inode(s) marked used, but not used{(inodePaddingValid ? string.Empty : ", padding isn't set")}");
                rewriteInodeBitmap = true;
            }

            var usedInodes = expectedInodes.CountSet(firstIndex, firstIndex + inodesPerGroup);
            var freeInodes = inodesPerGroup - usedInodes;
            totalFreeInodes += freeInodes;
            if (rewriteInodeBitmap)
            {
                var data = CreateBitmapBlock(expectedInodes, firstIndex, inodesPerGroup);
                MarkBlockDirty(descriptor.InodeBitmap, data);
                if (_volume.HasMetadataCsum)
                {
                    descriptor.SetInodeBitmapChecksum(
                        _volume.CalculateBitmapChecksum(data.AsSpan(0, (int)(inodesPerGroup / 8))));
                }

                descriptor.Flags = (ushort)(descriptor.Flags & ~ExtGroupDescriptor.FlagInodeUninit);
                _descriptorsChanged = true;
            }

            if (HasGroupDescCsum)
            {
                var allowed = (uint)(inodesPerGroup - (lastUsed + 1));
                var itableUnused = descriptor.HasFlag(ExtGroupDescriptor.FlagInodeUninit)
                    ? inodesPerGroup
                    : descriptor.ItableUnused;
                if (itableUnused > allowed)
                {
                    AddIssue("ItableUnused", group, null,
                        $"Group {group} has unused inodes count {itableUnused}, should be at most {allowed}");
                    descriptor.ItableUnused = allowed;
                    descriptor.Flags = (ushort)(descriptor.Flags & ~ExtGroupDescriptor.FlagInodeUninit);
                    _descriptorsChanged = true;
                }
            }

            if (descriptor.FreeBlocksCount != freeBlocks || descriptor.FreeInodesCount != freeInodes ||
                descriptor.UsedDirsCount != directories)
            {
                AddIssue("GroupFreeCounts", group, null,
                    $"Group {group} has free blocks {descriptor.FreeBlocksCount}, free inodes {descriptor.FreeInodesCount} and directories {descriptor.UsedDirsCount}, should be {freeBlocks}, {freeInodes} and {directories}",
                    true);
                descriptor.FreeBlocksCount = (uint)freeBlocks;
                descriptor.FreeInodesCount = (uint)freeInodes;
                descriptor.UsedDirsCount = (uint)directories;
                _descriptorsChanged = true;
            }
        }

        if (unusedBlocksNotFreed > 0)
        {
            AddIssue("BlockBitmap", 0, null,
                $"{unusedBlocksNotFreed} block(s) marked used aren't used by any inode, but aren't freed as blocks used by some inodes are unknown",
                true, false);
        }

        if (SuperBlock.FreeBlocksCount != totalFreeBlocks || SuperBlock.FreeInodesCount != totalFreeInodes)
        {
            AddIssue("FreeCounts", 0, null,
                $"Superblock has free blocks {SuperBlock.FreeBlocksCount} and free inodes {SuperBlock.FreeInodesCount}, should be {totalFreeBlocks} and {totalFreeInodes}",
                true);
            SuperBlock.FreeBlocksCount = totalFreeBlocks;
            SuperBlock.FreeInodesCount = (uint)totalFreeInodes;
            _superBlockChanged = true;
        }
    }

    /// <summary>
    /// Create bitmap block with count bits from start of bitmap. Bits after count are set like mke2fs and e2fsck
    /// do.
    /// </summary>
    private byte[] CreateBitmapBlock(ExtBitmap bitmap, long start, long count)
    {
        var data = new byte[BlockSize];
        Array.Fill(data, (byte)0xff);
        for (var i = 0L; i < count; i++)
        {
            if (!bitmap[start + i])
            {
                data[i >> 3] &= (byte)~(1 << (int)(i & 7));
            }
        }

        return data;
    }

    /// <summary>
    /// Mark file system clean and without errors, if all errors are fixed.
    /// </summary>
    private void UpdateSuperBlockState()
    {
        if (_hasUnfixedErrors)
        {
            return;
        }

        var state = (ushort)((SuperBlock.State | ExtSuperBlock.StateValid) & ~ExtSuperBlock.StateErrors);
        if (state == SuperBlock.State)
        {
            return;
        }

        SuperBlock.State = state;
        _superBlockChanged = true;
    }

    private async Task WriteChanges(CancellationToken token)
    {
        // inodes are written to cached inode table blocks
        foreach (var (inodeNumber, inode) in _dirtyInodes.OrderBy(x => x.Key))
        {
            if (_volume.HasMetadataCsum)
            {
                inode.UpdateChecksum(_volume.CsumSeed, inodeNumber);
            }

            var (block, offset) = _volume.GetInodeLocation(inodeNumber, Groups);
            var data = await ReadBlock(block, token);
            if (!_dirtyBlocks.ContainsKey(block))
            {
                data = (byte[])data.Clone();
            }

            Array.Copy(inode.Data, 0, data, offset, inode.Data.Length);
            MarkBlockDirty(block, data);
        }

        foreach (var (block, data) in _dirtyBlocks.OrderBy(x => x.Key))
        {
            await _volume.WriteBlock(block, data);
        }

        if (_descriptorsChanged)
        {
            for (var group = 0U; group < _volume.GroupCount; group++)
            {
                var descriptor = Groups[(int)group];
                if (HasGroupDescCsum)
                {
                    descriptor.Checksum = _volume.CalculateGroupChecksum(group, descriptor);
                }
            }

            foreach (var group in ExtDoctorVolume.GetBackupGroups(_volume).Prepend(0U))
            {
                await _volume.WriteGroupDescriptors(Groups, ExtDoctorVolume.GetDescriptorTableBlock(_volume, group),
                    _volume.DescriptorBlocks);
            }
        }

        if (_superBlockChanged || _descriptorsChanged)
        {
            foreach (var group in ExtDoctorVolume.GetBackupGroups(_volume).Prepend(0U))
            {
                await _volume.WriteSuperBlock(SuperBlock, group);
            }
        }

        if (_dirtyBlocks.Count > 0 || _descriptorsChanged || _superBlockChanged)
        {
            await _volume.Stream.FlushAsync(token);
            _result.Written = true;
        }
    }

    private void UpdateStats()
    {
        var stats = _result.Stats;
        stats.BlockSize = BlockSize;
        stats.Blocks = _volume.BlocksCount;
        stats.FreeBlocks = SuperBlock.FreeBlocksCount;
        stats.Inodes = SuperBlock.InodesCount;
        stats.FreeInodes = SuperBlock.FreeInodesCount;
        foreach (var state in _inodes.Values.Where(x => !x.IsSystem))
        {
            if (state.IsDirectory)
            {
                stats.Directories++;
            }
            else if (state.IsRegular)
            {
                stats.Files++;
            }
            else if (state.IsSymlink)
            {
                stats.Symlinks++;
            }
        }
    }
}

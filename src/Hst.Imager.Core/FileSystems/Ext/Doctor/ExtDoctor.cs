using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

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
public partial class ExtDoctor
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

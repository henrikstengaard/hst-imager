using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Ext file system opened for checking, repairing and salvaging. Superblock is read from primary superblock or a
/// backup superblock, if primary superblock is damaged. Group descriptors are read from primary group descriptor
/// table and invalid group descriptors are replaced with group descriptors from backup group descriptor tables.
/// Like e2fsck, uninit flags and unused inodes counts of group descriptors read from backups are cleared, as they
/// might be outdated.
/// </summary>
public class ExtDoctorVolume
{
    /// <summary>
    /// Max number of backup group descriptor tables read to find a valid group descriptor.
    /// </summary>
    private const int MaxBackupTables = 5;

    private static readonly uint[] BackupSearchGroups = [1, 3, 5, 7, 9];

    /// <summary>
    /// Incompatible features, which are supported for checking and repairing.
    /// </summary>
    private const uint CheckIncompat = ExtFeatures.IncompatFileType | ExtFeatures.IncompatRecover |
                                       ExtFeatures.IncompatExtents | ExtFeatures.Incompat64Bit |
                                       ExtFeatures.IncompatFlexBg | ExtFeatures.IncompatEaInode |
                                       ExtFeatures.IncompatCsumSeed | ExtFeatures.IncompatLargeDir |
                                       ExtFeatures.IncompatEncrypt | ExtFeatures.IncompatCasefold;

    /// <summary>
    /// Read-only compatible features, which are supported for checking and repairing.
    /// </summary>
    private const uint CheckRoCompat = ExtFeatures.RoCompatSparseSuper | ExtFeatures.RoCompatLargeFile |
                                       ExtFeatures.RoCompatBtreeDir | ExtFeatures.RoCompatHugeFile |
                                       ExtFeatures.RoCompatGdtCsum | ExtFeatures.RoCompatDirNlink |
                                       ExtFeatures.RoCompatExtraIsize | ExtFeatures.RoCompatQuota |
                                       ExtFeatures.RoCompatMetadataCsum | ExtFeatures.RoCompatReadOnly |
                                       ExtFeatures.RoCompatProject | ExtFeatures.RoCompatVerity |
                                       ExtFeatures.RoCompatOrphanPresent;

    /// <summary>
    /// Compatible features, which are not supported for checking and repairing.
    /// </summary>
    private const uint UnsupportedCheckCompat = ExtFeatures.CompatSparseSuper2 | ExtFeatures.CompatExcludeBitmap |
                                                ExtFeatures.CompatExcludeInode | ExtFeatures.CompatLazyBg;

    /// <summary>
    /// Incompatible features, which are supported for salvaging.
    /// </summary>
    private const uint SalvageIncompat = CheckIncompat | ExtFeatures.IncompatMmp | ExtFeatures.IncompatInlineData;

    private readonly List<ExtGroupDescriptor> _groups;

    public ExtVolume Volume { get; }

    /// <summary>
    /// Size of partition with file system.
    /// </summary>
    public long Size { get; }

    /// <summary>
    /// Group with backup superblock used, as primary superblock is damaged. Null, if primary superblock is used.
    /// </summary>
    public uint? BackupSuperBlockGroup { get; }

    /// <summary>
    /// Primary superblock has invalid checksum, but is otherwise valid.
    /// </summary>
    public bool SuperBlockChecksumInvalid { get; }

    /// <summary>
    /// Message why primary superblock isn't used, if backup superblock is used.
    /// </summary>
    public string PrimarySuperBlockError { get; }

    /// <summary>
    /// Groups with group descriptors read from a backup group descriptor table, as group descriptor in primary
    /// group descriptor table is invalid.
    /// </summary>
    public IReadOnlyList<uint> BackupDescriptorGroups { get; }

    /// <summary>
    /// Groups with group descriptors, which have invalid checksums, but are otherwise valid.
    /// </summary>
    public IReadOnlyList<uint> DescriptorChecksumGroups { get; }

    /// <summary>
    /// Groups with invalid group descriptors, which have no valid backup. Inode tables of these groups can't be
    /// read.
    /// </summary>
    public IReadOnlyList<uint> InvalidDescriptorGroups { get; }

    public ExtSuperBlock SuperBlock => Volume.SuperBlock;

    public IReadOnlyList<ExtGroupDescriptor> Groups => _groups;

    private ExtDoctorVolume(ExtVolume volume, List<ExtGroupDescriptor> groups, long size,
        uint? backupSuperBlockGroup, bool superBlockChecksumInvalid, string primarySuperBlockError,
        IReadOnlyList<uint> backupDescriptorGroups, IReadOnlyList<uint> descriptorChecksumGroups,
        IReadOnlyList<uint> invalidDescriptorGroups)
    {
        Volume = volume;
        _groups = groups;
        Size = size;
        BackupSuperBlockGroup = backupSuperBlockGroup;
        SuperBlockChecksumInvalid = superBlockChecksumInvalid;
        PrimarySuperBlockError = primarySuperBlockError;
        BackupDescriptorGroups = backupDescriptorGroups;
        DescriptorChecksumGroups = descriptorChecksumGroups;
        InvalidDescriptorGroups = invalidDescriptorGroups;
    }

    /// <summary>
    /// File system is larger than partition.
    /// </summary>
    public bool IsLargerThanPartition => Volume.BlocksCount * Volume.BlockSize > Size;

    /// <summary>
    /// Stream has an ext file system at offset with a valid primary or backup superblock.
    /// </summary>
    public static async Task<bool> HasFileSystem(Stream stream, long offset, long size,
        CancellationToken token = default)
    {
        try
        {
            var limit = GetLimit(stream, offset, size);
            var primary = await TryReadSuperBlock(stream, offset, ExtSuperBlock.Offset, limit, token);
            if (primary is { Magic: ExtSuperBlock.MagicValue } && ExtVolume.CheckLayout(primary).IsSuccess)
            {
                return true;
            }

            return await FindBackupSuperBlock(stream, offset, limit, token) != null;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Open ext file system at offset in stream. Size of partition is used to find backup superblocks.
    /// </summary>
    public static async Task<Result<ExtDoctorVolume>> Open(Stream stream, long offset, long size,
        CancellationToken token)
    {
        var limit = GetLimit(stream, offset, size);
        var primary = await TryReadSuperBlock(stream, offset, ExtSuperBlock.Offset, limit, token);
        if (primary is { Magic: ExtSuperBlock.MagicValue } && primary.HasRoCompat(ExtFeatures.RoCompatBigAlloc))
        {
            return new Result<ExtDoctorVolume>(new Error(
                "Ext file system with bigalloc feature isn't supported"));
        }

        ExtSuperBlock superBlock;
        uint? backupGroup = null;
        string primaryError = null;
        var checksumInvalid = false;
        var layoutResult = primary == null
            ? new Result(new Error("Ext superblock is outside partition"))
            : ExtVolume.CheckLayout(primary);
        if (layoutResult.IsSuccess)
        {
            superBlock = primary;
            checksumInvalid = primary.HasMetadataCsum && primary.Checksum != primary.CalculateChecksum();
        }
        else
        {
            var backup = await FindBackupSuperBlock(stream, offset, limit, token);
            if (backup == null)
            {
                return new Result<ExtDoctorVolume>(layoutResult.Error);
            }

            primaryError = primary is { Magic: ExtSuperBlock.MagicValue }
                ? "Primary superblock has invalid layout"
                : "Primary superblock not found";
            superBlock = backup.Value.SuperBlock;
            backupGroup = backup.Value.Group;
        }

        var groupCount = ExtVolume.GetGroupCount(superBlock.BlocksCount, superBlock.FirstDataBlock,
            superBlock.BlocksPerGroup);
        var descriptorSize = superBlock.DescriptorSize;
        var groups = new List<ExtGroupDescriptor>((int)groupCount);
        for (var group = 0; group < groupCount; group++)
        {
            groups.Add(new ExtGroupDescriptor(new byte[descriptorSize]));
        }

        var volume = ExtVolume.Create(stream, offset, superBlock, groups);
        var sourceGroup = backupGroup ?? 0;
        var source = await TryReadDescriptors(volume, sourceGroup, limit, token);

        var backupGroups = new List<uint>();
        var checksumGroups = new List<uint>();
        var invalidGroups = new List<uint>();
        var backupTables = new Dictionary<uint, List<ExtGroupDescriptor>>();
        for (var group = 0U; group < groupCount; group++)
        {
            var descriptor = source?[(int)group];
            var isValidLocation = descriptor != null && IsValidLocation(volume, group, descriptor);
            var isValidChecksum = descriptor != null && (!volume.HasGroupDescCsum ||
                                                         descriptor.Checksum ==
                                                         volume.CalculateGroupChecksum(group, descriptor));
            if (isValidLocation && isValidChecksum)
            {
                groups[(int)group] = descriptor;
                continue;
            }

            // group descriptor with invalid location or checksum is replaced with a valid backup. group descriptor
            // with invalid checksum and valid location is used, if no valid backup is found
            var backupDescriptor = await FindBackupDescriptor(volume, group, sourceGroup, limit, backupTables,
                token);
            if (backupDescriptor == null)
            {
                if (descriptor != null)
                {
                    groups[(int)group] = descriptor;
                }

                if (isValidLocation)
                {
                    checksumGroups.Add(group);
                }
                else
                {
                    invalidGroups.Add(group);
                }

                continue;
            }

            groups[(int)group] = backupDescriptor;
            backupGroups.Add(group);
            ClearUninit(volume, backupDescriptor);
        }

        // group descriptors in backup group descriptor table might be outdated, so uninit flags and unused
        // inodes count are cleared like e2fsck does, when a backup superblock is used
        if (backupGroup.HasValue)
        {
            foreach (var descriptor in groups)
            {
                ClearUninit(volume, descriptor);
            }
        }

        return new Result<ExtDoctorVolume>(new ExtDoctorVolume(volume, groups, limit, backupGroup,
            checksumInvalid, primaryError, backupGroups, checksumGroups, invalidGroups));
    }

    /// <summary>
    /// Get message with features, which aren't supported for checking and repairing or salvaging. Returns null, if
    /// all features are supported.
    /// </summary>
    public static string GetUnsupportedFeatures(ExtSuperBlock superBlock, bool salvage)
    {
        var unsupported = salvage
            ? ExtFeatures.GetNames(0, superBlock.FeatureIncompat & ~SalvageIncompat, 0).ToList()
            : ExtFeatures.GetNames(superBlock.FeatureCompat & UnsupportedCheckCompat,
                superBlock.FeatureIncompat & ~CheckIncompat, superBlock.FeatureRoCompat & ~CheckRoCompat).ToList();
        if (unsupported.Count == 0)
        {
            return null;
        }

        return
            $"Ext file system has feature{(unsupported.Count > 1 ? "s" : string.Empty)} '{string.Join(", ", unsupported)}', which {(unsupported.Count > 1 ? "aren't" : "isn't")} supported for {(salvage ? "salvaging" : "scanning and repairing")}";
    }

    /// <summary>
    /// Get name of ext version, which is ext4 with any ext4 features, ext3 with a journal and otherwise ext2.
    /// </summary>
    public static string GetVersionName(ExtSuperBlock superBlock)
    {
        const uint ext4Incompat = ExtFeatures.IncompatExtents | ExtFeatures.Incompat64Bit |
                                  ExtFeatures.IncompatFlexBg | ExtFeatures.IncompatMmp | ExtFeatures.IncompatEaInode |
                                  ExtFeatures.IncompatCsumSeed | ExtFeatures.IncompatLargeDir |
                                  ExtFeatures.IncompatInlineData | ExtFeatures.IncompatEncrypt |
                                  ExtFeatures.IncompatCasefold;
        const uint ext4RoCompat = ExtFeatures.RoCompatHugeFile | ExtFeatures.RoCompatGdtCsum |
                                  ExtFeatures.RoCompatDirNlink | ExtFeatures.RoCompatExtraIsize |
                                  ExtFeatures.RoCompatMetadataCsum | ExtFeatures.RoCompatBigAlloc;
        if ((superBlock.FeatureIncompat & ext4Incompat) != 0 || (superBlock.FeatureRoCompat & ext4RoCompat) != 0)
        {
            return "ext4";
        }

        return superBlock.HasCompat(ExtFeatures.CompatHasJournal) ? "ext3" : "ext2";
    }

    /// <summary>
    /// Get name of ext version of file system at offset in stream, e.g. "ext4". Returns "ext", if no valid
    /// superblock is found.
    /// </summary>
    public static async Task<string> GetVersionName(Stream stream, long offset, long size,
        CancellationToken token = default)
    {
        var result = await Open(stream, offset, size, token);
        return result.IsSuccess ? GetVersionName(result.Value.SuperBlock) : "ext";
    }

    /// <summary>
    /// Get first block of group descriptor table in group, which is block after superblock.
    /// </summary>
    public static long GetDescriptorTableBlock(ExtVolume volume, uint group) =>
        group == 0 ? volume.FirstDataBlock + 1L : volume.GetGroupFirstBlock(group) + 1;

    /// <summary>
    /// Get groups with backup superblocks and group descriptor tables.
    /// </summary>
    public static IEnumerable<uint> GetBackupGroups(ExtVolume volume)
    {
        for (var group = 1U; group < volume.GroupCount; group++)
        {
            if (volume.HasSuper(group))
            {
                yield return group;
            }
        }
    }

    /// <summary>
    /// Group descriptor has block bitmap, inode bitmap and inode table inside file system, which don't overlap
    /// superblocks and group descriptor tables. Without flex_bg feature they must be inside group.
    /// </summary>
    public static bool IsValidLocation(ExtVolume volume, uint group, ExtGroupDescriptor descriptor)
    {
        long first = volume.FirstDataBlock;
        var end = volume.BlocksCount;
        if (!volume.SuperBlock.HasIncompat(ExtFeatures.IncompatFlexBg))
        {
            first = volume.GetGroupFirstBlock(group);
            end = first + volume.GetGroupBlocks(group, volume.BlocksCount);
        }

        bool IsValid(long block, long blocks) =>
            block >= first && block + blocks <= end && !OverlapsSuperBlocks(volume, block, blocks);

        return IsValid(descriptor.BlockBitmap, 1) && IsValid(descriptor.InodeBitmap, 1) &&
               IsValid(descriptor.InodeTable, volume.InodeBlocksPerGroup);
    }

    /// <summary>
    /// Blocks overlap superblock, group descriptor table or reserved group descriptor table blocks of a group.
    /// </summary>
    private static bool OverlapsSuperBlocks(ExtVolume volume, long block, long blocks)
    {
        var firstGroup = (uint)((block - volume.FirstDataBlock) / volume.BlocksPerGroup);
        var lastGroup = (uint)((block + blocks - 1 - volume.FirstDataBlock) / volume.BlocksPerGroup);
        for (var group = firstGroup; group <= lastGroup && group < volume.GroupCount; group++)
        {
            var superBlocks = volume.GetSuperBlocks(group, volume.DescriptorBlocks,
                volume.SuperBlock.ReservedGdtBlocks);
            var start = volume.GetGroupFirstBlock(group);
            if (superBlocks > 0 && block < start + superBlocks && block + blocks > start)
            {
                return true;
            }
        }

        return false;
    }

    private static void ClearUninit(ExtVolume volume, ExtGroupDescriptor descriptor)
    {
        if (!volume.HasGroupDescCsum)
        {
            return;
        }

        descriptor.Flags = (ushort)(descriptor.Flags &
                                    ~(ExtGroupDescriptor.FlagBlockUninit | ExtGroupDescriptor.FlagInodeUninit));
        descriptor.ItableUnused = 0;
    }

    private static long GetLimit(Stream stream, long offset, long size)
    {
        var available = Math.Max(0, stream.Length - offset);
        return size > 0 ? Math.Min(size, available) : available;
    }

    private static async Task<ExtSuperBlock> TryReadSuperBlock(Stream stream, long offset, long position,
        long limit, CancellationToken token)
    {
        if (position + ExtSuperBlock.Size > limit)
        {
            return null;
        }

        try
        {
            var data = new byte[ExtSuperBlock.Size];
            stream.Seek(offset + position, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(data, token);
            return new ExtSuperBlock(data);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>
    /// Find backup superblock in group 1, 3, 5, 7 or 9 trying block sizes from 1 KB to 64 KB and blocks per group
    /// from 8 times block size down to 256 blocks.
    /// </summary>
    private static async Task<(ExtSuperBlock SuperBlock, uint Group)?> FindBackupSuperBlock(Stream stream,
        long offset, long limit, CancellationToken token)
    {
        for (var logBlockSize = 0U; logBlockSize <= 6; logBlockSize++)
        {
            var blockSize = 1024L << (int)logBlockSize;
            var firstDataBlock = blockSize == 1024 ? 1L : 0L;
            for (var blocksPerGroup = blockSize * 8; blocksPerGroup >= 256; blocksPerGroup /= 2)
            {
                foreach (var group in BackupSearchGroups)
                {
                    var position = (firstDataBlock + group * blocksPerGroup) * blockSize;
                    if (position + ExtSuperBlock.Size > limit)
                    {
                        break;
                    }

                    var superBlock = await TryReadSuperBlock(stream, offset, position, limit, token);
                    if (superBlock == null || superBlock.Magic != ExtSuperBlock.MagicValue ||
                        superBlock.LogBlockSize != logBlockSize || superBlock.BlocksPerGroup != blocksPerGroup ||
                        (superBlock.BlockGroupNumber != group && superBlock.BlockGroupNumber != 0) ||
                        ExtVolume.CheckLayout(superBlock).IsFaulted ||
                        (superBlock.HasMetadataCsum && superBlock.Checksum != superBlock.CalculateChecksum()))
                    {
                        continue;
                    }

                    return (superBlock, group);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Read group descriptor table in group. Returns null, if it can't be read.
    /// </summary>
    private static async Task<List<ExtGroupDescriptor>> TryReadDescriptors(ExtVolume volume, uint group,
        long limit, CancellationToken token)
    {
        var block = GetDescriptorTableBlock(volume, group);
        if ((block + volume.DescriptorBlocks) * volume.BlockSize > limit)
        {
            return null;
        }

        try
        {
            var data = await volume.ReadBlocks(block, volume.DescriptorBlocks, token);
            var descriptorSize = volume.DescriptorSize;
            var descriptors = new List<ExtGroupDescriptor>((int)volume.GroupCount);
            for (var i = 0; i < volume.GroupCount; i++)
            {
                descriptors.Add(new ExtGroupDescriptor(data.AsSpan(i * descriptorSize, descriptorSize).ToArray()));
            }

            return descriptors;
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }
    }

    /// <summary>
    /// Find valid group descriptor for group in backup group descriptor tables.
    /// </summary>
    private static async Task<ExtGroupDescriptor> FindBackupDescriptor(ExtVolume volume, uint group,
        uint sourceGroup, long limit, Dictionary<uint, List<ExtGroupDescriptor>> backupTables,
        CancellationToken token)
    {
        foreach (var backupGroup in GetBackupGroups(volume).Prepend(0U).Where(x => x != sourceGroup)
                     .Take(MaxBackupTables))
        {
            if (!backupTables.TryGetValue(backupGroup, out var descriptors))
            {
                descriptors = await TryReadDescriptors(volume, backupGroup, limit, token);
                backupTables[backupGroup] = descriptors;
            }

            var descriptor = descriptors?[(int)group];
            if (descriptor != null && IsValidLocation(volume, group, descriptor) &&
                (!volume.HasGroupDescCsum ||
                 descriptor.Checksum == volume.CalculateGroupChecksum(group, descriptor)))
            {
                return descriptor.Copy();
            }
        }

        return null;
    }
}

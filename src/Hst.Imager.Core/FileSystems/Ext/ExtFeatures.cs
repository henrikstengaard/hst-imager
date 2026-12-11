using System.Collections.Generic;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Ext feature flags in superblock and features supported for moving and resizing ext file systems.
/// </summary>
public static class ExtFeatures
{
    public const uint CompatDirPrealloc = 0x1;
    public const uint CompatImagicInodes = 0x2;
    public const uint CompatHasJournal = 0x4;
    public const uint CompatExtAttr = 0x8;
    public const uint CompatResizeInode = 0x10;
    public const uint CompatDirIndex = 0x20;
    public const uint CompatLazyBg = 0x40;
    public const uint CompatExcludeInode = 0x80;
    public const uint CompatExcludeBitmap = 0x100;
    public const uint CompatSparseSuper2 = 0x200;
    public const uint CompatFastCommit = 0x400;
    public const uint CompatStableInodes = 0x800;
    public const uint CompatOrphanFile = 0x1000;

    public const uint IncompatCompression = 0x1;
    public const uint IncompatFileType = 0x2;
    public const uint IncompatRecover = 0x4;
    public const uint IncompatJournalDev = 0x8;
    public const uint IncompatMetaBg = 0x10;
    public const uint IncompatExtents = 0x40;
    public const uint Incompat64Bit = 0x80;
    public const uint IncompatMmp = 0x100;
    public const uint IncompatFlexBg = 0x200;
    public const uint IncompatEaInode = 0x400;
    public const uint IncompatDirData = 0x1000;
    public const uint IncompatCsumSeed = 0x2000;
    public const uint IncompatLargeDir = 0x4000;
    public const uint IncompatInlineData = 0x8000;
    public const uint IncompatEncrypt = 0x10000;
    public const uint IncompatCasefold = 0x20000;

    public const uint RoCompatSparseSuper = 0x1;
    public const uint RoCompatLargeFile = 0x2;
    public const uint RoCompatBtreeDir = 0x4;
    public const uint RoCompatHugeFile = 0x8;
    public const uint RoCompatGdtCsum = 0x10;
    public const uint RoCompatDirNlink = 0x20;
    public const uint RoCompatExtraIsize = 0x40;
    public const uint RoCompatHasSnapshot = 0x80;
    public const uint RoCompatQuota = 0x100;
    public const uint RoCompatBigAlloc = 0x200;
    public const uint RoCompatMetadataCsum = 0x400;
    public const uint RoCompatReplica = 0x800;
    public const uint RoCompatReadOnly = 0x1000;
    public const uint RoCompatProject = 0x2000;
    public const uint RoCompatSharedBlocks = 0x4000;
    public const uint RoCompatVerity = 0x8000;
    public const uint RoCompatOrphanPresent = 0x10000;

    /// <summary>
    /// Compatible features supported for moving and resizing.
    /// </summary>
    public const uint SupportedCompat = CompatDirPrealloc | CompatImagicInodes | CompatHasJournal | CompatExtAttr |
                                        CompatResizeInode | CompatDirIndex | CompatFastCommit |
                                        CompatStableInodes | CompatOrphanFile;

    /// <summary>
    /// Incompatible features supported for moving and resizing.
    /// </summary>
    public const uint SupportedIncompat = IncompatFileType | IncompatExtents | Incompat64Bit | IncompatFlexBg |
                                          IncompatCsumSeed | IncompatLargeDir | IncompatEncrypt |
                                          IncompatCasefold;

    /// <summary>
    /// Read-only compatible features supported for moving and resizing.
    /// </summary>
    public const uint SupportedRoCompat = RoCompatSparseSuper | RoCompatLargeFile | RoCompatHugeFile |
                                          RoCompatGdtCsum | RoCompatDirNlink | RoCompatExtraIsize |
                                          RoCompatQuota | RoCompatMetadataCsum | RoCompatProject |
                                          RoCompatVerity;

    private static readonly Dictionary<uint, string> CompatNames = new()
    {
        { CompatDirPrealloc, "dir_prealloc" },
        { CompatImagicInodes, "imagic_inodes" },
        { CompatHasJournal, "has_journal" },
        { CompatExtAttr, "ext_attr" },
        { CompatResizeInode, "resize_inode" },
        { CompatDirIndex, "dir_index" },
        { CompatLazyBg, "lazy_bg" },
        { CompatExcludeInode, "exclude_inode" },
        { CompatExcludeBitmap, "exclude_bitmap" },
        { CompatSparseSuper2, "sparse_super2" },
        { CompatFastCommit, "fast_commit" },
        { CompatStableInodes, "stable_inodes" },
        { CompatOrphanFile, "orphan_file" }
    };

    private static readonly Dictionary<uint, string> IncompatNames = new()
    {
        { IncompatCompression, "compression" },
        { IncompatFileType, "filetype" },
        { IncompatRecover, "needs_recovery" },
        { IncompatJournalDev, "journal_dev" },
        { IncompatMetaBg, "meta_bg" },
        { IncompatExtents, "extent" },
        { Incompat64Bit, "64bit" },
        { IncompatMmp, "mmp" },
        { IncompatFlexBg, "flex_bg" },
        { IncompatEaInode, "ea_inode" },
        { IncompatDirData, "dirdata" },
        { IncompatCsumSeed, "metadata_csum_seed" },
        { IncompatLargeDir, "large_dir" },
        { IncompatInlineData, "inline_data" },
        { IncompatEncrypt, "encrypt" },
        { IncompatCasefold, "casefold" }
    };

    private static readonly Dictionary<uint, string> RoCompatNames = new()
    {
        { RoCompatSparseSuper, "sparse_super" },
        { RoCompatLargeFile, "large_file" },
        { RoCompatBtreeDir, "btree_dir" },
        { RoCompatHugeFile, "huge_file" },
        { RoCompatGdtCsum, "uninit_bg" },
        { RoCompatDirNlink, "dir_nlink" },
        { RoCompatExtraIsize, "extra_isize" },
        { RoCompatHasSnapshot, "snapshot" },
        { RoCompatQuota, "quota" },
        { RoCompatBigAlloc, "bigalloc" },
        { RoCompatMetadataCsum, "metadata_csum" },
        { RoCompatReplica, "replica" },
        { RoCompatReadOnly, "read-only" },
        { RoCompatProject, "project" },
        { RoCompatSharedBlocks, "shared_blocks" },
        { RoCompatVerity, "verity" },
        { RoCompatOrphanPresent, "orphan_present" }
    };

    /// <summary>
    /// Get names of compatible, incompatible and read-only compatible features set in flags.
    /// </summary>
    public static IEnumerable<string> GetNames(uint compat, uint incompat, uint roCompat)
    {
        foreach (var name in GetNames(compat, CompatNames, "compat"))
        {
            yield return name;
        }

        foreach (var name in GetNames(incompat, IncompatNames, "incompat"))
        {
            yield return name;
        }

        foreach (var name in GetNames(roCompat, RoCompatNames, "ro_compat"))
        {
            yield return name;
        }
    }

    private static IEnumerable<string> GetNames(uint flags, Dictionary<uint, string> names, string kind)
    {
        for (var bit = 0; bit < 32; bit++)
        {
            var flag = 1U << bit;
            if ((flags & flag) == 0)
            {
                continue;
            }

            yield return names.TryGetValue(flag, out var name) ? name : $"{kind}_0x{flag:x}";
        }
    }
}

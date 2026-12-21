using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ext.Doctor;

/// <summary>
/// Check journal and orphan inodes.
/// </summary>
public partial class ExtDoctor
{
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
}

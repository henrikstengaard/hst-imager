using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// Checking boot sectors and FS info sector.
/// </summary>
public partial class Fat32Doctor
{
    private async Task CheckBootSectors()
    {
        if (!_volume.BootSectorValid)
        {
            AddIssue("BootSector", 0, null,
                $"Boot sector is invalid, backup boot sector at sector {_volume.BackupBootSector} is valid");
            if (_repair)
            {
                // boot sector, file system info sector and boot code are restored from their backups
                var count = Math.Min(3, Math.Max(1, Layout.ReservedSectors - _volume.BackupBootSector));
                var backup = await _volume.ReadSectors(_volume.BackupBootSector, count, CancellationToken.None);
                await _volume.WriteSectors(0, backup);
                _result.Written = true;
            }

            return;
        }

        if (_volume.BackupBootSector == 0)
        {
            AddIssue("BackupBootSector", 0, null, "File system doesn't have a backup boot sector", true, false);
            return;
        }

        if (!_volume.BackupBootSectorValid)
        {
            AddIssue("BackupBootSector", (uint)_volume.BackupBootSector, null,
                $"Backup boot sector at sector {_volume.BackupBootSector} is invalid", true);
        }
        else if (!_volume.BootSector.AsSpan().SequenceEqual(_volume.BackupBootSectorBytes))
        {
            AddIssue("BackupBootSector", (uint)_volume.BackupBootSector, null,
                $"Backup boot sector at sector {_volume.BackupBootSector} is different from boot sector", true);
        }
        else
        {
            return;
        }

        if (_repair)
        {
            await _volume.WriteSectors(_volume.BackupBootSector, _volume.BootSector);
            _result.Written = true;
        }
    }

    /// <summary>
    /// Check free cluster count in file system info sector and its backup. Repair writes file system info sectors
    /// with free cluster count and next free cluster from file allocation table.
    /// </summary>
    private async Task CheckFsInfo(CancellationToken token)
    {
        // check compares with file allocation table on disk, as changes are only simulated by check. repair
        // compares with repaired file allocation table, which is written to disk
        var freeClusters = _repair ? CountFreeClusters() : _diskFreeClusters;
        var nextFree = uint.MaxValue;
        for (var cluster = 2U; cluster <= _volume.MaxCluster && nextFree == uint.MaxValue; cluster++)
        {
            if (IsFree(cluster))
            {
                nextFree = cluster;
            }
        }

        var fsInfoSector = Layout.FsInfoSector;
        if (fsInfoSector <= 0 || fsInfoSector >= Layout.ReservedSectors)
        {
            AddIssue("FsInfo", 0, null, $"File system info sector {fsInfoSector} is invalid", true, false);
            return;
        }

        var sectors = new List<(int Sector, string Name)> { (fsInfoSector, "File system info sector") };
        if (_volume.BackupBootSector > 0 && _volume.BackupBootSector + fsInfoSector < Layout.ReservedSectors)
        {
            sectors.Add((_volume.BackupBootSector + fsInfoSector, "Backup file system info sector"));
        }

        foreach (var (sector, name) in sectors)
        {
            // boot sector repair restores file system info sector from backup, so it's read after repair
            var bytes = await _volume.ReadSectors(sector, 1, token);
            var span = bytes.AsSpan();
            var isValid = BinaryPrimitives.ReadUInt32LittleEndian(span) == 0x41615252 &&
                          BinaryPrimitives.ReadUInt32LittleEndian(span[0x1e4..]) == 0x61417272;
            var storedFree = BinaryPrimitives.ReadUInt32LittleEndian(span[0x1e8..]);
            var storedNextFree = BinaryPrimitives.ReadUInt32LittleEndian(span[0x1ec..]);

            if (!isValid)
            {
                AddIssue("FsInfo", (uint)sector, null, $"{name} at sector {sector} is invalid", true);
            }
            else if (storedFree != freeClusters && storedFree != uint.MaxValue)
            {
                AddIssue("FreeClusterCount", (uint)sector, null,
                    $"{name} has free cluster count {(storedFree == uint.MaxValue ? "unknown" : storedFree)}, file allocation table has {freeClusters} free clusters",
                    true);
            }
            else if (storedNextFree != uint.MaxValue && storedNextFree > _volume.MaxCluster)
            {
                AddIssue("NextFreeCluster", (uint)sector, null,
                    $"{name} has invalid next free cluster {storedNextFree}", true);
            }
            else
            {
                continue;
            }

            if (!_repair)
            {
                continue;
            }

            if (!isValid)
            {
                Array.Clear(bytes);
                BinaryPrimitives.WriteUInt32LittleEndian(span, 0x41615252);
                BinaryPrimitives.WriteUInt32LittleEndian(span[0x1e4..], 0x61417272);
                BinaryPrimitives.WriteUInt32LittleEndian(span[0x1fc..], 0xAA550000);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(span[0x1e8..], freeClusters);
            BinaryPrimitives.WriteUInt32LittleEndian(span[0x1ec..], nextFree);
            await _volume.WriteSectors(sector, bytes);
            _result.Written = true;
        }
    }

    private uint CountFreeClusters()
    {
        var freeClusters = 0U;
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            if (IsFree(cluster))
            {
                freeClusters++;
            }
        }

        return freeClusters;
    }
}

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Checking boot sectors and MFT mirror.
/// </summary>
public partial class NtfsDoctor
{
    private void CheckBootSectors()
    {
        var sector = _volume.BackupBootSectorOffset / Volume.BootSector.BytesPerSector;
        if (!_volume.BootSectorValid)
        {
            AddIssue("BootSector", 0, null, $"Boot sector is invalid, backup boot sector at sector {sector} is valid");
            _bootSectorRepair = _volume.BackupBootSectorBytes;
            _bootSectorRepairOffset = 0;
            return;
        }

        if (_volume.BackupBootSectorBytes == null)
        {
            AddIssue("BackupBootSector", sector, null,
                $"Backup boot sector at sector {sector} is outside of partition", canFix: false);
            return;
        }

        if (!_volume.BackupBootSectorValid)
        {
            AddIssue("BackupBootSector", sector, null, $"Backup boot sector at sector {sector} is invalid");
        }
        else if (!_volume.BootSectorBytes.AsSpan().SequenceEqual(_volume.BackupBootSectorBytes))
        {
            AddIssue("BackupBootSector", sector, null,
                $"Backup boot sector at sector {sector} is different from boot sector");
        }
        else
        {
            return;
        }

        _bootSectorRepair = _volume.BootSectorBytes;
        _bootSectorRepairOffset = _volume.BackupBootSectorOffset;
    }

    /// <summary>
    /// Compare records in MFT mirror with records in MFT. Valid copy of each record is used for checking and is
    /// written to the other, if they are different or one of them is damaged.
    /// </summary>
    private async Task CheckMftMirror(CancellationToken token)
    {
        var count = Math.Max(NtfsVolume.MinMirrorRecords, Volume.MftMirrorRecordCount);
        for (var number = 0; number < count && number < Volume.MftRecordCount; number++)
        {
            var primary = await Volume.ReadRecordBytes(number, token);
            var mirror = await Volume.ReadMirrorRecordBytes(number, token);
            var primaryRecord = NtfsFileRecord.Parse(number, (byte[])primary.Clone());
            var mirrorRecord = NtfsFileRecord.Parse(number, (byte[])mirror.Clone());

            if (primaryRecord.IsFaulted && mirrorRecord.IsFaulted)
            {
                // record scan reports record as damaged
                continue;
            }

            if (primaryRecord.IsFaulted)
            {
                AddIssue("MftMirror", number, null,
                    $"MFT record {number} is damaged ({primaryRecord.Error.Message}), valid copy in MFT mirror is restored");
                _recordCopies.Add((number, mirror, false));
                _resolvedRecords[number] = mirror;
                continue;
            }

            if (mirrorRecord.IsFaulted)
            {
                AddIssue("MftMirror", number, null, $"MFT mirror record {number} is damaged");
                _recordCopies.Add((number, primary, true));
                continue;
            }

            if (!primaryRecord.Value.Bytes.AsSpan().SequenceEqual(mirrorRecord.Value.Bytes))
            {
                AddIssue("MftMirror", number, null, $"MFT mirror record {number} is different from MFT record");
                _recordCopies.Add((number, primary, true));
            }
        }
    }
}

using System;
using System.Buffers.Binary;
using System.Linq;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// Checking main and backup boot regions and volume flags.
/// </summary>
public partial class ExFatDoctor
{
    /// <summary>
    /// Compare boot regions skipping volume flags and percent in use, which are not included in boot checksum and
    /// can be different in backup boot region.
    /// </summary>
    private static bool AreBootRegionsEqual(byte[] main, byte[] backup)
    {
        if (main.Length != backup.Length)
        {
            return false;
        }

        for (var i = 0; i < main.Length; i++)
        {
            if (i is 106 or 107 or 112)
            {
                continue;
            }

            if (main[i] != backup[i])
            {
                return false;
            }
        }

        return true;
    }

    private async Task CheckBootRegions()
    {
        var bytesPerSector = Layout.BytesPerSector;
        if (!_volume.MainBootRegionValid)
        {
            if (_volume.BackupBootRegionValid)
            {
                AddIssue("BootSector", 0, null,
                    $"Main boot region is invalid, backup boot region at sector {ExFatBootSector.BootRegionSectors} is valid");
                if (_repair)
                {
                    await _volume.WriteSectors(0, _volume.BackupBootRegion);
                    _result.Written = true;
                }

                return;
            }

            AddIssue("BootChecksum", 0, null, "Main and backup boot regions have invalid boot checksums");
            if (_repair)
            {
                var region = _volume.MainBootRegion.ToArray();
                var checksum = ExFatFormatter.CalculateBootChecksum(region, bytesPerSector);
                for (var i = 11 * bytesPerSector; i < 12 * bytesPerSector; i += 4)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(region.AsSpan(i), checksum);
                }

                await _volume.WriteSectors(0, region);
                await _volume.WriteSectors(ExFatBootSector.BootRegionSectors, region);
                _result.Written = true;
            }

            return;
        }

        if (!_volume.BackupBootRegionValid)
        {
            AddIssue("BackupBootRegion", ExFatBootSector.BootRegionSectors, null,
                $"Backup boot region at sector {ExFatBootSector.BootRegionSectors} is invalid", true);
        }
        else if (!AreBootRegionsEqual(_volume.MainBootRegion, _volume.BackupBootRegion))
        {
            AddIssue("BackupBootRegion", ExFatBootSector.BootRegionSectors, null,
                $"Backup boot region at sector {ExFatBootSector.BootRegionSectors} is different from main boot region",
                true);
        }
        else
        {
            return;
        }

        if (_repair)
        {
            await _volume.WriteSectors(ExFatBootSector.BootRegionSectors, _volume.MainBootRegion);
            _result.Written = true;
        }
    }

    private void CheckVolumeFlags()
    {
        var flags = _volume.BootSector.VolumeFlags;
        if ((flags & ExFatBootSector.VolumeFlagVolumeDirty) != 0)
        {
            AddInfo("VolumeDirty", "File system is marked dirty, as it wasn't cleanly unmounted");
        }

        if ((flags & 0x4) != 0)
        {
            AddInfo("MediaFailure", "File system is marked with media failure, as bad sectors were found");
        }
    }
}

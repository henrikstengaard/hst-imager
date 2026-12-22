using System;
using System.Linq;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// Checking allocation bitmap and percent in use.
/// </summary>
public partial class ExFatDoctor
{
    /// <summary>
    /// Rebuild allocation bitmap from clusters used. Clusters allocated, which are not used by any file or directory
    /// and are not bad, are lost clusters, which are freed.
    /// </summary>
    private void CheckAllocationBitmap()
    {
        _log("Checking allocation bitmap");

        _newBitmap = _bitmap.ToArray();
        long lostClusters = 0;
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            var index = cluster - 2;
            var mask = (byte)(1 << (int)(index % 8));
            if (_owned[(int)cluster])
            {
                _newBitmap[index / 8] |= mask;
                continue;
            }

            if (!IsAllocated(cluster) || _fat[cluster] == ExFatDoctorVolume.BadCluster)
            {
                continue;
            }

            lostClusters++;
            _newBitmap[index / 8] &= (byte)~mask;
        }

        _result.Stats.LostClusters = lostClusters;
        if (lostClusters > 0)
        {
            AddIssue("LostClusters", 0, null,
                $"{lostClusters} cluster(s) are allocated in allocation bitmap, but not used by any directory or file. Lost clusters are freed");
        }
    }

    private long CountAllocated(byte[] bitmap)
    {
        long count = 0;
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            var index = cluster - 2;
            if ((bitmap[index / 8] & (1 << (int)(index % 8))) != 0)
            {
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Check percent in use in boot sector with allocation bitmap. Percent in use 0xff means not available. A
    /// difference of 1 percent is allowed due to rounding.
    /// </summary>
    private void CheckPercentInUse()
    {
        var allocated = CountAllocated(_newBitmap);
        _percentInUse = (byte)(allocated * 100 / Layout.ClusterCount);
        var stored = _volume.BootSector.PercentInUse;
        if (stored != 0xff && Math.Abs(stored - _percentInUse) > 1)
        {
            AddIssue("PercentInUse", 0, null,
                $"Boot sector has percent in use {stored}, allocation bitmap has {_percentInUse} percent of clusters in use",
                true);
            _updatePercentInUse = true;
        }
        else if (stored != 0xff && !_newBitmap.AsSpan().SequenceEqual(_bitmap))
        {
            // percent in use is updated, when allocation bitmap is changed
            _updatePercentInUse = stored != _percentInUse;
        }
    }
}

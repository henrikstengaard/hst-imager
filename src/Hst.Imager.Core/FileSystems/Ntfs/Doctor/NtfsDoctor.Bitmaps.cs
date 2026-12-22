using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Checking MFT bitmap and cluster bitmap.
/// </summary>
public partial class NtfsDoctor
{
    /// <summary>
    /// Check MFT bitmap in $MFT, which has a bit set for each MFT record in use.
    /// </summary>
    private async Task CheckMftBitmap(CancellationToken token)
    {
        var fileResult = await _volume.ReadFile(NtfsSystemFile.Mft, token);
        if (fileResult.IsFaulted)
        {
            AddIssue("MftBitmap", 0, null, $"MFT bitmap can't be read: {fileResult.Error.Message}", canFix: false);
            return;
        }

        var dataResult = await _volume.ReadAttributeData(fileResult.Value, NtfsAttributeType.Bitmap, string.Empty,
            token);
        if (dataResult.IsFaulted || dataResult.Value == null)
        {
            AddIssue("MftBitmap", 0, null,
                $"MFT bitmap can't be read: {(dataResult.IsFaulted ? dataResult.Error.Message : "$MFT doesn't have a bitmap")}",
                canFix: false);
            return;
        }

        _mftBitmap = dataResult.Value;
        var bitmap = new NtfsClusterBitmap(_mftBitmap);
        var bits = _mftBitmap.LongLength * 8;
        for (long number = 0; number < _states.LongLength; number++)
        {
            var marked = number < bits && bitmap.IsUsed(number);
            if (!marked && IsInUse(number))
            {
                var canFix = number < bits;
                AddIssue("MftBitmap", number, GetPath(number),
                    $"MFT record {number} is in use, but is marked free in MFT bitmap", canFix: canFix);
                if (canFix)
                {
                    bitmap.Set(number, true);
                    _mftBitmapChanged = true;
                }
            }
            else if (marked && number >= FirstUserRecord && _states[number] is StateFree or StateEmpty)
            {
                AddIssue("MftBitmap", number, null, $"MFT record {number} is free, but is marked in use in MFT bitmap",
                    warning: true);
                bitmap.Set(number, false);
                _mftBitmapChanged = true;
            }
        }
    }

    /// <summary>
    /// Check cluster bitmap in $Bitmap against clusters used by non-resident attributes. Clusters in use marked free
    /// are errors, as they can be allocated again. Free clusters marked in use are warnings, as only space is lost.
    /// </summary>
    private async Task CheckClusterBitmap(CancellationToken token)
    {
        Hst.Core.Result<(NtfsFileRecord Record, NtfsClusterBitmap Bitmap)> bitmapResult;
        try
        {
            bitmapResult = await Volume.ReadBitmap(token);
        }
        catch (IOException e)
        {
            bitmapResult = new Hst.Core.Result<(NtfsFileRecord, NtfsClusterBitmap)>(new Hst.Core.Error(e.Message));
        }

        if (bitmapResult.IsFaulted)
        {
            AddIssue("ClusterBitmap", 0, null, $"Cluster bitmap can't be read: {bitmapResult.Error.Message}",
                canFix: false);
            return;
        }

        var bitmap = bitmapResult.Value.Bitmap;
        _clusterBitmap = bitmap.Bytes;
        var clusterCount = Volume.ClusterCount;
        var owned = _owned.Bytes;

        long rangeStart = -1;
        var rangeUsed = false;
        for (long cluster = 0; cluster <= clusterCount; cluster++)
        {
            bool isUsed = false, isMarked = false, differs = false;
            if (cluster < clusterCount)
            {
                // skip bytes of 8 clusters, which are the same in both bitmaps
                if ((cluster & 7) == 0 && cluster + 8 <= clusterCount && rangeStart < 0 &&
                    owned[cluster >> 3] == bitmap.Bytes[cluster >> 3])
                {
                    cluster += 7;
                    continue;
                }

                isUsed = _owned.IsUsed(cluster);
                isMarked = bitmap.IsUsed(cluster);
                differs = isUsed != isMarked;
            }

            if (rangeStart >= 0 && (!differs || isUsed != rangeUsed))
            {
                AddClusterBitmapIssue(bitmap, rangeStart, cluster - rangeStart, rangeUsed);
                rangeStart = -1;
            }

            if (differs && rangeStart < 0)
            {
                rangeStart = cluster;
                rangeUsed = isUsed;
            }
        }
    }

    private void AddClusterBitmapIssue(NtfsClusterBitmap bitmap, long start, long count, bool used)
    {
        var clusters = count == 1 ? $"Cluster {start}" : $"Clusters {start}-{start + count - 1}";
        if (used)
        {
            AddIssue("ClusterBitmap", start, null, $"{clusters} in use, but marked free in cluster bitmap");
            bitmap.Set(start, count, true);
            _clusterBitmapChanged = true;
            return;
        }

        // clusters used by damaged records are unknown, so free clusters are only freed, if all records are valid
        AddIssue("ClusterBitmap", start, null, $"{clusters} free, but marked in use in cluster bitmap", warning: true,
            canFix: !_clustersUnknown);
        if (!_clustersUnknown)
        {
            bitmap.Set(start, count, false);
            _clusterBitmapChanged = true;
        }
    }
}

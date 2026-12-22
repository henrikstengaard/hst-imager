using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Reading file system state: boot sector, MFT records, cluster bitmap and attribute extents.
/// </summary>
public static partial class NtfsResizer
{
    /// <summary>
    /// Read state of file system: cluster bitmap and non-resident attribute extents of all MFT records. Volume is
    /// checked for being dirty, hibernated or having an unclean log file, and clusters used by attributes are
    /// checked against cluster bitmap.
    /// </summary>
    private static async Task<Result<State>> ReadState(Stream stream, long offset,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token)
    {
        const string stage = "Checking file system";
        progress?.Report(new FileSystemResizeProgress(stage, 0, 0));

        var volumeResult = await NtfsVolume.Open(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            return new Result<State>(volumeResult.Error);
        }

        var volume = volumeResult.Value;
        var safetyResult = await NtfsSafety.CheckVolume(volume, token);
        if (safetyResult.IsFaulted)
        {
            return new Result<State>(safetyResult.Error);
        }

        var bitmapResult = await volume.ReadBitmap(token);
        if (bitmapResult.IsFaulted)
        {
            return new Result<State>(bitmapResult.Error);
        }

        var (bitmapRecord, bitmap) = bitmapResult.Value;
        var clusterCount = volume.ClusterCount;
        var extents = new List<AttributeExtent>();
        var used = new NtfsClusterBitmap(clusterCount);
        var hasShadowCopies = false;
        NtfsFileRecord badClustersRecord = null;

        var mftBytes = volume.MftRecordCount * volume.RecordSize;
        var recordProgress = progress == null
            ? null
            : new Progress<long>(bytes => progress.Report(new FileSystemResizeProgress(stage, bytes, mftBytes)));
        await foreach (var recordResult in volume.EnumerateRecords(recordProgress, token))
        {
            if (recordResult.IsFaulted)
            {
                return new Result<State>(new Error(
                    $"{recordResult.Error.Message}. Run chkdsk /f on Windows to repair file system and try again"));
            }

            var record = recordResult.Value;
            var hibernationResult = await NtfsSafety.CheckHibernationFile(volume, record, token);
            if (hibernationResult.IsFaulted)
            {
                return new Result<State>(hibernationResult.Error);
            }

            hasShadowCopies |= HasFileName(record, ShadowCopyGuid);
            if (record.Number == NtfsSystemFile.BadClusters)
            {
                badClustersRecord = record;
            }

            foreach (var attribute in record.Attributes.Where(x => x.IsNonResident))
            {
                foreach (var run in attribute.Runs.Where(x => !x.IsSparse))
                {
                    var lcn = run.Lcn.Value;
                    if (lcn + run.Length > clusterCount)
                    {
                        return new Result<State>(new Error(
                            $"MFT record {record.Number} uses clusters {lcn}-{lcn + run.Length - 1} outside of file system with {clusterCount} clusters. Run chkdsk /f on Windows to repair file system and try again"));
                    }

                    for (var cluster = lcn; cluster < lcn + run.Length; cluster++)
                    {
                        if (used.IsUsed(cluster))
                        {
                            return new Result<State>(new Error(
                                $"Cluster {cluster} is used more than once, last by MFT record {record.Number}. Run chkdsk /f on Windows to repair file system and try again"));
                        }

                        if (!bitmap.IsUsed(cluster))
                        {
                            return new Result<State>(new Error(
                                $"Cluster {cluster} used by MFT record {record.Number} is marked free in cluster bitmap. Run chkdsk /f on Windows to repair file system and try again"));
                        }

                        used.Set(cluster, true);
                    }
                }

                extents.Add(new AttributeExtent(record.Number, attribute.Id, attribute.Type, attribute.Name,
                    attribute.IsCompressed, attribute.Runs));
            }
        }

        var badClusters = badClustersRecord?.GetAttribute(NtfsAttributeType.Data, "$Bad");
        // windows uses non-resident sparse $bad data covering all clusters, while some formatters like discutils
        // use empty resident $bad data, which is kept as is
        if (badClusters == null || (badClusters.IsNonResident && badClusters.StartVcn != 0) ||
            (!badClusters.IsNonResident && badClusters.ValueLength != 0) ||
            badClustersRecord.GetAttribute(NtfsAttributeType.AttributeList) != null)
        {
            return new Result<State>(new Error(
                "$BadClus has unsupported layout, only $Bad data in one record is supported"));
        }

        // padding bits after last cluster in cluster bitmap are kept as set or cleared
        var paddingBits = bitmap.Length - clusterCount;
        var paddingSet = paddingBits > 0 && Enumerable.Range(0, (int)Math.Min(paddingBits, 64))
            .All(i => bitmap.IsUsed(clusterCount + i));

        return new Result<State>(new State
        {
            Volume = volume,
            Bitmap = bitmap,
            BitmapRecord = bitmapRecord,
            BitmapData = bitmapRecord.GetAttribute(NtfsAttributeType.Data),
            BadClustersRecord = badClustersRecord,
            BadClusters = badClusters,
            Extents = extents,
            HasShadowCopies = hasShadowCopies,
            PaddingSet = paddingSet
        });
    }

    private static bool HasFileName(NtfsFileRecord record, string text)
    {
        foreach (var attribute in record.Attributes.Where(x =>
                     x.Type == NtfsAttributeType.FileName && !x.IsNonResident && x.ValueLength >= 0x42))
        {
            var value = record.GetResidentValue(attribute);
            var nameLength = value[0x40];
            if (0x42 + nameLength * 2 <= value.Length &&
                Encoding.Unicode.GetString(value.Slice(0x42, nameLength * 2))
                    .Contains(text, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

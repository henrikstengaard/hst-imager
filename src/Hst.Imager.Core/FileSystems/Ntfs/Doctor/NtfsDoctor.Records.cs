using System;
using System.Buffers.Binary;
using System.Collections;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Scanning MFT file records and extension records.
/// </summary>
public partial class NtfsDoctor
{
    /// <summary>
    /// Scan all MFT records: damaged records, clusters used by non-resident attributes, which must be inside file
    /// system and not used more than once, file names and parent directories.
    /// </summary>
    private async Task ScanRecords(CancellationToken token)
    {
        var recordCount = Volume.MftRecordCount;
        _states = new byte[recordCount];
        _sequences = new ushort[recordCount];
        _directories = new BitArray((int)Math.Min(int.MaxValue, recordCount));
        _owned = new NtfsClusterBitmap(Volume.ClusterCount);

        var progress = new ActionProgress(bytes => _progress(bytes / Volume.RecordSize, recordCount));
        await foreach (var (number, diskBytes) in Volume.EnumerateRecordBytes(progress, token))
        {
            // parse applies update sequence array to bytes, so resolved records written by repair are copied
            var bytes = _resolvedRecords.TryGetValue(number, out var resolved) ? (byte[])resolved.Clone() : diskBytes;
            if (bytes.Length >= 4 && bytes[0] == 'B' && bytes[1] == 'A' && bytes[2] == 'A' && bytes[3] == 'D')
            {
                _states[number] = StateDamaged;
                _clustersUnknown = true;
                AddIssue("RecordDamaged", number, null,
                    $"MFT record {number} is damaged, incomplete multi sector write", canFix: false);
                continue;
            }

            if (!NtfsFileRecord.HasFileSignature(bytes))
            {
                continue;
            }

            var flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x16));
            _sequences[number] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x10));
            if ((flags & NtfsFileRecord.FlagInUse) == 0)
            {
                _states[number] = StateFree;
                continue;
            }

            _recordsInUse++;
            var recordResult = NtfsFileRecord.Parse(number, bytes);
            if (recordResult.IsFaulted)
            {
                _states[number] = StateDamaged;
                _clustersUnknown = true;
                AddIssue("RecordDamaged", number, null, $"{recordResult.Error.Message}", canFix: false);
                continue;
            }

            var record = recordResult.Value;
            await ScanRecord(record, token);
        }
    }

    private async Task ScanRecord(NtfsFileRecord record, CancellationToken token)
    {
        var number = record.Number;
        if (record.BaseRecord != 0)
        {
            _states[number] = StateExtension;
            _extensions.Add((number, NtfsFileReference.Parse(record.Bytes.AsSpan(0x20))));
        }
        else
        {
            _states[number] = StateBase;
            if ((record.Flags & NtfsFileRecord.FlagDirectory) != 0 && number < _directories.Length)
            {
                _directories[(int)number] = true;
            }

            var fileNames = NtfsFileName.Read(record);
            var best = NtfsFileName.GetBest(fileNames);
            if (best != null)
            {
                _names[number] = best.Name;
                _parents[number] = fileNames.Select(x => x.Parent).Distinct().ToList();
            }
        }

        if (await IsHibernated(record, token))
        {
            _repairBlocked = "Windows is hibernated or Fast Startup is enabled";
            AddIssue("Hibernated", number, GetPath(number),
                "Windows is hibernated or Fast Startup is enabled. File system can't be repaired, until Windows is shut down completely with Fast Startup disabled",
                warning: true, canFix: false);
        }

        foreach (var attribute in record.Attributes.Where(x => x.IsNonResident))
        {
            var isBad = number == NtfsSystemFile.BadClusters && attribute.Type == NtfsAttributeType.Data &&
                        attribute.Name == "$Bad";
            foreach (var run in attribute.Runs.Where(x => !x.IsSparse))
            {
                var lcn = run.Lcn.Value;
                if (lcn + run.Length > Volume.ClusterCount)
                {
                    AddIssue("RunOutOfRange", number, GetPath(number),
                        $"MFT record {number} attribute type 0x{attribute.Type:x} uses clusters {lcn}-{lcn + run.Length - 1} outside of file system with {Volume.ClusterCount} clusters",
                        canFix: false);
                    continue;
                }

                if (isBad)
                {
                    _badClusters += run.Length;
                }

                long crossLinked = 0;
                long firstCrossLinked = -1;
                for (var cluster = lcn; cluster < lcn + run.Length; cluster++)
                {
                    if (_owned.IsUsed(cluster))
                    {
                        crossLinked++;
                        if (firstCrossLinked < 0)
                        {
                            firstCrossLinked = cluster;
                        }

                        continue;
                    }

                    _owned.Set(cluster, true);
                }

                if (crossLinked > 0)
                {
                    AddIssue("CrossLinkedRun", firstCrossLinked, GetPath(number),
                        $"MFT record {number} attribute type 0x{attribute.Type:x} uses {crossLinked} cluster(s) from cluster {firstCrossLinked}, which are also used by another MFT record",
                        canFix: false);
                }
            }
        }
    }

    /// <summary>
    /// Record is an active hibernation file. Hibernation file, which can't be read, is treated as not active.
    /// </summary>
    private async Task<bool> IsHibernated(NtfsFileRecord record, CancellationToken token)
    {
        try
        {
            return (await NtfsSafety.CheckHibernationFile(Volume, record, token)).IsFaulted;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Check extension records belong to a base record in use.
    /// </summary>
    private void CheckExtensionRecords()
    {
        foreach (var (number, baseReference) in _extensions)
        {
            if (IsInUseBase(baseReference))
            {
                continue;
            }

            AddIssue("ExtensionRecord", number, null,
                $"Extension MFT record {number} belongs to MFT record {baseReference.Record}, which isn't in use",
                canFix: false);
        }
    }

    private bool IsInUseBase(NtfsFileReference reference) =>
        reference.Record >= 0 && reference.Record < _states.LongLength && _states[reference.Record] == StateBase &&
        (reference.Sequence == 0 || _sequences[reference.Record] == reference.Sequence);

    private bool IsInUse(long number) =>
        _states[number] is StateBase or StateExtension or StateDamaged;
}

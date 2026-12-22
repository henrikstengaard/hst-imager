using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Checks and repairs NTFS file systems. Repair is conservative and only restores boot sector or backup boot
/// sector, synchronizes MFT and MFT mirror and corrects MFT bitmap and cluster bitmap. Damaged MFT records,
/// cross-linked clusters and directory indexes are reported, but not repaired. When repair writes changes, log file
/// is reset and volume is marked dirty, so Windows runs chkdsk at next mount to complete repair.
/// </summary>
public partial class NtfsDoctor
{
    /// <summary>
    /// Max number of issues of same type added. Remaining issues are summarized in one issue.
    /// </summary>
    private const int MaxIssuesPerType = 50;

    /// <summary>
    /// First MFT record used for files. Records before it are reserved for system files and some of them are marked
    /// in use in MFT bitmap without being in use.
    /// </summary>
    private const long FirstUserRecord = 24;

    /// <summary>
    /// $Extend directory with system files like $ObjId, $Quota, $Reparse and $UsnJrnl.
    /// </summary>
    private const long ExtendRecord = 11;

    private const ushort VolumeFlagDirty = 0x0001;
    private const ushort RestartVolumeIsClean = 0x0002;
    private const ushort LogFileNoClient = 0xffff;
    private const int WriteChunkSize = 1024 * 1024;

    private const byte StateEmpty = 0;
    private const byte StateFree = 1;
    private const byte StateBase = 2;
    private const byte StateExtension = 3;
    private const byte StateDamaged = 4;

    private readonly NtfsDoctorVolume _volume;
    private readonly bool _repair;
    private readonly Action<string> _log;
    private readonly Action<long, long> _progress;
    private readonly NtfsDoctorResult _result = new();
    private readonly List<PendingIssue> _issues = [];

    // state of mft records found by record scan
    private byte[] _states;
    private ushort[] _sequences;
    private BitArray _directories;
    private readonly Dictionary<long, List<NtfsFileReference>> _parents = new();
    private readonly Dictionary<long, string> _names = new();
    private readonly List<(long Record, NtfsFileReference Base)> _extensions = [];
    private NtfsClusterBitmap _owned;
    private bool _clustersUnknown;
    private long _recordsInUse;
    private long _badClusters;

    // repairs, which are written at end of repair
    private readonly List<(long Number, byte[] Bytes, bool Mirror)> _recordCopies = [];
    private readonly Dictionary<long, byte[]> _resolvedRecords = new();
    private byte[] _bootSectorRepair;
    private long _bootSectorRepairOffset;
    private byte[] _mftBitmap;
    private bool _mftBitmapChanged;
    private byte[] _clusterBitmap;
    private bool _clusterBitmapChanged;
    private string _repairBlocked;

    private NtfsDoctor(NtfsDoctorVolume volume, bool repair, Action<string> log, Action<long, long> progress)
    {
        _volume = volume;
        _repair = repair;
        _log = log ?? (_ => { });
        _progress = progress ?? ((_, _) => { });
    }

    private NtfsVolume Volume => _volume.Volume;

    private class PendingIssue
    {
        public string Type { get; init; }
        public uint Block { get; init; }
        public string Path { get; init; }
        public string Message { get; init; }
        public bool Warning { get; init; }
        public bool Info { get; init; }
        public bool CanFix { get; init; }
    }

    /// <summary>
    /// Check or repair NTFS file system at offset in stream. Size of partition is used to find backup boot sector,
    /// if boot sector is damaged.
    /// </summary>
    public static async Task<NtfsDoctorResult> Run(Stream stream, long offset, long? size, NtfsDoctorMode mode,
        Action<string> log, Action<long, long> progress, CancellationToken token)
    {
        var volumeResult = await NtfsDoctorVolume.Open(stream, offset, size, token);
        if (volumeResult.IsFaulted)
        {
            var result = new NtfsDoctorResult { Failed = true };
            result.Issues.Add(new NtfsIssue("Volume", 0, null, volumeResult.Error.Message, false, false));
            return result;
        }

        var doctor = new NtfsDoctor(volumeResult.Value, mode == NtfsDoctorMode.Repair, log, progress);
        await doctor.Run(token);
        return doctor._result;
    }

    private async Task Run(CancellationToken token)
    {
        _log($"NTFS file system with {Volume.ClusterCount} clusters of {Volume.ClusterSize} bytes, {Volume.MftRecordCount} MFT records of {Volume.RecordSize} bytes");

        CheckBootSectors();
        await CheckMftMirror(token);
        await ScanRecords(token);
        CheckExtensionRecords();
        await CheckMftBitmap(token);
        await CheckClusterBitmap(token);
        await CheckDirectories(token);
        await CheckVolumeState(token);

        var applied = false;
        if (_repair && _issues.Any(x => x.CanFix))
        {
            if (_repairBlocked != null)
            {
                _log($"Repair isn't possible: {_repairBlocked}");
            }
            else
            {
                await WriteChanges(token);
                applied = true;
            }
        }

        AddIssues(applied);
        UpdateStats();
    }

    private void AddIssue(string type, long block, string path, string message, bool warning = false,
        bool canFix = true, bool info = false)
    {
        _log($"{(info ? "Info" : warning ? "Warning" : "Error")}: {message}{(path == null ? string.Empty : $" '{path}'")}");
        _issues.Add(new PendingIssue
        {
            Type = type,
            Block = (uint)Math.Clamp(block, 0, uint.MaxValue),
            Path = path,
            Message = message,
            Warning = warning,
            Info = info,
            CanFix = canFix
        });
    }

    /// <summary>
    /// Add issues to result with fixed set, if repair was applied. Max number of issues of each type are added and
    /// remaining issues are summarized.
    /// </summary>
    private void AddIssues(bool applied)
    {
        foreach (var group in _issues.GroupBy(x => x.Type))
        {
            var issues = group.ToList();
            foreach (var issue in issues.Take(MaxIssuesPerType))
            {
                _result.Issues.Add(new NtfsIssue(issue.Type, issue.Block, issue.Path, issue.Message, issue.Warning,
                    applied && issue.CanFix, issue.Info));
            }

            if (issues.Count > MaxIssuesPerType)
            {
                var first = issues[0];
                _result.Issues.Add(new NtfsIssue(group.Key, 0, null,
                    $"{issues.Count - MaxIssuesPerType} more issue(s) of type '{group.Key}', see log for details",
                    first.Warning, applied && issues.Skip(MaxIssuesPerType).All(x => x.CanFix), first.Info));
            }
        }
    }

    /// <summary>
    /// Write repairs: boot sector, MFT and MFT mirror records, MFT bitmap and cluster bitmap. Log file is reset and
    /// volume is marked dirty, so Windows doesn't replay old log records and runs chkdsk at next mount.
    /// </summary>
    private async Task WriteChanges(CancellationToken token)
    {
        if (_bootSectorRepair != null)
        {
            _log(_bootSectorRepairOffset == 0 ? "Restoring boot sector from backup boot sector" : "Writing backup boot sector");
            await _volume.WriteSector(_bootSectorRepairOffset, _bootSectorRepair);
        }

        foreach (var (number, bytes, mirror) in _recordCopies)
        {
            _log(mirror ? $"Writing MFT mirror record {number}" : $"Restoring MFT record {number} from MFT mirror");
            await Volume.WriteRecordBytes(number, bytes, mirror);
        }

        if (_mftBitmapChanged)
        {
            _log("Writing MFT bitmap");
            await WriteMftBitmap(token);
        }

        if (_clusterBitmapChanged)
        {
            _log("Writing cluster bitmap");
            var (record, _) = (await Volume.ReadBitmap(token)).Value;
            var data = record.GetAttribute(NtfsAttributeType.Data);
            await Volume.WriteData(data.Runs, 0, _clusterBitmap, 0, _clusterBitmap.Length);
        }

        await ResetLogFile(token);
        await SetVolumeDirty(token);
        await Volume.Stream.FlushAsync(token);
        _result.Written = true;
    }

    private async Task WriteMftBitmap(CancellationToken token)
    {
        var file = (await _volume.ReadFile(NtfsSystemFile.Mft, token)).Value;
        var (record, attribute) = file.GetAttributes(NtfsAttributeType.Bitmap).First();
        if (attribute.IsNonResident)
        {
            await Volume.WriteData(file.GetRuns(NtfsAttributeType.Bitmap), 0, _mftBitmap, 0, _mftBitmap.Length);
            return;
        }

        _mftBitmap.AsSpan(0, attribute.ValueLength).CopyTo(record.Bytes.AsSpan(attribute.Offset + attribute.ValueOffset));
        await Volume.WriteRecord(record);
    }

    /// <summary>
    /// Fill log file with 0xff, which Windows sees as an empty log file and initializes at next mount.
    /// </summary>
    private async Task ResetLogFile(CancellationToken token)
    {
        var recordResult = await Volume.ReadRecord(NtfsSystemFile.LogFile, token);
        var data = recordResult.IsSuccess ? recordResult.Value.GetAttribute(NtfsAttributeType.Data) : null;
        if (data is not { IsNonResident: true } ||
            data.Runs.Any(x => x.Lcn.HasValue && x.Lcn.Value + x.Length > Volume.ClusterCount))
        {
            _log("$LogFile doesn't have valid non-resident data, log file isn't reset");
            return;
        }

        _log("Resetting $LogFile");
        var buffer = new byte[WriteChunkSize];
        Array.Fill(buffer, (byte)0xff);
        for (long position = 0; position < data.DataSize; position += buffer.Length)
        {
            var count = (int)Math.Min(buffer.Length, data.DataSize - position);
            await Volume.WriteData(data.Runs, position, buffer, 0, count);
        }
    }

    private async Task SetVolumeDirty(CancellationToken token)
    {
        var recordResult = await Volume.ReadRecord(NtfsSystemFile.Volume, token);
        if (recordResult.IsFaulted)
        {
            return;
        }

        var record = recordResult.Value;
        var information = record.GetAttribute(NtfsAttributeType.VolumeInformation);
        if (information is not { IsNonResident: false } || information.ValueLength < 12)
        {
            return;
        }

        _log("Marking volume dirty, so Windows runs chkdsk at next mount");
        var flagsOffset = information.Offset + information.ValueOffset + 0x0a;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(record.Bytes.AsSpan(flagsOffset));
        BinaryPrimitives.WriteUInt16LittleEndian(record.Bytes.AsSpan(flagsOffset), (ushort)(flags | VolumeFlagDirty));
        await Volume.WriteRecord(record);
    }

    /// <summary>
    /// Get path of record from names of parent directories. Returns null, if record doesn't have a name.
    /// </summary>
    private string GetPath(long number)
    {
        if (number == NtfsSystemFile.Root)
        {
            return "/";
        }

        if (!_names.TryGetValue(number, out var name))
        {
            return null;
        }

        var parts = new List<string> { name };
        var current = number;
        for (var depth = 0; depth < 256; depth++)
        {
            if (!_parents.TryGetValue(current, out var parents) || parents.Count == 0)
            {
                break;
            }

            current = parents[0].Record;
            if (current == NtfsSystemFile.Root || !_names.TryGetValue(current, out var parentName))
            {
                break;
            }

            parts.Add(parentName);
        }

        parts.Reverse();
        return "/" + string.Join("/", parts);
    }

    /// <summary>
    /// Progress calling action directly, so progress isn't reported after doctor is done.
    /// </summary>
    private class ActionProgress(Action<long> action) : IProgress<long>
    {
        public void Report(long value) => action(value);
    }

    /// <summary>
    /// Record is in $Extend directory or one of its subdirectories.
    /// </summary>
    private bool IsInExtendDirectory(long number)
    {
        var current = number;
        for (var depth = 0; depth < 256; depth++)
        {
            if (!_parents.TryGetValue(current, out var parents) || parents.Count == 0)
            {
                return false;
            }

            current = parents[0].Record;
            if (current == ExtendRecord)
            {
                return true;
            }

            if (current == NtfsSystemFile.Root)
            {
                return false;
            }
        }

        return false;
    }

    private static string CombinePath(string path, string name) =>
        path == null ? null : path == "/" ? $"/{name}" : $"{path}/{name}";

    private void UpdateStats()
    {
        var stats = _result.Stats;
        stats.Records = Volume.MftRecordCount;
        stats.RecordsInUse = _recordsInUse;
        stats.ClusterSize = Volume.ClusterSize;
        stats.Clusters = Volume.ClusterCount;
        stats.UsedClusters = _owned.CountUsed(Volume.ClusterCount);
        stats.FreeClusters = _clusterBitmap == null
            ? 0
            : Volume.ClusterCount - new NtfsClusterBitmap(_clusterBitmap).CountUsed(Volume.ClusterCount);
        stats.BadClusters = _badClusters;

        // files and directories exclude system files and files in $Extend directory and its subdirectories
        foreach (var number in _parents.Keys)
        {
            if (number < FirstUserRecord || IsInExtendDirectory(number))
            {
                continue;
            }

            if (_directories[(int)number])
            {
                stats.Directories++;
            }
            else
            {
                stats.Files++;
            }
        }
    }
}

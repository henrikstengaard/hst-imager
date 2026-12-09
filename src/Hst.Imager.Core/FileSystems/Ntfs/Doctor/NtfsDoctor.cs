using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

public enum NtfsDoctorMode
{
    Check,
    Repair
}

/// <summary>
/// Issue found by NTFS doctor.
/// </summary>
/// <param name="Type">Type of issue, e.g. "ClusterBitmap".</param>
/// <param name="Block">MFT record, cluster or sector issue was found in, 0 if not related to one.</param>
/// <param name="Path">Path to directory or file, if issue is related to a directory or file.</param>
/// <param name="Message">Message.</param>
/// <param name="Warning">Issue is a warning, not an error.</param>
/// <param name="Fixed">Issue was fixed by repair.</param>
/// <param name="Info">Issue is information only, e.g. volume is marked dirty.</param>
public record NtfsIssue(string Type, uint Block, string Path, string Message, bool Warning, bool Fixed,
    bool Info = false);

public class NtfsDoctorStats
{
    public long Records { get; set; }
    public long RecordsInUse { get; set; }
    public int Directories { get; set; }
    public int Files { get; set; }
    public long ClusterSize { get; set; }
    public long Clusters { get; set; }
    public long UsedClusters { get; set; }
    public long FreeClusters { get; set; }
    public long BadClusters { get; set; }
}

public class NtfsDoctorResult
{
    public List<NtfsIssue> Issues { get; } = [];
    public NtfsDoctorStats Stats { get; } = new();

    /// <summary>
    /// File system couldn't be checked, e.g. no valid boot sector or MFT was found.
    /// </summary>
    public bool Failed { get; set; }

    /// <summary>
    /// Changes were written to file system by repair.
    /// </summary>
    public bool Written { get; set; }
}

/// <summary>
/// Checks and repairs NTFS file systems. Repair is conservative and only restores boot sector or backup boot
/// sector, synchronizes MFT and MFT mirror and corrects MFT bitmap and cluster bitmap. Damaged MFT records,
/// cross-linked clusters and directory indexes are reported, but not repaired. When repair writes changes, log file
/// is reset and volume is marked dirty, so Windows runs chkdsk at next mount to complete repair.
/// </summary>
public class NtfsDoctor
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

    /// <summary>
    /// Check directory indexes: index blocks must be valid, index entries must reference records in use and records
    /// in use must be listed in index of their parent directories.
    /// </summary>
    private async Task CheckDirectories(CancellationToken token)
    {
        var referenced = new BitArray(_directories.Length);
        var directories = Enumerable.Range(0, _directories.Length).Where(x => _directories[x]).ToList();
        for (var i = 0; i < directories.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            _progress(i, directories.Count);
            await CheckDirectory(directories[i], referenced, token);
        }

        foreach (var (number, parents) in _parents)
        {
            if (number == NtfsSystemFile.Root)
            {
                continue;
            }

            var invalidParent = parents.Where(x => !IsInUseBase(x) || !_directories[(int)x.Record])
                .Select(x => (NtfsFileReference?)x).FirstOrDefault();
            if (invalidParent != null)
            {
                AddIssue("ParentReference", number, GetPath(number),
                    $"MFT record {number} has parent MFT record {invalidParent.Value.Record}, which isn't a directory in use",
                    canFix: false);
                continue;
            }

            if (number < referenced.Length && !referenced[(int)number])
            {
                AddIssue("OrphanRecord", number, GetPath(number),
                    $"MFT record {number} isn't listed in index of its parent directory", canFix: false);
            }
        }
    }

    private async Task CheckDirectory(long number, BitArray referenced, CancellationToken token)
    {
        var path = GetPath(number);
        var fileResult = await _volume.ReadFile(number, token);
        if (fileResult.IsFaulted)
        {
            AddIssue("Index", number, path, $"Directory MFT record {number} can't be read: {fileResult.Error.Message}",
                canFix: false);
            return;
        }

        var file = fileResult.Value;
        var root = file.GetAttributes(NtfsAttributeType.IndexRoot, NtfsIndex.FileNameIndex).FirstOrDefault();
        if (root.Attribute is not { IsNonResident: false })
        {
            AddIssue("Index", number, path, $"Directory MFT record {number} doesn't have an index root",
                canFix: false);
            return;
        }

        var allocationResult = await _volume.ReadAttributeData(file, NtfsAttributeType.IndexAllocation,
            NtfsIndex.FileNameIndex, token);
        var bitmapResult = await _volume.ReadAttributeData(file, NtfsAttributeType.Bitmap, NtfsIndex.FileNameIndex,
            token);
        if (allocationResult.IsFaulted || bitmapResult.IsFaulted)
        {
            AddIssue("Index", number, path,
                $"Directory MFT record {number} index can't be read: {(allocationResult.IsFaulted ? allocationResult.Error.Message : bitmapResult.Error.Message)}",
                canFix: false);
            return;
        }

        var index = NtfsIndex.Read(root.Record.GetResidentValue(root.Attribute), allocationResult.Value,
            bitmapResult.Value, Volume.ClusterSize);
        foreach (var error in index.Errors)
        {
            AddIssue("Index", number, path, $"Directory MFT record {number}: {error.Message}", canFix: false);
        }

        foreach (var entry in index.Entries)
        {
            var reference = entry.Reference;
            if (!IsInUseBase(reference))
            {
                AddIssue("DanglingIndexEntry", number, CombinePath(path, entry.FileName.Name),
                    $"Index entry in directory MFT record {number} references MFT record {reference.Record}, which isn't in use",
                    canFix: false);
                continue;
            }

            if (reference.Record < referenced.Length)
            {
                referenced[(int)reference.Record] = true;
            }
        }
    }

    /// <summary>
    /// Check volume information in $Volume and restart area in $LogFile.
    /// </summary>
    private async Task CheckVolumeState(CancellationToken token)
    {
        var volumeResult = await Volume.ReadRecord(NtfsSystemFile.Volume, token);
        var information = volumeResult.IsSuccess
            ? volumeResult.Value.GetAttribute(NtfsAttributeType.VolumeInformation)
            : null;
        if (information is not { IsNonResident: false } || information.ValueLength < 12)
        {
            _repairBlocked = "$Volume doesn't have volume information";
            AddIssue("VolumeInformation", NtfsSystemFile.Volume, null, "$Volume doesn't have volume information",
                canFix: false);
        }
        else
        {
            var value = volumeResult.Value.GetResidentValue(information);
            var majorVersion = value[8];
            var minorVersion = value[9];
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(value[0x0a..]);
            if (majorVersion != 3 || minorVersion > 1)
            {
                _repairBlocked = $"NTFS version {majorVersion}.{minorVersion} isn't supported";
                AddIssue("Version", NtfsSystemFile.Volume, null,
                    $"NTFS version {majorVersion}.{minorVersion} isn't supported, file system can't be repaired",
                    warning: true, canFix: false);
            }

            if ((flags & VolumeFlagDirty) != 0)
            {
                AddIssue("VolumeDirty", NtfsSystemFile.Volume, null,
                    "Volume is marked dirty, Windows runs chkdsk at next mount", canFix: false, info: true);
            }
        }

        var logFileMessage = await CheckLogFile(token);
        if (logFileMessage != null)
        {
            AddIssue("LogFile", NtfsSystemFile.LogFile, null, logFileMessage, warning: true, canFix: false);
        }
    }

    /// <summary>
    /// Check restart area of log file. Returns message, if log file has pending transactions or is invalid.
    /// </summary>
    private async Task<string> CheckLogFile(CancellationToken token)
    {
        var recordResult = await Volume.ReadRecord(NtfsSystemFile.LogFile, token);
        var data = recordResult.IsSuccess ? recordResult.Value.GetAttribute(NtfsAttributeType.Data) : null;
        if (data is not { IsNonResident: true } || data.DataSize < 512)
        {
            return "$LogFile doesn't have non-resident data";
        }

        var page = new byte[512];
        try
        {
            await Volume.ReadData(data.Runs, 0, page, 0, page.Length, token);
        }
        catch (IOException e)
        {
            return $"$LogFile can't be read: {e.Message}";
        }

        var magic = Encoding.ASCII.GetString(page, 0, 4);
        if (magic != "RSTR" && magic != "CHKD")
        {
            return page.All(x => x == 0xff) || page.All(x => x == 0)
                ? null
                : "$LogFile doesn't have a valid restart page";
        }

        var restartAreaOffset = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(0x18));
        if (restartAreaOffset + 0x10 > page.Length - 2)
        {
            return "$LogFile has invalid restart area";
        }

        var clientInUseList = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(restartAreaOffset + 0x0c));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(restartAreaOffset + 0x0e));
        return clientInUseList != LogFileNoClient && (flags & RestartVolumeIsClean) == 0
            ? "File system wasn't cleanly unmounted and $LogFile has pending transactions, which are discarded, if repair writes changes"
            : null;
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

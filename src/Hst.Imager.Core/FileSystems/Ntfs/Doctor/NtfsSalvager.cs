using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems;
using Hst.Amiga.FileSystems.Salvage;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Salvages directories and files from NTFS file system to a salvage target. File system is never written to.
/// Directory tree is built from parent references in file names of MFT records instead of directory indexes, so
/// files are salvaged even if directory indexes are damaged. Files with parent directories, which are missing, can be
/// salvaged to a lost directory. Sparse and compressed files are supported. Encrypted files, reparse points and named
/// data streams are not salvaged.
/// </summary>
public class NtfsSalvager
{
    /// <summary>
    /// Max directory depth to prevent endless recursion in damaged file systems.
    /// </summary>
    private const int MaxDepth = 256;

    /// <summary>
    /// First MFT record used for files and directories. Records before it are system files.
    /// </summary>
    private const long FirstFileRecord = 16;

    private readonly NtfsDoctorVolume _volume;
    private readonly ISalvageTarget _target;
    private readonly SalvageOptions _options;
    private readonly SalvageResult _result = new();
    private readonly Dictionary<long, FileEntry> _entries = new();
    private readonly Dictionary<long, List<FileEntry>> _children = new();
    private readonly HashSet<long> _visited = [];
    private bool _lostDirectoryCreated;
    private readonly HashSet<string> _lostNames = new(StringComparer.OrdinalIgnoreCase);

    private NtfsSalvager(NtfsDoctorVolume volume, ISalvageTarget target, SalvageOptions options)
    {
        _volume = volume;
        _target = target;
        _options = options ?? new SalvageOptions();
    }

    private NtfsVolume Volume => _volume.Volume;

    /// <summary>
    /// MFT record in use with its best file name and parent directory.
    /// </summary>
    private record FileEntry(long Number, ushort Sequence, string Name, NtfsFileReference Parent,
        bool IsDirectory, DateTime Date);

    /// <summary>
    /// Salvage directories and files from NTFS file system at offset in stream to target. Size of partition is used
    /// to find backup boot sector, if boot sector is damaged.
    /// </summary>
    public static async Task<SalvageResult> Salvage(Stream stream, long offset, long? size, ISalvageTarget target,
        SalvageOptions options, CancellationToken token)
    {
        var volumeResult = await NtfsDoctorVolume.Open(stream, offset, size, token);
        if (volumeResult.IsFaulted)
        {
            var result = new SalvageResult { Errors = 1 };
            result.Messages.Add(volumeResult.Error.Message);
            return result;
        }

        var salvager = new NtfsSalvager(volumeResult.Value, target, options);
        await salvager.Salvage(token);
        return salvager._result;
    }

    private async Task Salvage(CancellationToken token)
    {
        if (!_volume.BootSectorValid)
        {
            _result.Messages.Add(
                $"Boot sector is invalid, backup boot sector at offset {_volume.BackupBootSectorOffset} is used");
        }

        foreach (var number in Volume.RecordsReadFromMirror)
        {
            _result.Messages.Add($"MFT record {number} is damaged, copy in MFT mirror is used");
        }

        await ReadEntries(token);

        _result.RootBlockFound = _entries.TryGetValue(NtfsSystemFile.Root, out var root) && root.IsDirectory;
        _visited.Add(NtfsSystemFile.Root);
        await SalvageDirectory(NtfsSystemFile.Root, [], 0, token);

        if (_options.SalvageOrphans)
        {
            await SalvageOrphans(token);
        }

        await _target.Flush(token);
    }

    /// <summary>
    /// Read all base records in use with file names. Damaged records are skipped.
    /// </summary>
    private async Task ReadEntries(CancellationToken token)
    {
        var damaged = 0;
        await foreach (var (number, diskBytes) in Volume.EnumerateRecordBytes(null, token))
        {
            var bytes = diskBytes;
            if (number < NtfsVolume.MinMirrorRecords && Volume.RecordsReadFromMirror.Contains(number))
            {
                bytes = await Volume.ReadMirrorRecordBytes(number, token);
            }

            if (!NtfsFileRecord.HasFileSignature(bytes) ||
                (BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x16)) & NtfsFileRecord.FlagInUse) == 0)
            {
                continue;
            }

            var recordResult = NtfsFileRecord.Parse(number, bytes);
            if (recordResult.IsFaulted)
            {
                damaged++;
                continue;
            }

            var record = recordResult.Value;
            if (record.BaseRecord != 0)
            {
                continue;
            }

            var fileName = NtfsFileName.GetBest(NtfsFileName.Read(record));
            if (fileName == null)
            {
                continue;
            }

            var standardInformation = NtfsStandardInformation.Read(record);
            var date = standardInformation?.ModificationTime ?? default;
            if (date == default)
            {
                date = fileName.ModificationTime;
            }

            var entry = new FileEntry(number, BinaryPrimitives.ReadUInt16LittleEndian(record.Bytes.AsSpan(0x10)),
                fileName.Name, fileName.Parent, (record.Flags & NtfsFileRecord.FlagDirectory) != 0, date);
            _entries[number] = entry;
            if (number == NtfsSystemFile.Root)
            {
                continue;
            }

            if (!_children.TryGetValue(fileName.Parent.Record, out var children))
            {
                children = [];
                _children[fileName.Parent.Record] = children;
            }

            children.Add(entry);
        }

        if (damaged > 0)
        {
            _result.Messages.Add($"{damaged} damaged MFT record(s) skipped");
        }
    }

    /// <summary>
    /// Parent of entry is a directory in use with same sequence number as in parent reference.
    /// </summary>
    private bool HasValidParent(FileEntry entry) =>
        _entries.TryGetValue(entry.Parent.Record, out var parent) && parent.IsDirectory &&
        (entry.Parent.Sequence == 0 || entry.Parent.Sequence == parent.Sequence);

    private async Task SalvageDirectory(long number, IReadOnlyList<string> path, int depth, CancellationToken token)
    {
        if (depth > MaxDepth)
        {
            _result.Skipped++;
            _result.Messages.Add($"Directory '{string.Join("/", path)}' is nested too deep, skipped");
            return;
        }

        if (!_children.TryGetValue(number, out var children))
        {
            return;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in children.Where(x => x.Number >= FirstFileRecord && HasValidParent(x))
                     .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (!_visited.Add(child.Number))
            {
                continue;
            }

            var name = GetUniqueName(names, child);
            await SalvageEntry(child, name, path, depth, token);
        }
    }

    private static string GetUniqueName(HashSet<string> names, FileEntry entry)
    {
        var name = entry.Name;
        if (!names.Add(name))
        {
            name = $"{entry.Name}_{entry.Number}";
            names.Add(name);
        }

        return name;
    }

    private async Task SalvageEntry(FileEntry entry, string name, IReadOnlyList<string> path, int depth,
        CancellationToken token)
    {
        if (entry.IsDirectory)
        {
            await SalvageSubdirectory(entry, name, path, depth, token);
        }
        else
        {
            await SalvageFile(entry, name, path, token);
        }
    }

    private async Task SalvageSubdirectory(FileEntry entry, string name, IReadOnlyList<string> path, int depth,
        CancellationToken token)
    {
        var directoryPath = string.Join("/", path.Append(name));
        var salvageEntry = CreateEntry(name, EntryType.Dir, 0, entry.Date);
        try
        {
            await _target.CreateDirectory(path, salvageEntry, token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _result.Errors++;
            _result.Messages.Add($"Directory '{directoryPath}' can't be created: {e.Message}");
            return;
        }

        _result.Directories++;
        await SalvageDirectory(entry.Number, path.Append(name).ToList(), depth + 1, token);
        await _target.SetDirectoryMetadata(path, salvageEntry, token);
    }

    private async Task SalvageFile(FileEntry entry, string name, IReadOnlyList<string> path,
        CancellationToken token)
    {
        var filePath = string.Join("/", path.Append(name));
        var recordResult = await Volume.ReadRecord(entry.Number, token);
        if (recordResult.IsFaulted)
        {
            _result.Errors++;
            _result.Messages.Add($"File '{filePath}' can't be read: {recordResult.Error.Message}");
            return;
        }

        var record = recordResult.Value;
        var fileResult = await _volume.ReadFile(record, token);
        var file = fileResult.IsSuccess ? fileResult.Value : new NtfsFile(record);
        if (fileResult.IsFaulted)
        {
            _result.Messages.Add($"File '{filePath}' extension records can't be read: {fileResult.Error.Message}");
        }

        var standardInformation = NtfsStandardInformation.Read(record);
        var fileAttributes = standardInformation?.FileAttributes ?? 0;
        if ((fileAttributes & NtfsStandardInformation.AttributeReparsePoint) != 0)
        {
            _result.Skipped++;
            _result.Messages.Add($"File '{filePath}' is a reparse point, e.g. a symbolic link, skipped");
            return;
        }

        var segments = file.GetAttributes(NtfsAttributeType.Data).ToList();
        if (segments.Count == 0)
        {
            await WriteFile(path, CreateEntry(name, EntryType.File, 0, entry.Date), new MemoryStream(), 0, false,
                token);
            return;
        }

        var (dataRecord, data) = segments[0];
        if ((fileAttributes & NtfsStandardInformation.AttributeEncrypted) != 0 ||
            (data.Flags & NtfsAttribute.FlagEncrypted) != 0)
        {
            _result.Skipped++;
            _result.Messages.Add($"File '{filePath}' is encrypted, skipped");
            return;
        }

        if (!data.IsNonResident)
        {
            var bytes = dataRecord.GetResidentValue(data).ToArray();
            await WriteFile(path, CreateEntry(name, EntryType.File, bytes.Length, entry.Date),
                new MemoryStream(bytes), bytes.Length, false, token);
            return;
        }

        var first = segments.Select(x => x.Attribute).FirstOrDefault(x => x.StartVcn == 0);
        if (first == null)
        {
            _result.Errors++;
            _result.Messages.Add($"File '{filePath}' doesn't have first data segment, skipped");
            return;
        }

        var runs = file.GetRuns(NtfsAttributeType.Data);
        var available = GetAvailableSize(runs, first.DataSize);
        var isPartial = available < first.DataSize;
        if (isPartial)
        {
            _result.Messages.Add(
                $"File '{filePath}' is partial, {available} of {first.DataSize} bytes salvaged as clusters are missing or outside of file system");
        }

        // compression unit is stored as power of 2 clusters, usually 16 clusters
        var compressionUnit = first.CompressionUnit is > 0 and <= 8 ? 1 << first.CompressionUnit : 0;
        await using var stream = new NtfsAttributeStream(Volume, runs, available,
            Math.Min(first.InitializedSize, available), compressionUnit);
        await WriteFile(path, CreateEntry(name, EntryType.File, available, entry.Date), stream, available,
            isPartial, token);
        if (stream.DecompressionErrors > 0)
        {
            _result.Messages.Add(
                $"File '{filePath}' has {stream.DecompressionErrors} compression unit(s), which can't be decompressed and are salvaged as zeros");
        }
    }

    /// <summary>
    /// Get size of data, which can be read from runs. Data ends at first run outside of file system or gap in
    /// runs, e.g. from a missing extension record.
    /// </summary>
    private long GetAvailableSize(IReadOnlyList<NtfsRun> runs, long dataSize)
    {
        long vcn = 0;
        foreach (var run in runs)
        {
            if (run.Vcn != vcn || (run.Lcn.HasValue && run.Lcn.Value + run.Length > Volume.ClusterCount))
            {
                break;
            }

            vcn = run.NextVcn;
        }

        return Math.Min(dataSize, vcn * Volume.ClusterSize);
    }

    private async Task WriteFile(IReadOnlyList<string> path, SalvageEntry entry, Stream stream, long size,
        bool isPartial, CancellationToken token)
    {
        try
        {
            await _target.WriteFile(path, entry, stream, token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _result.Errors++;
            _result.Messages.Add($"File '{string.Join("/", path.Append(entry.Name))}' can't be salvaged: {e.Message}");
            return;
        }

        _result.Files++;
        _result.Bytes += size;
        if (isPartial)
        {
            _result.PartialFiles++;
        }
    }

    private static SalvageEntry CreateEntry(string name, EntryType type, long size, DateTime date) => new()
    {
        Name = name,
        Type = type,
        Size = size,
        Date = date == default ? new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Local) : date,
        Comment = string.Empty
    };

    /// <summary>
    /// Salvage files and directories not visited, which have a parent directory, which is missing, not in use or
    /// isn't a directory, to lost directory.
    /// </summary>
    private async Task SalvageOrphans(CancellationToken token)
    {
        var lostPath = new[] { _options.LostDirectoryName };
        foreach (var entry in _entries.Values
                     .Where(x => x.Number >= FirstFileRecord && !_visited.Contains(x.Number) && !HasValidParent(x))
                     .OrderBy(x => x.Number))
        {
            token.ThrowIfCancellationRequested();
            if (!_visited.Add(entry.Number))
            {
                continue;
            }

            if (!await CreateLostDirectory(token))
            {
                return;
            }

            var name = GetUniqueName(_lostNames, entry);
            if (entry.IsDirectory)
            {
                _result.OrphanedDirectories++;
            }

            await SalvageEntry(entry, name, lostPath, 1, token);
        }
    }

    private async Task<bool> CreateLostDirectory(CancellationToken token)
    {
        if (_lostDirectoryCreated)
        {
            return true;
        }

        try
        {
            await _target.CreateDirectory([], CreateEntry(_options.LostDirectoryName, EntryType.Dir, 0, DateTime.Now),
                token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _result.Errors++;
            _result.Messages.Add($"Lost directory '{_options.LostDirectoryName}' can't be created: {e.Message}");
            return false;
        }

        _lostDirectoryCreated = true;
        return true;
    }
}

/// <summary>
/// Read only stream reading data of a non-resident attribute. Sparse runs and data after initialized size are read
/// as zeros. Compressed attributes are decompressed one compression unit at a time.
/// </summary>
public class NtfsAttributeStream(
    NtfsVolume volume,
    IReadOnlyList<NtfsRun> runs,
    long length,
    long initializedSize,
    int compressionUnitClusters) : Stream
{
    private long _position;
    private long _cachedUnit = -1;
    private byte[] _cachedUnitData;

    /// <summary>
    /// Number of compression units, which couldn't be decompressed and are read as zeros.
    /// </summary>
    public int DecompressionErrors { get; private set; }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => _position = Math.Clamp(value, 0, length);
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var count = (int)Math.Min(buffer.Length, length - _position);
        if (count <= 0)
        {
            return 0;
        }

        var bytes = new byte[count];
        if (compressionUnitClusters > 0)
        {
            await ReadCompressed(bytes, cancellationToken);
        }
        else if (_position < initializedSize)
        {
            var initialized = (int)Math.Min(count, initializedSize - _position);
            await volume.ReadData(runs, _position, bytes, 0, initialized, cancellationToken);
        }

        bytes.CopyTo(buffer);
        _position += count;
        return count;
    }

    private async Task ReadCompressed(byte[] bytes, CancellationToken token)
    {
        var unitSize = (long)compressionUnitClusters * volume.ClusterSize;
        var offset = 0;
        while (offset < bytes.Length)
        {
            var position = _position + offset;
            var unit = position / unitSize;
            if (unit != _cachedUnit)
            {
                _cachedUnitData = await ReadUnit(unit, unitSize, token);
                _cachedUnit = unit;
            }

            var unitOffset = (int)(position - unit * unitSize);
            var count = (int)Math.Min(bytes.Length - offset, unitSize - unitOffset);
            _cachedUnitData.AsSpan(unitOffset, count).CopyTo(bytes.AsSpan(offset));
            offset += count;
        }
    }

    /// <summary>
    /// Read compression unit. Unit with all clusters allocated is stored uncompressed, unit with no clusters
    /// allocated is sparse and unit with some clusters allocated has compressed data in allocated clusters.
    /// </summary>
    private async Task<byte[]> ReadUnit(long unit, long unitSize, CancellationToken token)
    {
        var data = new byte[unitSize];
        var firstVcn = unit * compressionUnitClusters;
        var lastVcn = firstVcn + compressionUnitClusters;
        long allocated = 0;
        foreach (var run in runs.Where(x => x.Vcn < lastVcn && x.NextVcn > firstVcn && !x.IsSparse))
        {
            allocated += Math.Min(run.NextVcn, lastVcn) - Math.Max(run.Vcn, firstVcn);
        }

        if (allocated == 0)
        {
            return data;
        }

        var position = firstVcn * volume.ClusterSize;
        if (allocated >= compressionUnitClusters)
        {
            await volume.ReadData(runs, position, data, 0, data.Length, token);
            return data;
        }

        var compressed = new byte[allocated * volume.ClusterSize];
        await volume.ReadData(runs, position, compressed, 0, compressed.Length, token);
        var result = NtfsLznt1.Decompress(compressed, data);
        if (result.IsFaulted)
        {
            DecompressionErrors++;
            Array.Clear(data);
        }

        return data;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => length + offset
        };
        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

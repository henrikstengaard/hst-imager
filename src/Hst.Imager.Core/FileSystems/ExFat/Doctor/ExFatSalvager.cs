using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems;
using Hst.Amiga.FileSystems.Salvage;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// Salvages directories and files from exFAT file system to a salvage target. File system is never written to.
/// Directory entry sets are read leniently, so entry sets with invalid checksums are salvaged. Damaged cluster chains
/// are followed as far as possible and files with broken chains are salvaged partially. Lost directories and
/// clusters, which are allocated in allocation bitmap, but not used by any directory or file, can be salvaged to a
/// lost directory.
/// </summary>
public class ExFatSalvager
{
    /// <summary>
    /// Max directory depth to prevent endless recursion in damaged file systems.
    /// </summary>
    private const int MaxDepth = 256;

    private readonly ExFatDoctorVolume _volume;
    private readonly ISalvageTarget _target;
    private readonly SalvageOptions _options;
    private readonly SalvageResult _result = new();
    private uint[] _fat;
    private byte[] _bitmap;
    private BitArray _visited;
    private bool _lostDirectoryCreated;

    private ExFatSalvager(ExFatDoctorVolume volume, ISalvageTarget target, SalvageOptions options)
    {
        _volume = volume;
        _target = target;
        _options = options ?? new SalvageOptions();
    }

    private long ClusterSize => _volume.ClusterSize;

    /// <summary>
    /// Salvage directories and files from exFAT file system at offset in stream to target.
    /// </summary>
    public static async Task<SalvageResult> Salvage(Stream stream, long offset, ISalvageTarget target,
        SalvageOptions options, CancellationToken token)
    {
        var volumeResult = await ExFatDoctorVolume.Open(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            var result = new SalvageResult { Errors = 1 };
            result.Messages.Add(volumeResult.Error.Message);
            return result;
        }

        if ((long)volumeResult.Value.Layout.ClusterCount + 2 > Array.MaxLength)
        {
            var result = new SalvageResult { Errors = 1 };
            result.Messages.Add(
                $"exFAT file system with {volumeResult.Value.Layout.ClusterCount} clusters has too many clusters to be salvaged");
            return result;
        }

        var salvager = new ExFatSalvager(volumeResult.Value, target, options);
        await salvager.Salvage(token);
        return salvager._result;
    }

    private async Task Salvage(CancellationToken token)
    {
        if (_volume.UsesBackupBootRegion)
        {
            _result.Messages.Add(
                $"Main boot region is invalid, backup boot region at sector {ExFatBootSector.BootRegionSectors} is used");
        }

        _fat = await _volume.ReadFat(_volume.ActiveFat, token);
        _visited = new BitArray((int)(_volume.MaxCluster + 1));

        var rootClusters = FollowChain(_volume.BootSector.RootCluster, null);
        _result.RootBlockFound = rootClusters.Count > 0;

        var rootData = await ReadDirectoryData(rootClusters, [], token);
        if (rootData != null)
        {
            await ReadSystemAllocations(ExFatDirectoryEntries.Read(rootData), rootData, token);
            await SalvageEntries(rootData, [], 0, token);
        }

        if (_options.SalvageOrphans && _bitmap != null)
        {
            await SalvageLost(token);
        }

        await _target.Flush(token);
    }

    /// <summary>
    /// Mark clusters of allocation bitmaps and up-case table as visited and read active allocation bitmap used to
    /// find lost directories and clusters.
    /// </summary>
    private async Task ReadSystemAllocations(ExFatDirectoryListing listing, byte[] rootData, CancellationToken token)
    {
        var bitmapLength = (int)((_volume.Layout.ClusterCount + 7UL) / 8);
        foreach (var index in listing.AllocationBitmaps.Concat(listing.UpCaseTables))
        {
            var entry = ExFatDirectoryEntries.GetEntry(rootData, index);
            var isBitmap = entry[0] == ExFatDirectoryEntries.AllocationBitmapEntryType;
            var isActiveBitmap = isBitmap && (entry[1] & 1) == _volume.ActiveFat;
            var firstCluster = ExFatDirectoryEntries.ReadFirstCluster(entry);
            var dataLength = ExFatDirectoryEntries.ReadDataLength(entry);
            if (!_volume.IsPointer(firstCluster))
            {
                continue;
            }

            var count = (long)((dataLength + (ulong)ClusterSize - 1) / (ulong)ClusterSize);
            var clusters = _fat[firstCluster] == 0
                ? FollowContiguous(firstCluster, count)
                : FollowChain(firstCluster, count);
            if (!isActiveBitmap || _bitmap != null || clusters.Count * ClusterSize < bitmapLength)
            {
                continue;
            }

            try
            {
                _bitmap = (await ReadClusters(clusters, token)).AsSpan(0, bitmapLength).ToArray();
            }
            catch (IOException e)
            {
                _result.Messages.Add($"Allocation bitmap can't be read: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Follow chain from first cluster until end of chain, an invalid or bad cluster or a cluster already visited.
    /// Max clusters limits number of clusters followed.
    /// </summary>
    private List<uint> FollowChain(uint firstCluster, long? maxClusters)
    {
        var clusters = new List<uint>();
        var cluster = firstCluster;
        while (_volume.IsPointer(cluster) && !_visited[(int)cluster] &&
               (maxClusters == null || clusters.Count < maxClusters))
        {
            if (clusters.Count > 0 && _fat[cluster] == ExFatDoctorVolume.BadCluster)
            {
                break;
            }

            _visited[(int)cluster] = true;
            clusters.Add(cluster);

            var next = _fat[cluster];
            if (next == ExFatDoctorVolume.EndOfChain)
            {
                break;
            }

            cluster = next;
        }

        return clusters;
    }

    /// <summary>
    /// Follow contiguous clusters from first cluster until an invalid cluster or a cluster already visited.
    /// </summary>
    private List<uint> FollowContiguous(uint firstCluster, long count)
    {
        var clusters = new List<uint>();
        for (var cluster = (long)firstCluster; clusters.Count < count && cluster <= _volume.MaxCluster; cluster++)
        {
            if (!_volume.IsPointer((uint)cluster) || _visited[(int)cluster])
            {
                break;
            }

            _visited[(int)cluster] = true;
            clusters.Add((uint)cluster);
        }

        return clusters;
    }

    private async Task<byte[]> ReadClusters(IReadOnlyList<uint> clusters, CancellationToken token)
    {
        var data = new byte[clusters.Count * ClusterSize];
        await _volume.ReadClusters(clusters, data, token);
        return data;
    }

    private async Task<byte[]> ReadDirectoryData(IReadOnlyList<uint> clusters, IReadOnlyList<string> path,
        CancellationToken token)
    {
        if (clusters.Count == 0)
        {
            return null;
        }

        try
        {
            return await ReadClusters(clusters, token);
        }
        catch (IOException e)
        {
            _result.Errors++;
            _result.Messages.Add($"Directory '{string.Join("/", path)}' can't be read: {e.Message}");
            return null;
        }
    }

    private List<uint> GetClusters(ExFatEntrySet set, long? maxClusters)
    {
        if (!set.IsAllocationPossible || set.DataLength == 0 || !_volume.IsPointer(set.FirstCluster))
        {
            return [];
        }

        var count = (long)Math.Min((set.DataLength + (ulong)ClusterSize - 1) / (ulong)ClusterSize,
            _volume.Layout.ClusterCount);
        if (maxClusters.HasValue)
        {
            count = Math.Min(count, maxClusters.Value);
        }

        return set.NoFatChain ? FollowContiguous(set.FirstCluster, count) : FollowChain(set.FirstCluster, count);
    }

    private async Task SalvageDirectory(IReadOnlyList<uint> clusters, IReadOnlyList<string> path, int depth,
        CancellationToken token)
    {
        if (depth > MaxDepth)
        {
            _result.Skipped++;
            _result.Messages.Add($"Directory '{string.Join("/", path)}' is nested too deep, skipped");
            return;
        }

        var data = await ReadDirectoryData(clusters, path, token);
        if (data != null)
        {
            await SalvageEntries(data, path, depth, token);
        }
    }

    private async Task SalvageEntries(byte[] data, IReadOnlyList<string> path, int depth, CancellationToken token)
    {
        var listing = ExFatDirectoryEntries.Read(data);
        foreach (var set in listing.Sets)
        {
            token.ThrowIfCancellationRequested();

            if (!set.HasStreamExtension || string.IsNullOrEmpty(set.Name))
            {
                _result.Skipped++;
                _result.Messages.Add(
                    $"Directory entry set at entry {set.Index} in directory '{string.Join("/", path)}' doesn't have a stream extension or name, skipped");
                continue;
            }

            if (set.IsDirectory)
            {
                await SalvageSubdirectory(set, path, depth, token);
            }
            else
            {
                await SalvageFile(set, path, token);
            }
        }
    }

    private async Task SalvageSubdirectory(ExFatEntrySet set, IReadOnlyList<string> path, int depth,
        CancellationToken token)
    {
        var directoryPath = path.Append(set.Name).ToList();
        var hasClusters = set.IsAllocationPossible && set.DataLength > 0;
        if (hasClusters && (!_volume.IsPointer(set.FirstCluster) || _visited[(int)set.FirstCluster]))
        {
            _result.Skipped++;
            _result.Messages.Add(
                $"Directory '{string.Join("/", directoryPath)}' uses invalid cluster {set.FirstCluster}, skipped");
            return;
        }

        var clusters = GetClusters(set, null);
        var salvageEntry = CreateEntry(set.Name, EntryType.Dir, 0, set.LastModified);

        try
        {
            await _target.CreateDirectory(path, salvageEntry, token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _result.Errors++;
            _result.Messages.Add($"Directory '{string.Join("/", directoryPath)}' can't be created: {e.Message}");
            return;
        }

        _result.Directories++;
        await SalvageDirectory(clusters, directoryPath, depth + 1, token);
        await _target.SetDirectoryMetadata(path, salvageEntry, token);
    }

    private async Task SalvageFile(ExFatEntrySet set, IReadOnlyList<string> path, CancellationToken token)
    {
        var filePath = string.Join("/", path.Append(set.Name));
        var clusters = GetClusters(set, null);
        var dataLength = set.IsAllocationPossible ? set.DataLength : 0;
        var size = (long)Math.Min(dataLength, (ulong)clusters.Count * (ulong)ClusterSize);
        var isPartial = (ulong)size < dataLength;
        if (isPartial)
        {
            _result.Messages.Add(
                $"File '{filePath}' is partial, {size} of {dataLength} bytes salvaged as clusters are invalid or used by another directory or file");
        }

        var validSize = (long)Math.Min((ulong)size, set.ValidDataLength);
        await WriteFile(path, CreateEntry(set.Name, EntryType.File, size, set.LastModified), clusters, size,
            validSize, isPartial, token);
    }

    private async Task WriteFile(IReadOnlyList<string> path, SalvageEntry entry, IReadOnlyList<uint> clusters,
        long size, long validSize, bool isPartial, CancellationToken token)
    {
        try
        {
            await using var stream = new ClusterStream(_volume, clusters, size, validSize);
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

    private bool IsAllocated(uint cluster)
    {
        var index = cluster - 2;
        return (_bitmap[index / 8] & (1 << (int)(index % 8))) != 0;
    }

    private bool IsLost(uint cluster) =>
        IsAllocated(cluster) && !_visited[(int)cluster] && _fat[cluster] != ExFatDoctorVolume.BadCluster;

    /// <summary>
    /// Salvage clusters allocated in allocation bitmap, which are not visited, to lost directory. Lost directories
    /// are salvaged with their directories and files, other lost clusters are salvaged as files.
    /// </summary>
    private async Task SalvageLost(CancellationToken token)
    {
        // lost directories are clusters starting with a valid file directory entry set. lost directories, which are
        // referenced by another lost directory, are salvaged as part of that directory
        var lostDirectories = new List<uint>();
        var referenced = new HashSet<uint>();
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            token.ThrowIfCancellationRequested();
            if (!IsLost(cluster))
            {
                continue;
            }

            var listing = await ReadLostDirectory(cluster, token);
            if (listing == null)
            {
                continue;
            }

            lostDirectories.Add(cluster);
            foreach (var set in listing.Sets.Where(x => x.IsDirectory && x.IsComplete))
            {
                referenced.Add(set.FirstCluster);
            }
        }

        var lostPath = new[] { _options.LostDirectoryName };
        foreach (var cluster in lostDirectories.Where(x => !referenced.Contains(x))
                     .Concat(lostDirectories.Where(referenced.Contains)))
        {
            token.ThrowIfCancellationRequested();
            if (_visited[(int)cluster])
            {
                continue;
            }

            if (!await CreateLostDirectory(token))
            {
                return;
            }

            var name = $"DIR{cluster:D8}";
            var entry = CreateEntry(name, EntryType.Dir, 0, default);
            await _target.CreateDirectory(lostPath, entry, token);
            _result.Directories++;
            _result.OrphanedDirectories++;

            var next = _fat[cluster];
            var clusters = _volume.IsPointer(next) || next == ExFatDoctorVolume.EndOfChain
                ? FollowChain(cluster, null)
                : FollowContiguous(cluster, 1);
            await SalvageDirectory(clusters, lostPath.Append(name).ToList(), 1, token);
            await _target.SetDirectoryMetadata(lostPath, entry, token);
        }

        // lost clusters are salvaged as files following fat chains. clusters without a fat chain are salvaged with
        // contiguous lost clusters. clusters referenced by other lost clusters are salvaged as part of their chain
        var referencedClusters = new BitArray(_visited.Length);
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            var next = _fat[cluster];
            if (IsLost(cluster) && next != cluster && _volume.IsPointer(next) && IsLost(next))
            {
                referencedClusters[(int)next] = true;
            }
        }

        var fileNumber = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
            {
                token.ThrowIfCancellationRequested();
                if (!IsLost(cluster) || (pass == 0 && referencedClusters[(int)cluster]))
                {
                    continue;
                }

                if (!await CreateLostDirectory(token))
                {
                    return;
                }

                var clusters = FollowLost(cluster, referencedClusters);
                var size = clusters.Count * ClusterSize;
                var entry = CreateEntry($"FILE{fileNumber++:D4}.CHK", EntryType.File, size, default);
                await WriteFile(lostPath, entry, clusters, size, size, false, token);
            }
        }
    }

    /// <summary>
    /// Follow lost clusters from first cluster using fat chain or contiguous lost clusters, if cluster doesn't have
    /// a fat chain.
    /// </summary>
    private List<uint> FollowLost(uint firstCluster, BitArray referencedClusters)
    {
        var clusters = new List<uint>();
        var cluster = firstCluster;
        while (true)
        {
            _visited[(int)cluster] = true;
            clusters.Add(cluster);

            var next = _fat[cluster];
            if (next == ExFatDoctorVolume.EndOfChain)
            {
                break;
            }

            if (_volume.IsPointer(next))
            {
                if (!IsLost(next))
                {
                    break;
                }

                cluster = next;
                continue;
            }

            if (cluster >= _volume.MaxCluster || !IsLost(cluster + 1) || referencedClusters[(int)cluster + 1])
            {
                break;
            }

            cluster++;
        }

        return clusters;
    }

    /// <summary>
    /// Read cluster as lost directory. Returns directory entries, if cluster starts with a file directory entry set
    /// with a valid checksum. Otherwise null.
    /// </summary>
    private async Task<ExFatDirectoryListing> ReadLostDirectory(uint cluster, CancellationToken token)
    {
        byte[] data;
        try
        {
            data = await _volume.ReadCluster(cluster, token);
        }
        catch (IOException)
        {
            return null;
        }

        if (data[0] != ExFatDirectoryEntries.FileEntryType &&
            data[0] != (ExFatDirectoryEntries.FileEntryType & ~ExFatDirectoryEntries.InUseBit))
        {
            return null;
        }

        var listing = ExFatDirectoryEntries.Read(data);
        return listing.Sets.Any(x => x.IsComplete && x.IsChecksumValid) ? listing : null;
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

    /// <summary>
    /// Read only stream reading data from clusters. Data after valid size is read as zeros.
    /// </summary>
    private class ClusterStream(ExFatDoctorVolume volume, IReadOnlyList<uint> clusters, long length, long validLength)
        : Stream
    {
        private long _position;
        private int _cachedClusterIndex = -1;
        private byte[] _cachedCluster;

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

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var clusterSize = volume.ClusterSize;
            var total = 0;
            while (buffer.Length > 0 && _position < length)
            {
                var clusterIndex = (int)(_position / clusterSize);
                var clusterOffset = _position % clusterSize;
                var count = (int)Math.Min(Math.Min(buffer.Length, clusterSize - clusterOffset), length - _position);
                if (_position >= validLength)
                {
                    count = (int)Math.Min(buffer.Length, length - _position);
                    buffer.Span[..count].Clear();
                }
                else
                {
                    count = (int)Math.Min(count, validLength - _position);
                    if (clusterIndex != _cachedClusterIndex)
                    {
                        _cachedCluster = await volume.ReadCluster(clusters[clusterIndex], cancellationToken);
                        _cachedClusterIndex = clusterIndex;
                    }

                    _cachedCluster.AsMemory((int)clusterOffset, count).CopyTo(buffer);
                }

                buffer = buffer[count..];
                _position += count;
                total += count;
            }

            return total;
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
}

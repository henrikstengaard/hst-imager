using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems;
using Hst.Amiga.FileSystems.Salvage;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// Salvages directories and files from FAT32 file system to a salvage target. File system is never written to.
/// Damaged cluster chains are followed as far as possible and files with broken chains are salvaged partially. Lost
/// directories and cluster chains can be salvaged to a lost directory.
/// </summary>
public class Fat32Salvager
{
    /// <summary>
    /// Max directory depth to prevent endless recursion in damaged file systems.
    /// </summary>
    private const int MaxDepth = 256;

    private readonly Fat32DoctorVolume _volume;
    private readonly ISalvageTarget _target;
    private readonly SalvageOptions _options;
    private readonly SalvageResult _result = new();
    private uint[] _fat;
    private BitArray _visited;
    private bool _lostDirectoryCreated;

    private Fat32Salvager(Fat32DoctorVolume volume, ISalvageTarget target, SalvageOptions options)
    {
        _volume = volume;
        _target = target;
        _options = options ?? new SalvageOptions();
    }

    private Fat32Layout Layout => _volume.Layout;

    /// <summary>
    /// Salvage directories and files from FAT32 file system at offset in stream to target.
    /// </summary>
    public static async Task<SalvageResult> Salvage(Stream stream, long offset, ISalvageTarget target,
        SalvageOptions options, CancellationToken token)
    {
        var volumeResult = await Fat32DoctorVolume.Open(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            var result = new SalvageResult { Errors = 1 };
            result.Messages.Add(volumeResult.Error.Message);
            return result;
        }

        var salvager = new Fat32Salvager(volumeResult.Value, target, options);
        await salvager.Salvage(token);
        return salvager._result;
    }

    private async Task Salvage(CancellationToken token)
    {
        if (!_volume.BootSectorValid)
        {
            _result.Messages.Add(
                $"Boot sector is invalid, backup boot sector at sector {_volume.BackupBootSector} is used");
        }

        await ReadFat(token);
        _visited = new BitArray((int)Math.Min(int.MaxValue, (long)_volume.MaxCluster + 1));

        var rootClusters = FollowChain(Layout.RootCluster, null);
        _result.RootBlockFound = rootClusters.Count > 0;
        await SalvageDirectory(rootClusters, [], 0, token);

        if (_options.SalvageOrphans)
        {
            await SalvageLostChains(token);
        }

        await _target.Flush(token);
    }

    /// <summary>
    /// Read active file allocation table. Entries, which are invalid in active fat, are taken from other fats, if
    /// valid there.
    /// </summary>
    private async Task ReadFat(CancellationToken token)
    {
        _fat = await _volume.ReadFat(_volume.ActiveFat, token);
        for (var fatNumber = 0; fatNumber < Layout.NumberOfFats; fatNumber++)
        {
            if (fatNumber == _volume.ActiveFat)
            {
                continue;
            }

            uint[] copy;
            try
            {
                copy = await _volume.ReadFat(fatNumber, token);
            }
            catch (IOException e)
            {
                _result.Messages.Add($"File allocation table {fatNumber + 1} can't be read: {e.Message}");
                continue;
            }

            for (var cluster = 2; cluster < _fat.Length; cluster++)
            {
                if (!_volume.IsValidEntry(_fat[cluster]) && _volume.IsValidEntry(copy[cluster]))
                {
                    _fat[cluster] = copy[cluster];
                }
            }
        }
    }

    private uint GetEntry(uint cluster) => _fat[cluster] & Fat32DoctorVolume.EntryMask;

    /// <summary>
    /// Follow chain from first cluster until end of chain, an invalid, free or bad cluster or a cluster already
    /// visited. Max clusters limits number of clusters followed.
    /// </summary>
    private List<uint> FollowChain(uint firstCluster, long? maxClusters)
    {
        var clusters = new List<uint>();
        var cluster = firstCluster;
        while (_volume.IsPointer(cluster) && !_visited[(int)cluster] && (maxClusters == null || clusters.Count < maxClusters))
        {
            if (clusters.Count > 0 && !Fat32DoctorVolume.IsUsed(_fat[cluster]))
            {
                break;
            }

            _visited[(int)cluster] = true;
            clusters.Add(cluster);

            var next = GetEntry(cluster);
            if (next >= Fat32DoctorVolume.EndOfChain)
            {
                break;
            }

            cluster = next;
        }

        return clusters;
    }

    private async Task<byte[]> ReadDirectoryData(IReadOnlyList<uint> clusters, CancellationToken token)
    {
        var data = new byte[clusters.Count * Layout.ClusterSize];
        await _volume.ReadClusters(clusters, data, token);
        return data;
    }

    private async Task SalvageDirectory(IReadOnlyList<uint> clusters, IReadOnlyList<string> path, int depth,
        CancellationToken token)
    {
        if (clusters.Count == 0)
        {
            return;
        }

        if (depth > MaxDepth)
        {
            _result.Skipped++;
            _result.Messages.Add($"Directory '{string.Join("/", path)}' is nested too deep, skipped");
            return;
        }

        byte[] data;
        try
        {
            data = await ReadDirectoryData(clusters, token);
        }
        catch (IOException e)
        {
            _result.Errors++;
            _result.Messages.Add($"Directory '{string.Join("/", path)}' can't be read: {e.Message}");
            return;
        }

        var listing = Fat32DirectoryEntries.Read(data);
        foreach (var entry in listing.Entries.Where(x => !x.IsDotEntry))
        {
            token.ThrowIfCancellationRequested();

            if (entry.IsDirectory)
            {
                await SalvageSubdirectory(entry, path, depth, token);
            }
            else
            {
                await SalvageFile(entry, path, token);
            }
        }
    }

    private async Task SalvageSubdirectory(Fat32DirectoryEntry entry, IReadOnlyList<string> path, int depth,
        CancellationToken token)
    {
        if (!_volume.IsPointer(entry.Cluster) || _visited[(int)entry.Cluster])
        {
            _result.Skipped++;
            _result.Messages.Add(
                $"Directory '{string.Join("/", path.Append(entry.Name))}' uses invalid cluster {entry.Cluster}, skipped");
            return;
        }

        var clusters = FollowChain(entry.Cluster, null);
        var salvageEntry = CreateEntry(entry.Name, EntryType.Dir, 0, entry.WriteTime);

        try
        {
            await _target.CreateDirectory(path, salvageEntry, token);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _result.Errors++;
            _result.Messages.Add(
                $"Directory '{string.Join("/", path.Append(entry.Name))}' can't be created: {e.Message}");
            return;
        }

        _result.Directories++;
        await SalvageDirectory(clusters, path.Append(entry.Name).ToList(), depth + 1, token);
        await _target.SetDirectoryMetadata(path, salvageEntry, token);
    }

    private async Task SalvageFile(Fat32DirectoryEntry entry, IReadOnlyList<string> path, CancellationToken token)
    {
        var filePath = string.Join("/", path.Append(entry.Name));
        var expectedClusters = (entry.Size + Layout.ClusterSize - 1) / Layout.ClusterSize;
        var clusters = entry.Cluster == 0 || expectedClusters == 0
            ? []
            : FollowChain(entry.Cluster, expectedClusters);

        var size = Math.Min(entry.Size, clusters.Count * Layout.ClusterSize);
        var isPartial = size < entry.Size;
        if (isPartial)
        {
            _result.Messages.Add(
                $"File '{filePath}' is partial, {size} of {entry.Size} bytes salvaged as cluster chain is broken");
        }

        await WriteFile(path, CreateEntry(entry.Name, EntryType.File, size, entry.WriteTime), clusters, size,
            isPartial, token);
    }

    private async Task WriteFile(IReadOnlyList<string> path, SalvageEntry entry, IReadOnlyList<uint> clusters,
        long size, bool isPartial, CancellationToken token)
    {
        try
        {
            await using var stream = new ClusterChainStream(_volume, clusters, size);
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
    /// Salvage used clusters not visited to lost directory. Lost directories are salvaged with their directories
    /// and files, other lost chains are salvaged as files.
    /// </summary>
    private async Task SalvageLostChains(CancellationToken token)
    {
        var lostDirectories = new Dictionary<uint, uint>();
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            if (!IsLost(cluster))
            {
                continue;
            }

            var parent = await GetLostDirectoryParent(cluster, token);
            if (parent.HasValue)
            {
                lostDirectories[cluster] = parent.Value;
            }
        }

        // lost directories with a lost parent directory are salvaged as part of their parent directory
        var lostPath = new[] { _options.LostDirectoryName };
        foreach (var (cluster, _) in lostDirectories.Where(x => !lostDirectories.ContainsKey(x.Value)))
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
            await SalvageDirectory(FollowChain(cluster, null), lostPath.Append(name).ToList(), 1, token);
            await _target.SetDirectoryMetadata(lostPath, entry, token);
        }

        // lost chains start with lost clusters not referenced by other lost clusters. clusters in loops without a
        // first cluster are left after first pass and salvaged from the lowest cluster in second pass
        var referenced = new BitArray(_visited.Length);
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            var next = GetEntry(cluster);
            if (IsLost(cluster) && next != cluster && _volume.IsPointer(next) && IsLost(next))
            {
                referenced[(int)next] = true;
            }
        }

        var fileNumber = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
            {
                token.ThrowIfCancellationRequested();
                if (!IsLost(cluster) || (pass == 0 && referenced[(int)cluster]))
                {
                    continue;
                }

                if (!await CreateLostDirectory(token))
                {
                    return;
                }

                var clusters = FollowChain(cluster, null);
                var size = clusters.Count * Layout.ClusterSize;
                var entry = CreateEntry($"FILE{fileNumber++:D4}.CHK", EntryType.File, size, default);
                await WriteFile(lostPath, entry, clusters, size, false, token);
            }
        }
    }

    private bool IsLost(uint cluster) => Fat32DoctorVolume.IsUsed(_fat[cluster]) && !_visited[(int)cluster];

    /// <summary>
    /// Get parent cluster of lost directory, if cluster is first cluster of a directory with '.' entry pointing to
    /// itself. Returns null, if cluster isn't the first cluster of a directory.
    /// </summary>
    private async Task<uint?> GetLostDirectoryParent(uint cluster, CancellationToken token)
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

        var listing = Fat32DirectoryEntries.Read(data);
        if (listing.Entries.Count < 2)
        {
            return null;
        }

        var dot = listing.Entries[0];
        var dotDot = listing.Entries[1];
        return dot.ShortName == "." && dot.IsDirectory && dot.Cluster == cluster && dotDot.ShortName == ".." &&
               dotDot.IsDirectory
            ? dotDot.Cluster
            : null;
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
    /// Read only stream reading data from clusters in a cluster chain.
    /// </summary>
    private class ClusterChainStream(Fat32DoctorVolume volume, IReadOnlyList<uint> clusters, long length) : Stream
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
            var clusterSize = volume.Layout.ClusterSize;
            var total = 0;
            while (buffer.Length > 0 && _position < length)
            {
                var clusterIndex = (int)(_position / clusterSize);
                var clusterOffset = _position % clusterSize;
                var count = (int)Math.Min(Math.Min(buffer.Length, clusterSize - clusterOffset), length - _position);
                if (clusterIndex != _cachedClusterIndex)
                {
                    _cachedCluster = await volume.ReadCluster(clusters[clusterIndex], cancellationToken);
                    _cachedClusterIndex = clusterIndex;
                }

                _cachedCluster.AsMemory((int)clusterOffset, count).CopyTo(buffer);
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

using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

public enum ExFatDoctorMode
{
    Check,
    Repair
}

/// <summary>
/// Issue found by exFAT doctor.
/// </summary>
/// <param name="Type">Type of issue, e.g. "LostClusters".</param>
/// <param name="Cluster">Cluster or sector issue was found in, 0 if not related to a cluster.</param>
/// <param name="Path">Path to directory or file, if issue is related to a directory or file.</param>
/// <param name="Message">Message.</param>
/// <param name="Warning">Issue is a warning, not an error.</param>
/// <param name="Fixed">Issue was fixed by repair.</param>
/// <param name="Info">Issue is information, e.g. volume is marked dirty, which doesn't affect result.</param>
public record ExFatIssue(string Type, uint Cluster, string Path, string Message, bool Warning, bool Fixed,
    bool Info = false);

public class ExFatDoctorStats
{
    public int Directories { get; set; }
    public int Files { get; set; }
    public long ClusterSize { get; set; }
    public long Clusters { get; set; }
    public long UsedClusters { get; set; }
    public long FreeClusters { get; set; }
    public long BadClusters { get; set; }
    public long LostClusters { get; set; }
}

public class ExFatDoctorResult
{
    public List<ExFatIssue> Issues { get; } = [];
    public ExFatDoctorStats Stats { get; } = new();

    /// <summary>
    /// File system couldn't be checked, e.g. no valid boot region was found.
    /// </summary>
    public bool Failed { get; set; }

    /// <summary>
    /// Changes were written to file system by repair.
    /// </summary>
    public bool Written { get; set; }
}

/// <summary>
/// Checks and repairs exFAT file systems: main and backup boot regions, file allocation table, allocation bitmap,
/// up-case table, directory entry sets, cluster chains and contiguous clusters of files and directories, lost
/// clusters and percent in use. Check runs the same repairs in memory without writing anything, so issues found by
/// check and repair are the same. Lost clusters, which are allocated, but not used by any file or directory, are
/// freed like chkdsk and fsck.exfat do. File systems with two file allocation tables (TexFAT) can only be checked.
/// </summary>
public class ExFatDoctor
{
    /// <summary>
    /// Max number of issues of same type added. Remaining issues are summarized in one issue.
    /// </summary>
    private const int MaxIssuesPerType = 50;

    private readonly ExFatDoctorVolume _volume;
    private readonly bool _repair;
    private readonly Action<string> _log;
    private readonly Action<long, long> _progress;
    private readonly ExFatDoctorResult _result = new();
    private readonly Dictionary<string, int> _issueCounts = new();
    private readonly List<DirectoryState> _directories = [];
    private uint[] _fat;
    private BitArray _owned;
    private long _ownedClusters;
    private long _allocatedClusters;
    private bool _fatChanged;
    private byte[] _bitmapData;
    private List<uint> _bitmapClusters;
    private byte[] _bitmap;
    private byte[] _newBitmap;
    private ushort[] _upCase;
    private List<uint> _upCaseClusters;
    private byte[] _upCaseRewrite;
    private bool _updatePercentInUse;
    private byte _percentInUse;
    private bool _hasUnfixedErrors;
    private readonly List<(List<uint> Clusters, string Path, string Name)> _unverifiedAllocations = [];

    private ExFatDoctor(ExFatDoctorVolume volume, bool repair, Action<string> log, Action<long, long> progress)
    {
        _volume = volume;
        _repair = repair;
        _log = log ?? (_ => { });
        _progress = progress ?? ((_, _) => { });
    }

    private ExFatLayout Layout => _volume.Layout;

    private long ClusterSize => _volume.ClusterSize;

    /// <summary>
    /// Directory read with its clusters and data, which is written back by repair, if changed.
    /// </summary>
    private class DirectoryState(List<uint> clusters, string path, byte[] data)
    {
        public List<uint> Clusters { get; } = clusters;
        public string Path { get; } = path;
        public byte[] Data { get; } = data;
        public bool Changed { get; set; }
        public uint FirstCluster => Clusters.Count > 0 ? Clusters[0] : 0;
        public Span<byte> GetEntry(int index) => ExFatDirectoryEntries.GetEntry(Data, index);
    }

    /// <summary>
    /// Check or repair exFAT file system at offset in stream.
    /// </summary>
    public static async Task<ExFatDoctorResult> Run(Stream stream, long offset, ExFatDoctorMode mode,
        Action<string> log, Action<long, long> progress, CancellationToken token)
    {
        var volumeResult = await ExFatDoctorVolume.Open(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            return CreateFailed("BootSector", volumeResult.Error.Message);
        }

        var volume = volumeResult.Value;
        if (mode == ExFatDoctorMode.Repair && volume.IsTexFat)
        {
            return CreateFailed("TexFat",
                "exFAT file system with two file allocation tables and allocation bitmaps (TexFAT) can't be repaired, only scanned and salvaged");
        }

        if ((long)volume.Layout.ClusterCount + 2 > Array.MaxLength)
        {
            return CreateFailed("Clusters",
                $"exFAT file system with {volume.Layout.ClusterCount} clusters has too many clusters to be checked");
        }

        var doctor = new ExFatDoctor(volume, mode == ExFatDoctorMode.Repair, log, progress);
        await doctor.Run(token);
        return doctor._result;
    }

    private static ExFatDoctorResult CreateFailed(string type, string message)
    {
        var result = new ExFatDoctorResult { Failed = true };
        result.Issues.Add(new ExFatIssue(type, 0, null, message, false, false));
        return result;
    }

    private async Task Run(CancellationToken token)
    {
        _log($"exFAT file system with {Layout.ClusterCount} clusters of {ClusterSize} bytes, {_volume.BootSector.NumberOfFats} file allocation table(s), root directory at cluster {_volume.BootSector.RootCluster}");

        await CheckBootRegions();
        CheckVolumeFlags();

        _log("Reading file allocation table");
        _fat = await _volume.ReadFat(_volume.ActiveFat, token);
        CheckMediaEntries();

        _owned = new BitArray((int)(_volume.MaxCluster + 1));

        var root = await CheckRootDirectory(token);
        if (root == null)
        {
            _result.Failed = true;
            AddSummaries();
            return;
        }

        await CheckDirectories(root, token);
        CheckAllocationBitmap();
        CheckPercentInUse();

        if (_repair)
        {
            await WriteChanges();
        }

        UpdateStats();
        AddSummaries();
    }

    private void AddIssue(string type, uint cluster, string path, string message, bool warning = false,
        bool canFix = true)
    {
        var isFixed = _repair && canFix;
        if (!warning && !canFix)
        {
            _hasUnfixedErrors = true;
        }

        _issueCounts[type] = _issueCounts.GetValueOrDefault(type) + 1;
        _log($"{(warning ? "Warning" : "Error")}: {message}{(path == null ? string.Empty : $" '{path}'")}{(isFixed ? " (fixed)" : string.Empty)}");
        if (_issueCounts[type] <= MaxIssuesPerType)
        {
            _result.Issues.Add(new ExFatIssue(type, cluster, path, message, warning, isFixed));
        }
    }

    private void AddInfo(string type, string message)
    {
        _log($"Info: {message}");
        _result.Issues.Add(new ExFatIssue(type, 0, null, message, false, false, true));
    }

    private void AddSummaries()
    {
        foreach (var (type, count) in _issueCounts.Where(x => x.Value > MaxIssuesPerType))
        {
            var first = _result.Issues.First(x => x.Type == type);
            _result.Issues.Add(new ExFatIssue(type, 0, null,
                $"{count - MaxIssuesPerType} more issue(s) of type '{type}', see log for details", first.Warning,
                first.Fixed));
        }
    }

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

    private void CheckMediaEntries()
    {
        if (_fat[0] != ExFatDoctorVolume.MediaEntry)
        {
            AddIssue("MediaEntry", 0, null,
                $"File allocation table entry 0 has value 0x{_fat[0]:x8}, expected 0x{ExFatDoctorVolume.MediaEntry:x8}",
                true);
            SetEntry(0, ExFatDoctorVolume.MediaEntry);
        }

        if (_fat[1] != ExFatDoctorVolume.EndOfChain)
        {
            AddIssue("MediaEntry", 1, null,
                $"File allocation table entry 1 has value 0x{_fat[1]:x8}, expected 0x{ExFatDoctorVolume.EndOfChain:x8}",
                true);
            SetEntry(1, ExFatDoctorVolume.EndOfChain);
        }
    }

    private void SetEntry(uint cluster, uint value)
    {
        if (_fat[cluster] == value)
        {
            return;
        }

        _fat[cluster] = value;
        _fatChanged = true;
    }

    private void Claim(uint cluster)
    {
        _owned[(int)cluster] = true;
        _ownedClusters++;
    }

    private void Release(uint cluster)
    {
        _owned[(int)cluster] = false;
        _ownedClusters--;
    }

    private void ReportProgress() => _progress(Math.Min(_ownedClusters, _allocatedClusters), _allocatedClusters);

    private bool IsAllocated(uint cluster)
    {
        var index = cluster - 2;
        return (_bitmap[index / 8] & (1 << (int)(index % 8))) != 0;
    }

    /// <summary>
    /// Follow and claim fat chain starting with first cluster, which must be usable. Chain is truncated at clusters,
    /// which are invalid, bad or already used by this or another chain. Max clusters limits number of clusters
    /// followed.
    /// </summary>
    private List<uint> FollowChain(uint firstCluster, long? maxClusters, string path)
    {
        var clusters = new List<uint>();
        var cluster = firstCluster;
        while (true)
        {
            Claim(cluster);
            clusters.Add(cluster);

            var next = _fat[cluster];
            if (next == ExFatDoctorVolume.EndOfChain || (maxClusters.HasValue && clusters.Count >= maxClusters))
            {
                break;
            }

            if (next == ExFatDoctorVolume.BadCluster)
            {
                AddIssue("BadClusterInChain", next, path,
                    $"Cluster chain continues with bad cluster after cluster {cluster}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, ExFatDoctorVolume.EndOfChain);
                break;
            }

            if (!_volume.IsPointer(next))
            {
                AddIssue("InvalidFatEntry", cluster, path,
                    $"Cluster {cluster} points to invalid cluster 0x{next:x8}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, ExFatDoctorVolume.EndOfChain);
                break;
            }

            if (_owned[(int)next])
            {
                var isLoop = clusters.Contains(next);
                AddIssue(isLoop ? "ChainLoop" : "CrossLinkedChain", next, path,
                    isLoop
                        ? $"Cluster chain loops back to cluster {next}, chain is truncated at cluster {cluster}"
                        : $"Cluster chain is cross-linked with another directory or file at cluster {next}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, ExFatDoctorVolume.EndOfChain);
                break;
            }

            cluster = next;
        }

        ReportProgress();
        return clusters;
    }

    /// <summary>
    /// Claim contiguous clusters starting with first cluster, which must be usable. Clusters are truncated at
    /// clusters outside cluster heap or already used.
    /// </summary>
    private List<uint> ClaimContiguous(uint firstCluster, long count, string path)
    {
        var clusters = new List<uint>();
        for (var i = 0L; i < count; i++)
        {
            var cluster = (uint)(firstCluster + i);
            if (i > 0 && (!_volume.IsPointer(cluster) || firstCluster + i > uint.MaxValue))
            {
                AddIssue("ContiguousClusters", cluster, path,
                    $"Contiguous clusters starting at cluster {firstCluster} exceed cluster heap, clusters are truncated at cluster {cluster - 1}");
                break;
            }

            if (i > 0 && _owned[(int)cluster])
            {
                AddIssue("CrossLinkedClusters", cluster, path,
                    $"Contiguous clusters starting at cluster {firstCluster} are cross-linked with another directory or file at cluster {cluster}, clusters are truncated at cluster {cluster - 1}");
                break;
            }

            Claim(cluster);
            clusters.Add(cluster);
        }

        ReportProgress();
        return clusters;
    }

    /// <summary>
    /// Clusters used are allocated in allocation bitmap. Allocation bitmap is rebuilt from clusters used, so clusters
    /// not allocated are fixed by rebuild.
    /// </summary>
    private void CheckAllocated(List<uint> clusters, string path, string name)
    {
        var unallocated = clusters.LongCount(x => !IsAllocated(x));
        if (unallocated > 0)
        {
            AddIssue("UnallocatedClusters", clusters[0], path,
                $"{name} uses {unallocated} cluster(s) not allocated in allocation bitmap");
        }
    }

    private string DescribeInvalidCluster(uint cluster, bool noFatChain)
    {
        if (!_volume.IsPointer(cluster))
        {
            return $"invalid cluster {cluster}";
        }

        if (_owned[(int)cluster])
        {
            return $"cluster {cluster}, which is already used by another directory or file";
        }

        return !noFatChain && _fat[cluster] == ExFatDoctorVolume.BadCluster
            ? $"bad cluster {cluster}"
            : $"cluster {cluster}";
    }

    private bool IsUsable(uint cluster, bool noFatChain) =>
        _volume.IsPointer(cluster) && !_owned[(int)cluster] &&
        (noFatChain || _fat[cluster] != ExFatDoctorVolume.BadCluster);

    private async Task<byte[]> ReadClusters(List<uint> clusters, CancellationToken token)
    {
        var data = new byte[clusters.Count * ClusterSize];
        await _volume.ReadClusters(clusters, data, token);
        return data;
    }

    /// <summary>
    /// Resolve clusters of allocation bitmap or up-case table from first cluster and data length. Clusters are
    /// contiguous, if first cluster doesn't have a fat entry, otherwise fat chain is followed. Returns null, if
    /// first cluster is invalid.
    /// </summary>
    private List<uint> ResolveSystemAllocation(uint firstCluster, ulong dataLength, string name)
    {
        var count = (long)((dataLength + (ulong)ClusterSize - 1) / (ulong)ClusterSize);
        if (count == 0 || !IsUsable(firstCluster, false))
        {
            return null;
        }

        var clusters = _fat[firstCluster] == 0
            ? ClaimContiguous(firstCluster, count, name)
            : FollowChain(firstCluster, count, name);
        if (_fat[firstCluster] != 0 && clusters.Count == count && _fat[clusters[^1]] != ExFatDoctorVolume.EndOfChain)
        {
            AddIssue("ChainTooLong", clusters[^1], name,
                $"{name} cluster chain continues after cluster {clusters[^1]}. Chain is truncated");
            SetEntry(clusters[^1], ExFatDoctorVolume.EndOfChain);
        }

        return clusters;
    }

    /// <summary>
    /// Check root directory with allocation bitmap, up-case table and volume label. Returns root directory or null,
    /// if file system can't be checked.
    /// </summary>
    private async Task<DirectoryState> CheckRootDirectory(CancellationToken token)
    {
        _log("Checking root directory");

        var rootCluster = _volume.BootSector.RootCluster;
        if (_fat[rootCluster] == ExFatDoctorVolume.BadCluster)
        {
            AddIssue("RootDirectory", rootCluster, "/", $"Root directory cluster {rootCluster} is marked bad",
                false, false);
            return null;
        }

        var rootClusters = FollowChain(rootCluster, null, "/");
        var root = new DirectoryState(rootClusters, "/", await ReadClusters(rootClusters, token));
        _directories.Add(root);
        _unverifiedAllocations.Add((rootClusters, "/", "Root directory"));

        var listing = ExFatDirectoryEntries.Read(root.Data);
        if (!await CheckAllocationBitmapEntry(root, listing, token) || !await CheckUpCaseTableEntry(root, listing, token))
        {
            return null;
        }

        CheckVolumeLabel(root, listing);

        // clusters of root directory and allocation bitmap are checked after allocation bitmap is read
        foreach (var (clusters, path, name) in _unverifiedAllocations)
        {
            CheckAllocated(clusters, path, name);
        }

        _unverifiedAllocations.Clear();
        return root;
    }

    private async Task<bool> CheckAllocationBitmapEntry(DirectoryState root, ExFatDirectoryListing listing,
        CancellationToken token)
    {
        var expected = _volume.IsTexFat ? 2 : 1;
        var bitmaps = listing.AllocationBitmaps.Select(x => (Index: x, Number: root.Data[x * 32 + 1] & 1))
            .ToList();
        var active = bitmaps.Where(x => x.Number == _volume.ActiveFat).Select(x => (int?)x.Index).FirstOrDefault();
        if (active == null)
        {
            AddIssue("AllocationBitmap", root.FirstCluster, "/",
                "Root directory doesn't have an allocation bitmap directory entry", false, false);
            return false;
        }

        // extra allocation bitmap entries are removed, inactive allocation bitmap of TexFAT is kept
        var kept = new List<int> { active.Value };
        if (_volume.IsTexFat)
        {
            kept.AddRange(bitmaps.Where(x => x.Number != _volume.ActiveFat).Take(1).Select(x => x.Index));
        }

        var extra = bitmaps.Select(x => x.Index).Except(kept).ToList();
        if (bitmaps.Count != expected && extra.Count > 0)
        {
            AddIssue("AllocationBitmap", root.FirstCluster, "/",
                $"Root directory has {bitmaps.Count} allocation bitmap directory entries, expected {expected}. Extra entries are removed");
            foreach (var index in extra)
            {
                ExFatDirectoryEntries.Delete(root.Data, index, 1);
            }

            root.Changed = true;
        }

        var bitmapLength = (Layout.ClusterCount + 7UL) / 8;
        foreach (var index in kept)
        {
            var firstCluster = ExFatDirectoryEntries.ReadFirstCluster(root.GetEntry(index));
            var dataLength = ExFatDirectoryEntries.ReadDataLength(root.GetEntry(index));
            var isActive = index == active.Value;
            if (dataLength < bitmapLength)
            {
                AddIssue("AllocationBitmap", firstCluster, "/",
                    $"Allocation bitmap has data length {dataLength}, expected at least {bitmapLength}", false,
                    false);
                return false;
            }

            var clusters = ResolveSystemAllocation(firstCluster, dataLength, "Allocation bitmap");
            if (clusters == null || (ulong)clusters.Count * (ulong)ClusterSize < bitmapLength)
            {
                AddIssue("AllocationBitmap", firstCluster, "/",
                    $"Allocation bitmap uses {DescribeInvalidCluster(firstCluster, false)} and can't be read", false,
                    false);
                return false;
            }

            _unverifiedAllocations.Add((clusters, "/", "Allocation bitmap"));
            if (!isActive)
            {
                continue;
            }

            _bitmapClusters = clusters;
            _bitmapData = await ReadClusters(clusters, token);
            _bitmap = _bitmapData.AsSpan(0, (int)bitmapLength).ToArray();
        }

        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            if (IsAllocated(cluster))
            {
                _allocatedClusters++;
            }
        }

        return true;
    }

    private async Task<bool> CheckUpCaseTableEntry(DirectoryState root, ExFatDirectoryListing listing,
        CancellationToken token)
    {
        if (listing.UpCaseTables.Count == 0)
        {
            AddIssue("UpCaseTable", root.FirstCluster, "/",
                "Root directory doesn't have an up-case table directory entry", false, false);
            return false;
        }

        if (listing.UpCaseTables.Count > 1)
        {
            AddIssue("UpCaseTable", root.FirstCluster, "/",
                $"Root directory has {listing.UpCaseTables.Count} up-case table directory entries, expected 1. Extra entries are removed");
            foreach (var extraIndex in listing.UpCaseTables.Skip(1))
            {
                ExFatDirectoryEntries.Delete(root.Data, extraIndex, 1);
            }

            root.Changed = true;
        }

        var index = listing.UpCaseTables[0];
        var storedChecksum = BinaryPrimitives.ReadUInt32LittleEndian(root.GetEntry(index)[4..]);
        var firstCluster = ExFatDirectoryEntries.ReadFirstCluster(root.GetEntry(index));
        var dataLength = ExFatDirectoryEntries.ReadDataLength(root.GetEntry(index));

        var clusters = dataLength is > 0 and <= 128 * 1024
            ? ResolveSystemAllocation(firstCluster, dataLength, "Up-case table")
            : null;
        if (clusters != null)
        {
            _unverifiedAllocations.Add((clusters, "/", "Up-case table"));
        }

        byte[] table = null;
        if (clusters != null && (ulong)clusters.Count * (ulong)ClusterSize >= dataLength)
        {
            table = (await ReadClusters(clusters, token)).AsSpan(0, (int)dataLength).ToArray();
            var checksum = ExFatDirectoryEntries.CalculateTableChecksum(table);
            if (checksum == storedChecksum)
            {
                _upCase = ExFatDirectoryEntries.DecodeUpCaseTable(table);
                return true;
            }

            AddIssue("UpCaseTable", firstCluster, "/",
                $"Up-case table has checksum 0x{checksum:x8}, expected 0x{storedChecksum:x8}. Recommended up-case table is written",
                false, CanRewriteUpCaseTable(clusters));
        }
        else
        {
            AddIssue("UpCaseTable", firstCluster, "/",
                $"Up-case table with data length {dataLength} uses {DescribeInvalidCluster(firstCluster, false)} and can't be read. Recommended up-case table is written",
                false, CanRewriteUpCaseTable(clusters));
        }

        // recommended up-case table is used for name hashes, when up-case table is damaged
        _upCase = ExFatDirectoryEntries.DecodeUpCaseTable(ExFatUpCaseTable.CompressedTable);
        if (!CanRewriteUpCaseTable(clusters))
        {
            return true;
        }

        // up-case table is truncated to clusters used by recommended up-case table
        var tableBytes = ExFatDirectoryEntries.CreateUpCaseTableBytes();
        var count = (int)((tableBytes.Length + ClusterSize - 1) / ClusterSize);
        for (var i = count; i < clusters.Count; i++)
        {
            Release(clusters[i]);
        }

        if (_fat[clusters[0]] != 0)
        {
            SetEntry(clusters[count - 1], ExFatDoctorVolume.EndOfChain);
        }

        clusters.RemoveRange(count, clusters.Count - count);
        _upCaseClusters = clusters;
        _upCaseRewrite = new byte[count * ClusterSize];
        tableBytes.CopyTo(_upCaseRewrite, 0);

        BinaryPrimitives.WriteUInt32LittleEndian(root.GetEntry(index)[4..], ExFatUpCaseTable.TableChecksum);
        ExFatDirectoryEntries.WriteDataLength(root.GetEntry(index), (ulong)tableBytes.Length);
        root.Changed = true;
        return true;
    }

    private bool CanRewriteUpCaseTable(List<uint> clusters) =>
        clusters != null && clusters.Count * ClusterSize >= ExFatUpCaseTable.CompressedTable.Length * 2;

    private void CheckVolumeLabel(DirectoryState root, ExFatDirectoryListing listing)
    {
        if (listing.VolumeLabels.Count > 1)
        {
            AddIssue("VolumeLabel", root.FirstCluster, "/",
                $"Root directory has {listing.VolumeLabels.Count} volume label directory entries, expected 1. Extra entries are removed",
                true);
            foreach (var index in listing.VolumeLabels.Skip(1))
            {
                ExFatDirectoryEntries.Delete(root.Data, index, 1);
            }

            root.Changed = true;
        }

        if (listing.VolumeLabels.Count == 0)
        {
            return;
        }

        var entry = root.GetEntry(listing.VolumeLabels[0]);
        if (entry[1] > ExFatDirectoryEntries.MaxVolumeLabelLength)
        {
            AddIssue("VolumeLabel", root.FirstCluster, "/",
                $"Volume label has length {entry[1]}, max length is {ExFatDirectoryEntries.MaxVolumeLabelLength}. Volume label is truncated",
                true);
            entry[1] = ExFatDirectoryEntries.MaxVolumeLabelLength;
            root.Changed = true;
        }
    }

    /// <summary>
    /// Check root directory and all directories and files in it.
    /// </summary>
    private async Task CheckDirectories(DirectoryState root, CancellationToken token)
    {
        _log("Checking directories and files");

        var queue = new Queue<DirectoryState>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            await CheckDirectory(queue.Dequeue(), queue, root, token);
        }
    }

    private async Task CheckDirectory(DirectoryState directory, Queue<DirectoryState> queue, DirectoryState root,
        CancellationToken token)
    {
        var isRoot = directory == root;
        var listing = ExFatDirectoryEntries.Read(directory.Data);

        if (!isRoot)
        {
            _result.Stats.Directories++;
            var systemEntries = listing.AllocationBitmaps.Concat(listing.UpCaseTables).Concat(listing.VolumeLabels)
                .ToList();
            if (systemEntries.Count > 0)
            {
                AddIssue("InvalidEntry", directory.FirstCluster, directory.Path,
                    $"Directory has {systemEntries.Count} allocation bitmap, up-case table or volume label directory entries, which are only allowed in root directory. Entries are removed");
                foreach (var index in systemEntries)
                {
                    ExFatDirectoryEntries.Delete(directory.Data, index, 1);
                }

                directory.Changed = true;
            }
        }

        if (listing.OrphanSecondaryEntries.Count > 0)
        {
            AddIssue("OrphanSecondaryEntry", directory.FirstCluster, directory.Path,
                $"Directory has {listing.OrphanSecondaryEntries.Count} secondary directory entries without a primary directory entry. Entries are removed",
                true);
            foreach (var index in listing.OrphanSecondaryEntries)
            {
                ExFatDirectoryEntries.Delete(directory.Data, index, 1);
            }

            directory.Changed = true;
        }

        if (listing.UnknownCriticalEntries.Count > 0)
        {
            AddIssue("UnknownEntry", directory.FirstCluster, directory.Path,
                $"Directory has {listing.UnknownCriticalEntries.Count} critical directory entries of unknown type",
                true, false);
        }

        foreach (var allocation in listing.OtherAllocations)
        {
            CheckOtherAllocation(directory, allocation);
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var set in listing.Sets)
        {
            token.ThrowIfCancellationRequested();
            await CheckEntrySet(directory, set, names, queue, token);
        }
    }

    private async Task CheckEntrySet(DirectoryState directory, ExFatEntrySet set, HashSet<string> names,
        Queue<DirectoryState> queue, CancellationToken token)
    {
        var path = directory.Path == "/" ? $"/{set.Name}" : $"{directory.Path}/{set.Name}";
        if (!set.IsComplete)
        {
            var reason = !set.HasStreamExtension
                ? "doesn't have a stream extension directory entry"
                : set.NameLength == 0
                    ? "has name length 0"
                    : $"has {set.NameEntries} file name directory entries, but name length {set.NameLength} requires {ExFatDirectoryEntries.GetNameEntries(set.NameLength)}";
            AddIssue("InvalidEntrySet", directory.FirstCluster, directory.Path,
                $"Directory entry set at entry {set.Index} {reason}. Entry set is removed");
            ExFatDirectoryEntries.Delete(directory.Data, set.Index, set.Entries);
            directory.Changed = true;
            return;
        }

        var setChanged = false;
        if (set.StoredSecondaryCount != set.SecondaryCount)
        {
            AddIssue("SecondaryCount", directory.FirstCluster, path,
                $"Directory entry set has secondary count {set.StoredSecondaryCount}, but {set.SecondaryCount} secondary directory entries follow");
            directory.Data[set.Index * ExFatDirectoryEntries.EntrySize + 1] = (byte)set.SecondaryCount;
            setChanged = true;
        }
        else if (!set.IsChecksumValid)
        {
            AddIssue("SetChecksum", directory.FirstCluster, path,
                $"Directory entry set has checksum 0x{set.StoredChecksum:x4}, expected 0x{set.CalculatedChecksum:x4}");
            setChanged = true;
        }

        var nameHash = ExFatDirectoryEntries.CalculateNameHash(set.Name, _upCase);
        if (nameHash != set.NameHash)
        {
            AddIssue("NameHash", directory.FirstCluster, path,
                $"Directory entry set has name hash 0x{set.NameHash:x4}, expected 0x{nameHash:x4}");
            ExFatDirectoryEntries.WriteNameHash(directory.GetEntry(set.StreamIndex), nameHash);
            setChanged = true;
        }

        var upperName = new string(set.Name.Select(x => (char)_upCase[x]).ToArray());
        if (!names.Add(upperName))
        {
            AddIssue("DuplicateName", directory.FirstCluster, path,
                $"Directory contains more than one entry with name '{set.Name}'", true, false);
        }

        var (clusters, delete, allocationChanged) = ResolveEntryAllocation(directory, set.StreamIndex, 1, true,
            set.IsDirectory, path);
        if (delete)
        {
            ExFatDirectoryEntries.Delete(directory.Data, set.Index, set.Entries);
            directory.Changed = true;
            return;
        }

        if (setChanged || allocationChanged)
        {
            ExFatDirectoryEntries.UpdateSetChecksum(directory.Data, set.Index);
            directory.Changed = true;
        }

        if (!set.IsDirectory)
        {
            _result.Stats.Files++;
            return;
        }

        if (clusters.Count == 0)
        {
            _result.Stats.Directories++;
            return;
        }

        var subdirectory = new DirectoryState(clusters, path, await ReadClusters(clusters, token));
        _directories.Add(subdirectory);
        queue.Enqueue(subdirectory);
    }

    /// <summary>
    /// Check allocation of benign primary entry or vendor allocation secondary entry. Allocation is cleared, if it
    /// uses invalid clusters.
    /// </summary>
    private void CheckOtherAllocation(DirectoryState directory, ExFatAllocationEntry allocation)
    {
        var (_, _, changed) = ResolveEntryAllocation(directory, allocation.Index, allocation.FlagsOffset, false,
            false, directory.Path);
        if (!changed)
        {
            return;
        }

        if (allocation.SetIndex >= 0)
        {
            ExFatDirectoryEntries.UpdateSetChecksum(directory.Data, allocation.SetIndex);
        }

        directory.Changed = true;
    }

    /// <summary>
    /// Resolve and claim clusters of allocation in directory entry at index. Entry is updated, if data length is
    /// invalid or clusters can't be used. Returns clusters, if directory entry set must be deleted and if entry was
    /// changed.
    /// </summary>
    private (List<uint> Clusters, bool Delete, bool Changed) ResolveEntryAllocation(DirectoryState directory,
        int index, int flagsOffset, bool isStream, bool isDirectory, string path)
    {
        var entry = directory.GetEntry(index);
        var flags = entry[flagsOffset];
        if ((flags & ExFatDirectoryEntries.FlagAllocationPossible) == 0)
        {
            return ([], false, false);
        }

        var name = isDirectory ? "Directory" : isStream ? "File" : "Allocation";
        var noFatChain = (flags & ExFatDirectoryEntries.FlagNoFatChain) != 0;
        var firstCluster = ExFatDirectoryEntries.ReadFirstCluster(entry);
        var dataLength = ExFatDirectoryEntries.ReadDataLength(entry);
        var validDataLength = isStream ? BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]) : dataLength;
        var changed = false;

        if (validDataLength > dataLength)
        {
            AddIssue("ValidDataLength", firstCluster, path,
                $"{name} has valid data length {validDataLength} larger than data length {dataLength}");
            validDataLength = dataLength;
            ExFatDirectoryEntries.WriteValidDataLength(entry, validDataLength);
            changed = true;
        }

        if (dataLength == 0)
        {
            if (firstCluster != 0)
            {
                AddIssue("EmptyFileCluster", firstCluster, path,
                    $"{name} has data length 0, but uses cluster {firstCluster}. First cluster is set to 0", true);
                ExFatDirectoryEntries.WriteFirstCluster(entry, 0);
                entry[flagsOffset] = (byte)(flags & ~ExFatDirectoryEntries.FlagNoFatChain);
                changed = true;
            }

            return ([], false, changed);
        }

        if (!IsUsable(firstCluster, noFatChain))
        {
            var invalid = DescribeInvalidCluster(firstCluster, noFatChain);
            if (isDirectory)
            {
                AddIssue("InvalidDirectoryCluster", firstCluster, path,
                    $"Directory uses {invalid}, directory entry is removed");
                return ([], true, changed);
            }

            AddIssue(isStream ? "InvalidFileCluster" : "InvalidAllocationCluster", firstCluster, path,
                $"{name} uses {invalid}, {(isStream ? "file is truncated to 0 bytes" : "allocation is removed")}");
            ExFatDirectoryEntries.WriteFirstCluster(entry, 0);
            ExFatDirectoryEntries.WriteDataLength(entry, 0);
            if (isStream)
            {
                ExFatDirectoryEntries.WriteValidDataLength(entry, 0);
            }

            entry[flagsOffset] = (byte)(flags & ~ExFatDirectoryEntries.FlagNoFatChain);
            return ([], false, true);
        }

        var count = (long)Math.Min((dataLength + (ulong)ClusterSize - 1) / (ulong)ClusterSize, Layout.ClusterCount);
        var clusters = noFatChain
            ? ClaimContiguous(firstCluster, count, path)
            : FollowChain(firstCluster, count, path);

        if (!noFatChain && clusters.Count == count && _fat[clusters[^1]] != ExFatDoctorVolume.EndOfChain)
        {
            AddIssue("ChainTooLong", clusters[^1], path,
                $"{name} has data length {dataLength} using {count} clusters, but its cluster chain continues after cluster {clusters[^1]}. Chain is truncated");
            SetEntry(clusters[^1], ExFatDoctorVolume.EndOfChain);
        }

        var usableLength = (ulong)clusters.Count * (ulong)ClusterSize;
        if (usableLength < dataLength)
        {
            AddIssue(isDirectory ? "DirectorySize" : "DataLength", firstCluster, path,
                $"{name} has data length {dataLength}, but only {clusters.Count} clusters can be used. Data length is set to {usableLength}");
            ExFatDirectoryEntries.WriteDataLength(entry, usableLength);
            if (isStream && validDataLength > usableLength)
            {
                ExFatDirectoryEntries.WriteValidDataLength(entry, usableLength);
            }

            changed = true;
        }

        CheckAllocated(clusters, path, name);
        return (clusters, false, changed);
    }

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

    private async Task WriteChanges()
    {
        foreach (var directory in _directories.Where(x => x.Changed))
        {
            _log($"Writing directory '{directory.Path}'");
            await _volume.WriteClusters(directory.Clusters, directory.Data);
            _result.Written = true;
        }

        if (_upCaseRewrite != null)
        {
            _log("Writing up-case table");
            await _volume.WriteClusters(_upCaseClusters, _upCaseRewrite);
            _result.Written = true;
        }

        if (_fatChanged)
        {
            _log("Writing file allocation table");
            await _volume.WriteFat(_volume.ActiveFat, _fat);
            _result.Written = true;
        }

        if (!_newBitmap.AsSpan().SequenceEqual(_bitmap))
        {
            _log("Writing allocation bitmap");
            _newBitmap.CopyTo(_bitmapData, 0);
            await _volume.WriteClusters(_bitmapClusters, _bitmapData);
            _result.Written = true;
        }

        // dirty flag is cleared, when all errors are fixed
        var clearDirty = (_volume.BootSector.VolumeFlags & ExFatBootSector.VolumeFlagVolumeDirty) != 0 &&
                         !_hasUnfixedErrors;
        if (!clearDirty && !_updatePercentInUse)
        {
            return;
        }

        _log("Updating boot regions");
        await ExFatBootSector.UpdateBootRegions(_volume.Stream, _volume.Offset, Layout.BytesPerSector, bytes =>
        {
            if (clearDirty)
            {
                var flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(106));
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(106),
                    (ushort)(flags & ~ExFatBootSector.VolumeFlagVolumeDirty));
            }

            if (_updatePercentInUse)
            {
                bytes[112] = _percentInUse;
            }
        });
        _result.Written = true;
    }

    private void UpdateStats()
    {
        var stats = _result.Stats;
        stats.ClusterSize = ClusterSize;
        stats.Clusters = Layout.ClusterCount;
        stats.UsedClusters = _ownedClusters;
        stats.FreeClusters = Layout.ClusterCount - CountAllocated(_newBitmap);
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            if (_fat[cluster] == ExFatDoctorVolume.BadCluster)
            {
                stats.BadClusters++;
            }
        }
    }
}

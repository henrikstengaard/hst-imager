using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

public enum Fat32DoctorMode
{
    Check,
    Repair
}

/// <summary>
/// Issue found by FAT32 doctor.
/// </summary>
/// <param name="Type">Type of issue, e.g. "LostChain".</param>
/// <param name="Cluster">Cluster or sector issue was found in, 0 if not related to a cluster.</param>
/// <param name="Path">Path to directory or file, if issue is related to a directory or file.</param>
/// <param name="Message">Message.</param>
/// <param name="Warning">Issue is a warning, not an error.</param>
/// <param name="Fixed">Issue was fixed by repair.</param>
public record Fat32Issue(string Type, uint Cluster, string Path, string Message, bool Warning, bool Fixed);

public class Fat32DoctorStats
{
    public int Directories { get; set; }
    public int Files { get; set; }
    public long ClusterSize { get; set; }
    public long Clusters { get; set; }
    public long UsedClusters { get; set; }
    public long FreeClusters { get; set; }
    public long BadClusters { get; set; }
    public int LostChains { get; set; }
    public long LostClusters { get; set; }
}

public class Fat32DoctorResult
{
    public List<Fat32Issue> Issues { get; } = [];
    public Fat32DoctorStats Stats { get; } = new();

    /// <summary>
    /// File system couldn't be checked, e.g. no valid boot sector was found.
    /// </summary>
    public bool Failed { get; set; }

    /// <summary>
    /// Changes were written to file system by repair.
    /// </summary>
    public bool Written { get; set; }
}

/// <summary>
/// Checks and repairs FAT32 file systems: boot sector and backup boot sector, file allocation tables, directories,
/// cluster chains, lost cluster chains and file system info sector. Check runs the same repairs in memory without
/// writing anything, so issues found by check and repair are the same.
/// </summary>
public class Fat32Doctor
{
    /// <summary>
    /// Max number of issues of same type added. Remaining issues are summarized in one issue.
    /// </summary>
    private const int MaxIssuesPerType = 50;

    /// <summary>
    /// Max number of directories created for lost chains, e.g. FOUND.000 to FOUND.999.
    /// </summary>
    private const int MaxFoundDirectories = 1000;

    private readonly Fat32DoctorVolume _volume;
    private readonly bool _repair;
    private readonly Action<string> _log;
    private readonly Action<long, long> _progress;
    private readonly Fat32DoctorResult _result = new();
    private readonly Dictionary<string, int> _issueCounts = new();
    private readonly List<DirectoryState> _directories = [];
    private uint[] _fat;
    private BitArray _owned;
    private long _usedClusters;
    private long _ownedClusters;
    private bool _fatChanged;
    private uint _diskFreeClusters;

    private Fat32Doctor(Fat32DoctorVolume volume, bool repair, Action<string> log, Action<long, long> progress)
    {
        _volume = volume;
        _repair = repair;
        _log = log ?? (_ => { });
        _progress = progress ?? ((_, _) => { });
    }

    private Fat32Layout Layout => _volume.Layout;

    /// <summary>
    /// Directory read with its clusters and data, which is written back by repair, if changed.
    /// </summary>
    private class DirectoryState(uint firstCluster, string path, List<uint> clusters, byte[] data)
    {
        public uint FirstCluster { get; } = firstCluster;
        public string Path { get; } = path;
        public List<uint> Clusters { get; } = clusters;
        public byte[] Data { get; set; } = data;
        public bool Changed { get; set; }

        public Span<byte> GetEntry(int index) =>
            Data.AsSpan(index * Fat32DirectoryEntries.EntrySize, Fat32DirectoryEntries.EntrySize);
    }

    private record DirectoryWork(DirectoryState Directory, uint ParentCluster);

    /// <summary>
    /// Check or repair FAT32 file system at offset in stream.
    /// </summary>
    public static async Task<Fat32DoctorResult> Run(Stream stream, long offset, Fat32DoctorMode mode,
        Action<string> log, Action<long, long> progress, CancellationToken token)
    {
        var volumeResult = await Fat32DoctorVolume.Open(stream, offset, token);
        if (volumeResult.IsFaulted)
        {
            var result = new Fat32DoctorResult { Failed = true };
            result.Issues.Add(new Fat32Issue("BootSector", 0, null, volumeResult.Error.Message, false, false));
            return result;
        }

        var doctor = new Fat32Doctor(volumeResult.Value, mode == Fat32DoctorMode.Repair, log, progress);
        await doctor.Run(token);
        return doctor._result;
    }

    private async Task Run(CancellationToken token)
    {
        _log($"FAT32 file system with {Layout.ClusterCount} clusters of {Layout.ClusterSize} bytes, {Layout.NumberOfFats} file allocation tables, root directory at cluster {Layout.RootCluster}");

        await CheckBootSectors();
        await ReadFats(token);
        CheckFatEntries();

        _owned = new BitArray((int)Math.Min(int.MaxValue, (long)_volume.MaxCluster + 1));
        _usedClusters = Enumerable.Range(2, (int)_volume.MaxCluster - 1)
            .LongCount(x => Fat32DoctorVolume.IsUsed(_fat[x]));

        var root = await CheckDirectories(token);
        if (root != null)
        {
            CheckLostChains(root);
        }

        if (_repair)
        {
            await WriteChanges();
        }

        await CheckFsInfo(token);
        UpdateStats();
        AddSummaries();
    }

    private void AddIssue(string type, uint cluster, string path, string message, bool warning = false,
        bool canFix = true)
    {
        var isFixed = _repair && canFix;
        _issueCounts[type] = _issueCounts.GetValueOrDefault(type) + 1;
        _log($"{(warning ? "Warning" : "Error")}: {message}{(path == null ? string.Empty : $" '{path}'")}{(isFixed ? " (fixed)" : string.Empty)}");
        if (_issueCounts[type] <= MaxIssuesPerType)
        {
            _result.Issues.Add(new Fat32Issue(type, cluster, path, message, warning, isFixed));
        }
    }

    private void AddSummaries()
    {
        foreach (var (type, count) in _issueCounts.Where(x => x.Value > MaxIssuesPerType))
        {
            var first = _result.Issues.First(x => x.Type == type);
            _result.Issues.Add(new Fat32Issue(type, 0, null,
                $"{count - MaxIssuesPerType} more issue(s) of type '{type}', see log for details", first.Warning,
                first.Fixed));
        }
    }

    private async Task CheckBootSectors()
    {
        if (!_volume.BootSectorValid)
        {
            AddIssue("BootSector", 0, null,
                $"Boot sector is invalid, backup boot sector at sector {_volume.BackupBootSector} is valid");
            if (_repair)
            {
                // boot sector, file system info sector and boot code are restored from their backups
                var count = Math.Min(3, Math.Max(1, Layout.ReservedSectors - _volume.BackupBootSector));
                var backup = await _volume.ReadSectors(_volume.BackupBootSector, count, CancellationToken.None);
                await _volume.WriteSectors(0, backup);
                _result.Written = true;
            }

            return;
        }

        if (_volume.BackupBootSector == 0)
        {
            AddIssue("BackupBootSector", 0, null, "File system doesn't have a backup boot sector", true, false);
            return;
        }

        if (!_volume.BackupBootSectorValid)
        {
            AddIssue("BackupBootSector", (uint)_volume.BackupBootSector, null,
                $"Backup boot sector at sector {_volume.BackupBootSector} is invalid", true);
        }
        else if (!_volume.BootSector.AsSpan().SequenceEqual(_volume.BackupBootSectorBytes))
        {
            AddIssue("BackupBootSector", (uint)_volume.BackupBootSector, null,
                $"Backup boot sector at sector {_volume.BackupBootSector} is different from boot sector", true);
        }
        else
        {
            return;
        }

        if (_repair)
        {
            await _volume.WriteSectors(_volume.BackupBootSector, _volume.BootSector);
            _result.Written = true;
        }
    }

    /// <summary>
    /// Read file allocation tables. Active fat is used and entries, which are invalid in active fat, are taken
    /// from other fats, if valid there. Fats are compared, if mirroring is enabled.
    /// </summary>
    private async Task ReadFats(CancellationToken token)
    {
        _log("Reading file allocation tables");
        _fat = await _volume.ReadFat(_volume.ActiveFat, token);
        _diskFreeClusters = CountFreeClusters();

        if (Layout.IsMirroringDisabled)
        {
            return;
        }

        for (var fatNumber = 0; fatNumber < Layout.NumberOfFats; fatNumber++)
        {
            if (fatNumber == _volume.ActiveFat)
            {
                continue;
            }

            token.ThrowIfCancellationRequested();

            var copy = await _volume.ReadFat(fatNumber, token);
            long differences = 0;
            for (var cluster = 2; cluster < _fat.Length; cluster++)
            {
                if ((copy[cluster] & Fat32DoctorVolume.EntryMask) == (_fat[cluster] & Fat32DoctorVolume.EntryMask))
                {
                    continue;
                }

                differences++;
                if (!_volume.IsValidEntry(_fat[cluster]) && _volume.IsValidEntry(copy[cluster]))
                {
                    _fat[cluster] = copy[cluster];
                }
            }

            if (differences > 0)
            {
                AddIssue("FatMismatch", 0, null,
                    $"File allocation table {fatNumber + 1} is different from file allocation table {_volume.ActiveFat + 1} in {differences} entries");
                _fatChanged = true;
            }
        }
    }

    private void CheckFatEntries()
    {
        var media = _volume.BootSectorValid ? _volume.BootSector[0x15] : _volume.BackupBootSectorBytes[0x15];
        if ((_fat[0] & 0x0FFFFF00) != 0x0FFFFF00 || (_fat[0] & 0xff) != media)
        {
            AddIssue("MediaEntry", 0, null,
                $"File allocation table entry 0 has value 0x{_fat[0]:x8}, expected media byte 0x{media:x2}", true);
            _fat[0] = 0x0FFFFF00U | media;
            _fatChanged = true;
        }

        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            if (_volume.IsValidEntry(_fat[cluster]))
            {
                continue;
            }

            AddIssue("InvalidFatEntry", cluster, null,
                $"Cluster {cluster} points to invalid cluster {_fat[cluster] & Fat32DoctorVolume.EntryMask}");
            SetEntry(cluster, Fat32DoctorVolume.EndOfChainMarker);
        }
    }

    /// <summary>
    /// Set fat entry keeping reserved upper 4 bits.
    /// </summary>
    private void SetEntry(uint cluster, uint value)
    {
        _fat[cluster] = (_fat[cluster] & ~Fat32DoctorVolume.EntryMask) | (value & Fat32DoctorVolume.EntryMask);
        _fatChanged = true;
    }

    private uint GetEntry(uint cluster) => _fat[cluster] & Fat32DoctorVolume.EntryMask;

    private bool IsFree(uint cluster) => GetEntry(cluster) == 0;

    private bool IsUsable(uint cluster) =>
        _volume.IsPointer(cluster) && Fat32DoctorVolume.IsUsed(_fat[cluster]) && !_owned[(int)cluster];

    /// <summary>
    /// Follow and claim chain starting with first cluster. Chain is truncated at clusters, which are free, bad or
    /// already used by this or another chain.
    /// </summary>
    private List<uint> FollowChain(uint firstCluster, string path)
    {
        var clusters = new List<uint>();
        var cluster = firstCluster;
        while (true)
        {
            _owned[(int)cluster] = true;
            _ownedClusters++;
            clusters.Add(cluster);

            var next = GetEntry(cluster);
            if (next >= Fat32DoctorVolume.EndOfChain || !_volume.IsPointer(next))
            {
                break;
            }

            if (_owned[(int)next])
            {
                AddIssue(clusters.Contains(next) ? "ChainLoop" : "CrossLinkedChain", next, path,
                    clusters.Contains(next)
                        ? $"Cluster chain loops back to cluster {next}, chain is truncated at cluster {cluster}"
                        : $"Cluster chain is cross-linked with another chain at cluster {next}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, Fat32DoctorVolume.EndOfChainMarker);
                break;
            }

            if (!Fat32DoctorVolume.IsUsed(_fat[next]))
            {
                AddIssue("FreeClusterInChain", next, path,
                    $"Cluster chain continues with {(IsFree(next) ? "free" : "bad")} cluster {next}, chain is truncated at cluster {cluster}");
                SetEntry(cluster, Fat32DoctorVolume.EndOfChainMarker);
                break;
            }

            cluster = next;
        }

        ReportProgress();
        return clusters;
    }

    private void ReportProgress() => _progress(Math.Min(_ownedClusters, _usedClusters), _usedClusters);

    /// <summary>
    /// Free clusters in chain from index.
    /// </summary>
    private void FreeClusters(List<uint> clusters, int index)
    {
        for (var i = index; i < clusters.Count; i++)
        {
            SetEntry(clusters[i], 0);
            _owned[(int)clusters[i]] = false;
            _ownedClusters--;
        }

        clusters.RemoveRange(index, clusters.Count - index);
    }

    private async Task<DirectoryState> ReadDirectory(uint firstCluster, string path, CancellationToken token)
    {
        var clusters = FollowChain(firstCluster, path);
        var data = new byte[clusters.Count * Layout.ClusterSize];
        await _volume.ReadClusters(clusters, data, token);
        var directory = new DirectoryState(firstCluster, path, clusters, data);
        _directories.Add(directory);
        return directory;
    }

    /// <summary>
    /// Check root directory and all directories and files in it. Returns root directory or null, if root
    /// directory can't be read.
    /// </summary>
    private async Task<DirectoryState> CheckDirectories(CancellationToken token)
    {
        _log("Checking directories and files");

        var rootCluster = Layout.RootCluster;
        if (!Fat32DoctorVolume.IsUsed(_fat[rootCluster]))
        {
            AddIssue("RootDirectory", rootCluster, "/",
                $"Root directory cluster {rootCluster} is {(IsFree(rootCluster) ? "free" : "marked bad")} in file allocation table");
            SetEntry(rootCluster, Fat32DoctorVolume.EndOfChainMarker);
            _usedClusters++;
        }

        var root = await ReadDirectory(rootCluster, "/", token);
        var queue = new Queue<DirectoryWork>();
        queue.Enqueue(new DirectoryWork(root, 0));

        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var work = queue.Dequeue();
            await CheckDirectory(work, queue, token);
        }

        return root;
    }

    private async Task CheckDirectory(DirectoryWork work, Queue<DirectoryWork> queue, CancellationToken token)
    {
        var directory = work.Directory;
        var isRoot = directory.FirstCluster == Layout.RootCluster && directory.Path == "/";
        var listing = Fat32DirectoryEntries.Read(directory.Data);

        if (listing.OrphanLongNameIndexes.Count > 0)
        {
            AddIssue("OrphanLongName", directory.FirstCluster, directory.Path,
                $"Directory has {listing.OrphanLongNameIndexes.Count} long name entries without a valid short name entry",
                true);
            foreach (var index in listing.OrphanLongNameIndexes)
            {
                directory.GetEntry(index)[0] = Fat32DirectoryEntries.DeletedMarker;
            }

            directory.Changed = true;
        }

        if (!isRoot)
        {
            CheckDotEntries(directory, listing, work.ParentCluster);
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in listing.Entries)
        {
            if (entry.IsDotEntry)
            {
                if (isRoot)
                {
                    AddIssue("DotEntryInRoot", directory.FirstCluster, directory.Path,
                        $"Root directory contains '{entry.ShortName}' entry", true, false);
                }

                continue;
            }

            var path = isRoot ? $"/{entry.Name}" : $"{directory.Path}/{entry.Name}";
            var rawEntry = directory.GetEntry(entry.Index);

            if (!Fat32DirectoryEntries.IsValidShortName(rawEntry))
            {
                AddIssue("InvalidName", directory.FirstCluster, path,
                    $"Short name '{entry.ShortName}' contains invalid characters", true, false);
            }

            if (!names.Add(entry.Name) || (entry.Name != entry.ShortName && !names.Add(entry.ShortName)))
            {
                AddIssue("DuplicateName", directory.FirstCluster, path,
                    $"Directory contains more than one entry with name '{entry.Name}'", true, false);
            }

            if (entry.IsDirectory)
            {
                await CheckSubdirectory(directory, entry, path, queue, token);
            }
            else
            {
                CheckFile(directory, entry, path);
            }
        }

        if (!isRoot)
        {
            _result.Stats.Directories++;
        }
    }

    private void CheckDotEntries(DirectoryState directory, Fat32DirectoryListing listing, uint parentCluster)
    {
        var dot = listing.Entries.FirstOrDefault(x => x.ShortName == ".");
        var dotDot = listing.Entries.FirstOrDefault(x => x.ShortName == "..");

        if (dot == null || dotDot == null)
        {
            AddIssue("MissingDotEntry", directory.FirstCluster, directory.Path,
                $"Directory doesn't have '{(dot == null ? "." : "..")}' entry", false, false);
        }

        if (dot != null && dot.Cluster != directory.FirstCluster)
        {
            AddIssue("DotEntry", directory.FirstCluster, directory.Path,
                $"Directory '.' entry points to cluster {dot.Cluster}, expected {directory.FirstCluster}");
            Fat32DirectoryEntries.SetCluster(directory.GetEntry(dot.Index), directory.FirstCluster);
            directory.Changed = true;
        }

        // '..' entry in directory in root directory points to cluster 0, some implementations use root cluster
        var parentIsRoot = parentCluster == Layout.RootCluster;
        if (dotDot != null && dotDot.Cluster != (parentIsRoot ? 0 : parentCluster) &&
            !(parentIsRoot && dotDot.Cluster == Layout.RootCluster))
        {
            var expected = parentIsRoot ? 0 : parentCluster;
            AddIssue("DotDotEntry", directory.FirstCluster, directory.Path,
                $"Directory '..' entry points to cluster {dotDot.Cluster}, expected {expected}");
            Fat32DirectoryEntries.SetCluster(directory.GetEntry(dotDot.Index), expected);
            directory.Changed = true;
        }
    }

    private async Task CheckSubdirectory(DirectoryState directory, Fat32DirectoryEntry entry, string path,
        Queue<DirectoryWork> queue, CancellationToken token)
    {
        if (entry.Size != 0)
        {
            AddIssue("DirectorySize", directory.FirstCluster, path,
                $"Directory has size {entry.Size}, expected 0", true);
            Fat32DirectoryEntries.SetSize(directory.GetEntry(entry.Index), 0);
            directory.Changed = true;
        }

        if (!IsUsable(entry.Cluster))
        {
            AddIssue("InvalidDirectoryCluster", entry.Cluster, path,
                $"Directory uses {DescribeInvalidCluster(entry.Cluster)}, directory entry is removed");
            DeleteEntry(directory, entry);
            return;
        }

        var subdirectory = await ReadDirectory(entry.Cluster, path, token);
        queue.Enqueue(new DirectoryWork(subdirectory, directory.FirstCluster));
    }

    private void CheckFile(DirectoryState directory, Fat32DirectoryEntry entry, string path)
    {
        _result.Stats.Files++;
        var rawEntry = directory.GetEntry(entry.Index);

        if (entry.Cluster == 0)
        {
            if (entry.Size != 0)
            {
                AddIssue("FileSize", directory.FirstCluster, path,
                    $"File has size {entry.Size} bytes, but doesn't have any clusters. Size is set to 0");
                Fat32DirectoryEntries.SetSize(rawEntry, 0);
                directory.Changed = true;
            }

            return;
        }

        if (!IsUsable(entry.Cluster))
        {
            AddIssue("InvalidFileCluster", entry.Cluster, path,
                $"File uses {DescribeInvalidCluster(entry.Cluster)}, file is truncated to 0 bytes");
            Fat32DirectoryEntries.SetCluster(rawEntry, 0);
            Fat32DirectoryEntries.SetSize(rawEntry, 0);
            directory.Changed = true;
            return;
        }

        var clusters = FollowChain(entry.Cluster, path);
        var expectedClusters = (int)((entry.Size + Layout.ClusterSize - 1) / Layout.ClusterSize);

        if (clusters.Count > expectedClusters)
        {
            AddIssue("ChainTooLong", entry.Cluster, path,
                $"File has size {entry.Size} bytes using {expectedClusters} clusters, but its cluster chain has {clusters.Count} clusters. Chain is truncated");
            if (expectedClusters == 0)
            {
                FreeClusters(clusters, 0);
                Fat32DirectoryEntries.SetCluster(rawEntry, 0);
                directory.Changed = true;
            }
            else
            {
                SetEntry(clusters[expectedClusters - 1], Fat32DoctorVolume.EndOfChainMarker);
                FreeClusters(clusters, expectedClusters);
            }
        }
        else if (clusters.Count < expectedClusters)
        {
            var size = (uint)Math.Min(uint.MaxValue, clusters.Count * Layout.ClusterSize);
            AddIssue("FileSize", entry.Cluster, path,
                $"File has size {entry.Size} bytes, but its cluster chain only has {clusters.Count} clusters. Size is set to {size} bytes");
            Fat32DirectoryEntries.SetSize(rawEntry, size);
            directory.Changed = true;
        }
    }

    private string DescribeInvalidCluster(uint cluster)
    {
        if (!_volume.IsPointer(cluster))
        {
            return $"invalid cluster {cluster}";
        }

        if (_owned[(int)cluster])
        {
            return $"cluster {cluster}, which is already used by another directory or file";
        }

        return IsFree(cluster) ? $"free cluster {cluster}" : $"bad cluster {cluster}";
    }

    private static void DeleteEntry(DirectoryState directory, Fat32DirectoryEntry entry)
    {
        foreach (var index in entry.LongNameIndexes.Append(entry.Index))
        {
            directory.GetEntry(index)[0] = Fat32DirectoryEntries.DeletedMarker;
        }

        directory.Changed = true;
    }

    /// <summary>
    /// Find used clusters not used by any directory or file. Repair saves lost chains as files in a FOUND.nnn
    /// directory in root directory.
    /// </summary>
    private void CheckLostChains(DirectoryState root)
    {
        _log("Checking for lost cluster chains");

        var maxCluster = _volume.MaxCluster;
        var referenced = new BitArray(_owned.Length);
        var lostClusters = 0L;
        for (var cluster = 2U; cluster <= maxCluster; cluster++)
        {
            if (!IsLost(cluster))
            {
                continue;
            }

            lostClusters++;
            var next = GetEntry(cluster);
            if (_volume.IsPointer(next) && IsLost(next) && next != cluster)
            {
                referenced[(int)next] = true;
            }
        }

        if (lostClusters == 0)
        {
            return;
        }

        // chains start with lost clusters not referenced by other lost clusters. clusters in loops without a start
        // are left, which are claimed as chains starting at first cluster left
        var chains = new List<List<uint>>();
        for (var pass = 0; pass < 2; pass++)
        {
            for (var cluster = 2U; cluster <= maxCluster; cluster++)
            {
                if (IsLost(cluster) && (pass == 1 || !referenced[(int)cluster]))
                {
                    chains.Add(FollowChain(cluster, null));
                }
            }
        }

        _result.Stats.LostChains = chains.Count;
        _result.Stats.LostClusters = lostClusters;

        foreach (var chain in chains)
        {
            AddIssue("LostChain", chain[0], null,
                $"Lost cluster chain with {chain.Count} clusters starting at cluster {chain[0]}");
        }

        SaveLostChains(root, chains);
    }

    private bool IsLost(uint cluster) => Fat32DoctorVolume.IsUsed(_fat[cluster]) && !_owned[(int)cluster];

    /// <summary>
    /// Save lost chains as files FILEnnnn.CHK in a new FOUND.nnn directory in root directory.
    /// </summary>
    private void SaveLostChains(DirectoryState root, List<List<uint>> chains)
    {
        var rootListing = Fat32DirectoryEntries.Read(root.Data);
        var existingNames = rootListing.Entries.Select(x => x.ShortName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var foundNumber = Enumerable.Range(0, MaxFoundDirectories)
            .FirstOrDefault(x => !existingNames.Contains($"FOUND.{x:D3}"), -1);
        if (foundNumber < 0)
        {
            AddIssue("LostChainsNotSaved", 0, null,
                "Lost cluster chains can't be saved, root directory already contains FOUND.000 to FOUND.999", false,
                false);
            return;
        }

        // found directory has '.' and '..' entries and an entry for each lost chain
        var chainCount = Math.Min(chains.Count, 10000);
        var entries = 2 + chainCount;
        var entriesPerCluster = (int)(Layout.ClusterSize / Fat32DirectoryEntries.EntrySize);
        var clusterCount = (entries + entriesPerCluster - 1) / entriesPerCluster;
        var foundClusters = AllocateClusters(clusterCount);
        if (foundClusters == null)
        {
            AddIssue("LostChainsNotSaved", 0, null,
                "Lost cluster chains can't be saved, file system doesn't have free clusters for FOUND directory",
                false, false);
            return;
        }

        var rootIndex = GetFreeEntryIndex(root, rootListing);
        if (rootIndex < 0)
        {
            AddIssue("LostChainsNotSaved", 0, null,
                "Lost cluster chains can't be saved, root directory can't be extended", false, false);
            foreach (var cluster in foundClusters)
            {
                SetEntry(cluster, 0);
                _owned[(int)cluster] = false;
            }

            return;
        }

        var now = DateTime.Now;
        var foundName = $"FOUND.{foundNumber:D3}";
        var data = new byte[clusterCount * Layout.ClusterSize];
        Fat32DirectoryEntries.Create(".          ", Fat32DirectoryEntries.AttributeDirectory, foundClusters[0], 0,
            now).CopyTo(data, 0);
        Fat32DirectoryEntries.Create("..         ", Fat32DirectoryEntries.AttributeDirectory, 0, 0, now)
            .CopyTo(data, Fat32DirectoryEntries.EntrySize);
        for (var i = 0; i < chainCount; i++)
        {
            var chain = chains[i];
            var size = (uint)Math.Min(uint.MaxValue, chain.Count * Layout.ClusterSize);
            Fat32DirectoryEntries.Create($"FILE{i:D4}CHK", Fat32DirectoryEntries.AttributeArchive, chain[0], size,
                    now)
                .CopyTo(data, (2 + i) * Fat32DirectoryEntries.EntrySize);
        }

        var foundDirectory = new DirectoryState(foundClusters[0], $"/{foundName}", foundClusters, data)
        {
            Changed = true
        };
        _directories.Add(foundDirectory);

        Fat32DirectoryEntries.Create($"FOUND   {foundNumber:D3}", Fat32DirectoryEntries.AttributeDirectory,
            foundClusters[0], 0, now).CopyTo(root.GetEntry(rootIndex));
        root.Changed = true;

        _log($"Lost cluster chains are saved as files in '{foundDirectory.Path}'");
        if (chainCount < chains.Count)
        {
            AddIssue("LostChainsNotSaved", 0, null,
                $"Only {chainCount} of {chains.Count} lost cluster chains are saved", false, false);
        }
    }

    /// <summary>
    /// Allocate chain of free clusters. Returns null, if there are not enough free clusters.
    /// </summary>
    private List<uint> AllocateClusters(int count)
    {
        var clusters = new List<uint>();
        for (var cluster = 2U; cluster <= _volume.MaxCluster && clusters.Count < count; cluster++)
        {
            if (IsFree(cluster) && !_owned[(int)cluster])
            {
                clusters.Add(cluster);
            }
        }

        if (clusters.Count < count)
        {
            return null;
        }

        for (var i = 0; i < clusters.Count; i++)
        {
            SetEntry(clusters[i], i + 1 < clusters.Count ? clusters[i + 1] : Fat32DoctorVolume.EndOfChainMarker);
            _owned[(int)clusters[i]] = true;
        }

        return clusters;
    }

    /// <summary>
    /// Get index of free entry in directory. Directory is extended with a new cluster, if it doesn't have a free
    /// entry. Returns -1, if there are no free clusters.
    /// </summary>
    private int GetFreeEntryIndex(DirectoryState directory, Fat32DirectoryListing listing)
    {
        var count = directory.Data.Length / Fat32DirectoryEntries.EntrySize;
        for (var index = 0; index < count; index++)
        {
            var first = directory.GetEntry(index)[0];
            if (first == 0 || first == Fat32DirectoryEntries.DeletedMarker)
            {
                // entries after end of directory entry must be 0, so new entry is placed at end of directory
                return index >= listing.EndIndex ? listing.EndIndex : index;
            }
        }

        var newClusters = AllocateClusters(1);
        if (newClusters == null)
        {
            return -1;
        }

        SetEntry(directory.Clusters[^1], newClusters[0]);
        directory.Clusters.Add(newClusters[0]);
        var data = new byte[directory.Data.Length + Layout.ClusterSize];
        directory.Data.CopyTo(data, 0);
        directory.Data = data;
        return count;
    }

    private async Task WriteChanges()
    {
        foreach (var directory in _directories.Where(x => x.Changed))
        {
            _log($"Writing directory '{directory.Path}'");
            await _volume.WriteClusters(directory.Clusters, directory.Data);
            _result.Written = true;
        }

        if (_fatChanged)
        {
            _log("Writing file allocation tables");
            await _volume.WriteFat(_fat);
            _result.Written = true;
        }
    }

    /// <summary>
    /// Check free cluster count in file system info sector and its backup. Repair writes file system info sectors
    /// with free cluster count and next free cluster from file allocation table.
    /// </summary>
    private async Task CheckFsInfo(CancellationToken token)
    {
        // check compares with file allocation table on disk, as changes are only simulated by check. repair
        // compares with repaired file allocation table, which is written to disk
        var freeClusters = _repair ? CountFreeClusters() : _diskFreeClusters;
        var nextFree = uint.MaxValue;
        for (var cluster = 2U; cluster <= _volume.MaxCluster && nextFree == uint.MaxValue; cluster++)
        {
            if (IsFree(cluster))
            {
                nextFree = cluster;
            }
        }

        var fsInfoSector = Layout.FsInfoSector;
        if (fsInfoSector <= 0 || fsInfoSector >= Layout.ReservedSectors)
        {
            AddIssue("FsInfo", 0, null, $"File system info sector {fsInfoSector} is invalid", true, false);
            return;
        }

        var sectors = new List<(int Sector, string Name)> { (fsInfoSector, "File system info sector") };
        if (_volume.BackupBootSector > 0 && _volume.BackupBootSector + fsInfoSector < Layout.ReservedSectors)
        {
            sectors.Add((_volume.BackupBootSector + fsInfoSector, "Backup file system info sector"));
        }

        foreach (var (sector, name) in sectors)
        {
            // boot sector repair restores file system info sector from backup, so it's read after repair
            var bytes = await _volume.ReadSectors(sector, 1, token);
            var span = bytes.AsSpan();
            var isValid = BinaryPrimitives.ReadUInt32LittleEndian(span) == 0x41615252 &&
                          BinaryPrimitives.ReadUInt32LittleEndian(span[0x1e4..]) == 0x61417272;
            var storedFree = BinaryPrimitives.ReadUInt32LittleEndian(span[0x1e8..]);
            var storedNextFree = BinaryPrimitives.ReadUInt32LittleEndian(span[0x1ec..]);

            if (!isValid)
            {
                AddIssue("FsInfo", (uint)sector, null, $"{name} at sector {sector} is invalid", true);
            }
            else if (storedFree != freeClusters && storedFree != uint.MaxValue)
            {
                AddIssue("FreeClusterCount", (uint)sector, null,
                    $"{name} has free cluster count {(storedFree == uint.MaxValue ? "unknown" : storedFree)}, file allocation table has {freeClusters} free clusters",
                    true);
            }
            else if (storedNextFree != uint.MaxValue && storedNextFree > _volume.MaxCluster)
            {
                AddIssue("NextFreeCluster", (uint)sector, null,
                    $"{name} has invalid next free cluster {storedNextFree}", true);
            }
            else
            {
                continue;
            }

            if (!_repair)
            {
                continue;
            }

            if (!isValid)
            {
                Array.Clear(bytes);
                BinaryPrimitives.WriteUInt32LittleEndian(span, 0x41615252);
                BinaryPrimitives.WriteUInt32LittleEndian(span[0x1e4..], 0x61417272);
                BinaryPrimitives.WriteUInt32LittleEndian(span[0x1fc..], 0xAA550000);
            }

            BinaryPrimitives.WriteUInt32LittleEndian(span[0x1e8..], freeClusters);
            BinaryPrimitives.WriteUInt32LittleEndian(span[0x1ec..], nextFree);
            await _volume.WriteSectors(sector, bytes);
            _result.Written = true;
        }
    }

    private uint CountFreeClusters()
    {
        var freeClusters = 0U;
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            if (IsFree(cluster))
            {
                freeClusters++;
            }
        }

        return freeClusters;
    }

    private void UpdateStats()
    {
        var stats = _result.Stats;
        stats.ClusterSize = Layout.ClusterSize;
        stats.Clusters = Layout.ClusterCount;
        for (var cluster = 2U; cluster <= _volume.MaxCluster; cluster++)
        {
            var value = GetEntry(cluster);
            if (value == 0)
            {
                stats.FreeClusters++;
            }
            else if (value == Fat32DoctorVolume.BadCluster)
            {
                stats.BadClusters++;
            }
            else
            {
                stats.UsedClusters++;
            }
        }
    }
}

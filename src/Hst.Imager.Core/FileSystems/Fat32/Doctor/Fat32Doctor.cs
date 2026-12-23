using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// Checks and repairs FAT32 file systems: boot sector and backup boot sector, file allocation tables, directories,
/// cluster chains, lost cluster chains and file system info sector. Check runs the same repairs in memory without
/// writing anything, so issues found by check and repair are the same.
/// </summary>
public partial class Fat32Doctor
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

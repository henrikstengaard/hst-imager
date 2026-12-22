using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// Checks and repairs exFAT file systems: main and backup boot regions, file allocation table, allocation bitmap,
/// up-case table, directory entry sets, cluster chains and contiguous clusters of files and directories, lost
/// clusters and percent in use. Check runs the same repairs in memory without writing anything, so issues found by
/// check and repair are the same. Lost clusters, which are allocated, but not used by any file or directory, are
/// freed like chkdsk and fsck.exfat do. File systems with two file allocation tables (TexFAT) can only be checked.
/// </summary>
public partial class ExFatDoctor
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

using System.Collections;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Hst.Imager.Core.FileSystems.Ntfs.Doctor;

/// <summary>
/// Checking directory indexes.
/// </summary>
public partial class NtfsDoctor
{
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
}

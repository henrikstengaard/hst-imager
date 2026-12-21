using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace Hst.Imager.AvaloniaApp.ViewModels;

/// <summary>
/// File systems in rigid disk block of a partition layout: existing file systems not deleted and new file systems to
/// add or import, and existing file systems to delete.
/// </summary>
public class RdbFileSystems : IReadOnlyList<RdbFileSystemEntry>
{
    private readonly List<RdbFileSystemEntry> _fileSystems = [];
    private readonly List<RdbFileSystemEntry> _deletedFileSystems = [];

    /// <summary>
    /// Raised when file systems are changed by setting, adding or removing them.
    /// </summary>
    public event EventHandler? Changed;

    public int Count => _fileSystems.Count;

    public RdbFileSystemEntry this[int index] => _fileSystems[index];

    /// <summary>
    /// Existing file systems to delete from rigid disk block.
    /// </summary>
    public IReadOnlyList<RdbFileSystemEntry> Deleted => _deletedFileSystems;

    /// <summary>
    /// Rigid disk block has file systems to add, import, update or delete.
    /// </summary>
    public bool HasChanges => _deletedFileSystems.Count > 0 || _fileSystems.Any(x => x.IsNew || x.IsUpdated);

    /// <summary>
    /// Dos types of file systems in rigid disk block after pending file system changes, e.g. PFS3.
    /// </summary>
    public IReadOnlySet<string> DosTypes =>
        _fileSystems.Select(x => x.DosType).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public IEnumerator<RdbFileSystemEntry> GetEnumerator() => _fileSystems.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// Load existing file systems read from rigid disk block.
    /// </summary>
    internal void Load(IEnumerable<RdbFileSystemEntry> fileSystems) => _fileSystems.AddRange(fileSystems);

    /// <summary>
    /// Move new file systems from file systems of another layout.
    /// </summary>
    internal void Adopt(RdbFileSystems other)
    {
        _fileSystems.AddRange(other._fileSystems.Where(x => x.IsNew));
        other._fileSystems.Clear();
    }

    /// <summary>
    /// Set file systems of rigid disk block edited in file systems dialog.
    /// </summary>
    public void Set(IEnumerable<RdbFileSystemEntry> fileSystems, IEnumerable<RdbFileSystemEntry> deletedFileSystems)
    {
        var updatedFileSystems = fileSystems.ToList();
        var updatedDeletedFileSystems = deletedFileSystems.Where(x => x.IsExisting).ToList();
        _fileSystems.Clear();
        _fileSystems.AddRange(updatedFileSystems);
        _deletedFileSystems.Clear();
        _deletedFileSystems.AddRange(updatedDeletedFileSystems);
        OnChanged();
    }

    /// <summary>
    /// Get file system in rigid disk block with dos type, e.g. PDS3. Returns null, if rigid disk block doesn't have a
    /// file system with dos type.
    /// </summary>
    public RdbFileSystemEntry? Find(string dosType) => _fileSystems.FirstOrDefault(x =>
        string.Equals(x.DosType, dosType, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Add new file system to rigid disk block, e.g. imported for a new partition in partition dialog.
    /// </summary>
    public void Add(RdbFileSystemEntry fileSystem)
    {
        _fileSystems.Add(fileSystem);
        OnChanged();
    }

    /// <summary>
    /// Remove new file system from rigid disk block, which hasn't been added yet.
    /// </summary>
    public void Remove(RdbFileSystemEntry fileSystem)
    {
        if (fileSystem.IsNew && _fileSystems.Remove(fileSystem))
            OnChanged();
    }

    /// <summary>
    /// Dos types for new rigid disk block partitions, which are dos types of file systems in rigid disk block showing
    /// their names. PFS3 and PDS3 are also available without a file system in rigid disk block, if pfs3aio is
    /// downloaded from aminet.net, and SFS0 is available, if SmartFilesystem is downloaded from aminet.net.
    /// </summary>
    public List<PartitionTypeOption> GetDosTypeOptions(bool downloadPfs3Aio, bool downloadSmartFileSystem)
    {
        var common = PartitionTypes.RdbOptions.Where(x => !x.IsCustom)
            .Select(x => (Option: x, FileSystem: Find(x.Value)))
            .Where(x => x.FileSystem != null ||
                        (downloadPfs3Aio && PartitionFileSystems.IsPfs3(x.Option.Value.ToLowerInvariant())) ||
                        (downloadSmartFileSystem && PartitionFileSystems.IsSmartFileSystem(x.Option.Value)))
            .Select(x => new PartitionTypeOption
            {
                Title = x.FileSystem == null
                    ? $"{x.Option.Title}, download from aminet.net"
                    : $"{x.Option.Title}, {FormatName(x.FileSystem)}",
                Value = x.Option.Value
            });
        var other = _fileSystems
            .Where(x => x.DosType.Length == 4 &&
                        PartitionTypes.RdbOptions.All(o => !string.Equals(o.Value, x.DosType,
                            StringComparison.OrdinalIgnoreCase)))
            .GroupBy(x => x.DosType.ToUpperInvariant())
            .Select(x => new PartitionTypeOption
            {
                Title = $"{PartitionFileSystems.FormatDosType(x.Key)}, {FormatName(x.First())}",
                Value = x.Key
            });
        return common.Concat(other).ToList();
    }

    /// <summary>
    /// Format name of file system with version and whether it's new, e.g. pfs3aio 19.2 in Rigid Disk Block.
    /// </summary>
    public static string FormatName(RdbFileSystemEntry fileSystem)
    {
        var name = string.IsNullOrWhiteSpace(fileSystem.Name) ? "file system" : fileSystem.Name;
        var version = string.IsNullOrWhiteSpace(fileSystem.Version) ? string.Empty : $" {fileSystem.Version}";
        return fileSystem.IsExisting
            ? $"{name}{version} in Rigid Disk Block"
            : $"{name}{version} (new)";
    }

    /// <summary>
    /// Format file system for messages, e.g. file system #1 (PDS3) or new file system (PDS3).
    /// </summary>
    public static string FormatTitle(RdbFileSystemEntry fileSystem) => fileSystem.IsExisting
        ? $"file system #{fileSystem.Number} ({fileSystem.DosType})"
        : $"new file system ({fileSystem.DosType})";

    /// <summary>
    /// Existing file systems deleted, which are not replaced by a new file system with same dos type. Adding a file
    /// system replaces existing file system with same dos type, so file systems used by partitions can be replaced.
    /// File systems edited in file systems dialog are used, if set.
    /// </summary>
    public IEnumerable<RdbFileSystemEntry> GetToDelete(IEnumerable<RdbFileSystemEntry>? deletedFileSystems = null,
        IEnumerable<RdbFileSystemEntry>? fileSystems = null)
    {
        var newDosTypes = (fileSystems ?? _fileSystems).Where(x => x.IsNew).Select(x => x.DosType)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (deletedFileSystems ?? _deletedFileSystems)
            .Where(x => x.IsExisting && !newDosTypes.Contains(x.OriginalDosType));
    }

    /// <summary>
    /// Validate file systems of rigid disk block, including file systems to delete used by existing partitions.
    /// File systems edited in file systems dialog are validated, if set.
    /// </summary>
    public List<string> Validate(IEnumerable<PartitionEntryViewModel> partitions,
        IReadOnlyList<RdbFileSystemEntry>? fileSystems = null,
        IReadOnlyList<RdbFileSystemEntry>? deletedFileSystems = null)
    {
        fileSystems ??= _fileSystems;
        deletedFileSystems ??= _deletedFileSystems;
        var errors = new List<string>();

        foreach (var fileSystem in fileSystems.Where(x => x.IsNew || x.IsUpdated))
        {
            var title = FormatTitle(fileSystem);
            if (fileSystem.DosType.Length != 4)
                errors.Add($"DOS type '{fileSystem.DosType}' of {title} must be 4 characters, e.g. PDS3 or DOS3");

            if (fileSystem.IsFromMedia && string.IsNullOrWhiteSpace(fileSystem.Name))
                errors.Add($"Name of {title} is required to find it in media");

            if (fileSystem.IsNew && !fileSystem.IsClone && string.IsNullOrWhiteSpace(fileSystem.Path))
                errors.Add(fileSystem.IsFromMedia
                    ? $"Path to media is required for {title}"
                    : $"Path to file system file is required for {title}");

            if (fileSystem.HasSourceError)
                errors.Add($"{title}: {fileSystem.SourceError}");

            if (fileSystem.IsFromFile && fileSystem.Size > RdbFileSystemEntry.MaxFileSystemSize)
                errors.Add(
                    $"File system file of {title} is larger than max size {MediaOptions.FormatBytes(RdbFileSystemEntry.MaxFileSystemSize)}");

            if (fileSystem.RequiresManualVersion &&
                (!fileSystem.VersionNumber.HasValue || !fileSystem.RevisionNumber.HasValue))
                errors.Add($"Version and revision are required for {title}, as file system file has no version string");
            else if (fileSystem.VersionNumber.HasValue != fileSystem.RevisionNumber.HasValue ||
                     (fileSystem.IsVersionChanged && !fileSystem.VersionNumber.HasValue))
                errors.Add($"Version and revision are both required for {title}");
        }

        foreach (var dosType in fileSystems
                     .Where(x => x.DosType.Length > 0)
                     .GroupBy(x => x.DosType, StringComparer.OrdinalIgnoreCase)
                     .Where(x => x.Count() > 1)
                     .Select(x => x.Key))
            errors.Add(
                $"DOS type '{dosType}' is used by more than one file system. Change DOS type of a file system or delete the existing file system to replace it");

        // existing partitions use updated dos type of file system, when dos type of existing file system is updated
        var updatedDosTypes = fileSystems.Where(x => x.IsDosTypeChanged)
            .GroupBy(x => x.OriginalDosType, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().DosType, StringComparer.OrdinalIgnoreCase);
        var existingPartitions = partitions.Where(x => x.IsExisting && !string.IsNullOrEmpty(x.ExistingDosType))
            .ToList();
        foreach (var fileSystem in GetToDelete(deletedFileSystems, fileSystems))
        {
            var partition = existingPartitions.FirstOrDefault(x => string.Equals(
                updatedDosTypes.GetValueOrDefault(x.ExistingDosType, x.ExistingDosType), fileSystem.OriginalDosType,
                StringComparison.OrdinalIgnoreCase));
            if (partition != null)
                errors.Add(
                    $"File system #{fileSystem.Number} ({fileSystem.OriginalDosType}) can't be deleted, as it's used by partition #{partition.Number} {partition.DeviceName}. Delete the partition or add a file system with DOS type {fileSystem.OriginalDosType} to replace it");
        }

        return errors.Select(x => $"{char.ToUpperInvariant(x[0])}{x[1..]}").ToList();
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}

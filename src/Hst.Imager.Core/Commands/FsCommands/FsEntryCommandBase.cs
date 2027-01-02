using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Caching;
using Hst.Imager.Core.Extensions;
using Hst.Imager.Core.Models.FileSystems;
using Hst.Imager.Core.UaeMetadatas;
using Hst.Imager.Core.Volumes;

namespace Hst.Imager.Core.Commands.FsCommands;

/// <summary>
/// Base for commands updating information of existing files and directories, e.g. attributes, date or comment.
/// A path to a directory updates the directory, a path with wildcard updates matching entries and recursive also
/// updates entries in sub-directories.
/// </summary>
public abstract class FsEntryCommandBase(
    ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives,
    string path,
    bool recursive,
    UaeMetadata uaeMetadata)
    : FsCommandBase(commandHelper, physicalDrives)
{
    /// <summary>
    /// Path to update entries for.
    /// </summary>
    protected string EntriesPath => path;

    /// <summary>
    /// Name of information updated by command used in messages, e.g. "attributes".
    /// </summary>
    protected abstract string InfoName { get; }

    /// <summary>
    /// Validate arguments before path is opened.
    /// </summary>
    protected virtual Result Validate() => new();

    /// <summary>
    /// Prepare updating entries in volume. Nothing is updated, if result is faulted.
    /// </summary>
    protected abstract Result Prepare(IVolume volume);

    /// <summary>
    /// Update entry in volume.
    /// </summary>
    /// <returns>Formatted information set for entry.</returns>
    protected abstract Task<Result<string>> UpdateEntry(IVolume volume, Entry entry);

    public override async Task<Result> Execute(CancellationToken token)
    {
        var validateResult = Validate();
        if (validateResult.IsFaulted)
        {
            return validateResult;
        }

        using var appCache = new MemoryAppCache();
        var uaeMetadataHelper = new UaeMetadataHelper(appCache);

        using var volumeFactory = CreateVolumeFactory(uaeMetadataHelper, uaeMetadata);

        var volumePathResult = await volumeFactory.Open(path, VolumeAccess.Write, openArchives: false);
        if (volumePathResult.IsFaulted)
        {
            return new Result(volumePathResult.Error);
        }

        var (volume, pathComponents) = volumePathResult.Value;

        var walkerResult = await VolumeEntryWalker.Create(volume, pathComponents, recursive);
        if (walkerResult.IsFaulted)
        {
            return new Result(walkerResult.Error);
        }

        var walker = walkerResult.Value;

        // detect uae metadata in local directory, so attributes mode resolves to amiga protection bits,
        // when auto uae metadata is used and directory has uae metadata
        if (volume is LocalDirectoryVolume localDirectoryVolume)
        {
            await localDirectoryVolume.DetectUaeMetadata(walker.DirPathComponents);
        }

        var prepareResult = Prepare(volume);
        if (prepareResult.IsFaulted)
        {
            return prepareResult;
        }

        var stopwatch = new Stopwatch();
        stopwatch.Start();

        // path is a directory, when it's not a single file and all path components exist as directories
        var isDirPath = !walker.IsSingleFileEntryNext &&
                        walker.PathComponents.Length == walker.DirPathComponents.Length;

        if (isDirPath && walker.DirPathComponents.Length == 0 && !recursive)
        {
            return new Result(new Error(
                $"Path '{path}' is root directory, use wildcard or recursive to set {InfoName} of entries"));
        }

        var entries = new List<Entry>();

        // update directory itself
        if (isDirPath && walker.DirPathComponents.Length > 0)
        {
            entries.Add(new Entry
            {
                Type = EntryType.Dir,
                FullPathComponents = walker.DirPathComponents,
                RelativePathComponents = []
            });
        }

        // update entries, if path is a single file, uses wildcard or is recursive
        if (!isDirPath || recursive)
        {
            while (await walker.Next())
            {
                var entry = walker.Current;

                // skip directory entries when there are no entry path components or when it's a single file.
                if (entry.Type == EntryType.Dir &&
                    (walker.IsSingleFileEntryNext || entry.RelativePathComponents.Length == 0))
                {
                    continue;
                }

                entries.Add(entry);
            }
        }

        var filesCount = 0;
        var dirsCount = 0;

        foreach (var entry in entries)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            var updateResult = await UpdateEntry(volume, entry);
            if (updateResult.IsFaulted)
            {
                await volume.Flush();
                return new Result(updateResult.Error);
            }

            switch (entry.Type)
            {
                case EntryType.Dir:
                case EntryType.LinkDir:
                    dirsCount++;
                    break;
                default:
                    filesCount++;
                    break;
            }

            OnInformationMessage($"{updateResult.Value} {volume.MediaPath.Join(entry.FullPathComponents)}");
        }

        await volume.Flush();

        stopwatch.Stop();

        var stats = new List<string>();
        if (dirsCount > 0 || filesCount == 0)
        {
            stats.Add($"{dirsCount} {(dirsCount == 1 ? "directory" : "directories")}");
        }
        if (filesCount > 0 || dirsCount == 0)
        {
            stats.Add($"{filesCount} {(filesCount == 1 ? "file" : "files")}");
        }

        OnInformationMessage($"{string.Join(", ", stats)} updated in {stopwatch.Elapsed.FormatElapsed()}");

        return new Result();
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ext;

/// <summary>
/// Resizer for ext2, ext3 and ext4 file systems.
/// </summary>
public class ExtFileSystemResizer : IFileSystemResizer
{
    public string Name => "ext2/3/4";
    public IReadOnlyList<string> FileSystemTypes => ["EXT2", "EXT3", "EXT4"];
    public bool CanGrow => true;
    public bool CanShrink => true;

    public Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token) =>
        ExtResizer.HasFileSystem(stream, offset, token);

    public Task<Result> Check(Stream stream, long offset, CancellationToken token) =>
        ExtResizer.Check(stream, offset, token);

    public Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token) =>
        ExtResizer.GetMinSize(stream, offset, token);

    public Task<Result<long>> GetMaxSize(Stream stream, long offset, CancellationToken token) =>
        ExtResizer.GetMaxSize(stream, offset, token);

    public Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token) =>
        ExtResizer.Resize(stream, offset, newSize, dryRun, progress, token);

    public Task<Result> UpdateHiddenSectors(Stream stream, long offset, long startSector,
        CancellationToken token) =>
        ExtResizer.UpdateHiddenSectors();
}

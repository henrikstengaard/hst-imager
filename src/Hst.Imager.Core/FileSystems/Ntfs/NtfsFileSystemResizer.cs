using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// Resizer for NTFS file systems.
/// </summary>
public class NtfsFileSystemResizer : IFileSystemResizer
{
    public string Name => "NTFS";
    public bool CanGrow => true;
    public bool CanShrink => true;

    public Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token) =>
        NtfsResizer.HasFileSystem(stream, offset, token);

    public Task<Result> Check(Stream stream, long offset, CancellationToken token) =>
        NtfsResizer.Check(stream, offset, token);

    public Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token) =>
        NtfsResizer.GetMinSize(stream, offset, token);

    public Task<Result<long>> GetMaxSize(Stream stream, long offset, CancellationToken token) =>
        NtfsResizer.GetMaxSize(stream, offset, token);

    public Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token) =>
        NtfsResizer.Resize(stream, offset, newSize, dryRun, progress, token);

    public Task<Result> UpdateHiddenSectors(Stream stream, long offset, long startSector,
        CancellationToken token) =>
        NtfsResizer.UpdateHiddenSectors(stream, offset, (uint)Math.Min(uint.MaxValue, startSector), token);
}

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.ExFat;

/// <summary>
/// Resizer for exFAT file systems.
/// </summary>
public class ExFatFileSystemResizer : IFileSystemResizer
{
    public string Name => "exFAT";
    public bool CanGrow => true;
    public bool CanShrink => true;

    public Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token) =>
        ExFatResizer.HasFileSystem(stream, offset, token);

    public async Task<Result> Check(Stream stream, long offset, CancellationToken token)
    {
        var result = await ExFatResizer.GetMinSize(stream, offset, token);
        return result.IsFaulted ? new Result(result.Error) : new Result();
    }

    public Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token) =>
        ExFatResizer.GetMinSize(stream, offset, token);

    public Task<Result<long>> GetMaxSize(Stream stream, long offset, CancellationToken token) =>
        ExFatResizer.GetMaxSize(stream, offset, token);

    public Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token) =>
        ExFatResizer.Resize(stream, offset, newSize, dryRun, progress, token);

    public Task<Result> UpdateHiddenSectors(Stream stream, long offset, long startSector,
        CancellationToken token) =>
        ExFatResizer.UpdatePartitionOffset(stream, offset, startSector, token);
}

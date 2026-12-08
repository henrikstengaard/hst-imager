using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Fat32;

/// <summary>
/// Resizer for FAT32 file systems.
/// </summary>
public class Fat32FileSystemResizer : IFileSystemResizer
{
    public string Name => "FAT32";
    public bool CanGrow => true;
    public bool CanShrink => true;

    public Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token) =>
        Fat32Resizer.HasFileSystem(stream, offset, token);

    public async Task<Result> Check(Stream stream, long offset, CancellationToken token)
    {
        var result = await Fat32Resizer.GetMinSize(stream, offset, token);
        return result.IsFaulted ? new Result(result.Error) : new Result();
    }

    public Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token) =>
        Fat32Resizer.GetMinSize(stream, offset, token);

    public Task<Result<long>> GetMaxSize(Stream stream, long offset, CancellationToken token) =>
        Fat32Resizer.GetMaxSize(stream, offset, token);

    public Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token) =>
        Fat32Resizer.Resize(stream, offset, newSize, dryRun, progress, token);

    public Task<Result> UpdateHiddenSectors(Stream stream, long offset, long startSector,
        CancellationToken token) =>
        Fat32Resizer.UpdateHiddenSectors(stream, offset, (uint)Math.Min(uint.MaxValue, startSector), token);
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems;

/// <summary>
/// Progress of resizing a file system. Bytes total is 0 for stages without data processed.
/// </summary>
public record FileSystemResizeProgress(string Stage, long BytesProcessed, long BytesTotal);

/// <summary>
/// Result of resizing a file system.
/// </summary>
public class FileSystemResizeResult
{
    public long OldSize { get; init; }
    public long NewSize { get; init; }
    public long ClustersRelocated { get; init; }
    public IReadOnlyList<string> Messages { get; init; } = [];
}

/// <summary>
/// Resizer for a file system in a partition, which is used to move and resize partitions.
/// </summary>
public interface IFileSystemResizer
{
    /// <summary>
    /// Name of file system, e.g. FAT32.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// File system types read from partitions, which resizer supports. Defaults to name of file system.
    /// </summary>
    IReadOnlyList<string> FileSystemTypes => [Name];

    /// <summary>
    /// File system can be expanded.
    /// </summary>
    bool CanGrow { get; }

    /// <summary>
    /// File system can be shrunk.
    /// </summary>
    bool CanShrink { get; }

    /// <summary>
    /// Stream at offset starts with file system.
    /// </summary>
    Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token);

    /// <summary>
    /// Check file system can be moved and resized.
    /// </summary>
    Task<Result> Check(Stream stream, long offset, CancellationToken token);

    /// <summary>
    /// Get min size in bytes file system can be shrunk to.
    /// </summary>
    Task<Result<long>> GetMinSize(Stream stream, long offset, CancellationToken token);

    /// <summary>
    /// Get max size in bytes file system can be expanded to.
    /// </summary>
    Task<Result<long>> GetMaxSize(Stream stream, long offset, CancellationToken token);

    /// <summary>
    /// Resize file system to new size. Dry run checks file system and plans resize without writing anything.
    /// </summary>
    Task<Result<FileSystemResizeResult>> Resize(Stream stream, long offset, long newSize, bool dryRun,
        IProgress<FileSystemResizeProgress> progress, CancellationToken token);

    /// <summary>
    /// Update hidden sectors, which is the start sector of partition, after file system is moved.
    /// </summary>
    Task<Result> UpdateHiddenSectors(Stream stream, long offset, long startSector, CancellationToken token);
}

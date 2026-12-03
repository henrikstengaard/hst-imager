using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.Extensions;
using Hst.Amiga.FileSystems.FastFileSystem.Mover;
using Hst.Amiga.FileSystems.FastFileSystem.Resizer;
using Hst.Amiga.FileSystems.Pfs3.Mover;
using Hst.Amiga.FileSystems.Pfs3.Resizer;
using Hst.Amiga.FileSystems.SmartFileSystem.Mover;
using Hst.Amiga.FileSystems.SmartFileSystem.Resizer;
using Hst.Amiga.RigidDiskBlocks;
using Hst.Amiga.RigidDiskBlocks.Partitioning;
using Hst.Core;
using Hst.Imager.Core.FileSystems;

namespace Hst.Imager.Core.Commands.RdbCommands;

/// <summary>
/// Moves and resizes rigid disk block partitions including the file system in them. Supports Fast File System
/// (DOS0-DOS7), PFS3 (PFS3 and PDS3) and Smart File System (SFS0).
/// </summary>
public static class RdbPartitionFileSystemHelper
{
    private enum FileSystemType
    {
        Unsupported,
        FastFileSystem,
        Pfs3,
        SmartFileSystem
    }

    /// <summary>
    /// Partitions with dos type can be moved and resized including their file system.
    /// </summary>
    public static bool IsSupported(byte[] dosType) => GetFileSystemType(dosType) != FileSystemType.Unsupported;

    /// <summary>
    /// Partition starts with identifier of file system for its dos type. Partitions not formatted or killed don't.
    /// </summary>
    public static async Task<bool> HasFileSystem(Stream stream, PartitionBlock partitionBlock)
    {
        var buffer = new byte[512];
        stream.Seek(PartitionGeometry.GetStartOffset(partitionBlock), SeekOrigin.Begin);
        if (await stream.ReadAtLeastAsync(buffer, buffer.Length, false) < buffer.Length)
        {
            return false;
        }

        return GetFileSystemType(partitionBlock.DosType) switch
        {
            FileSystemType.FastFileSystem => StartsWith(buffer, "DOS"),
            FileSystemType.Pfs3 => StartsWith(buffer, "PFS") || StartsWith(buffer, "PDS"),
            FileSystemType.SmartFileSystem => StartsWith(buffer, "SFS"),
            _ => false
        };
    }

    /// <summary>
    /// Resize partition and file system in it. Cancelling a resize, which isn't a dry run, can damage file system.
    /// </summary>
    public static async Task<Result<PartitionOperationResult>> Resize(Stream stream, PartitionBlock partitionBlock,
        int partitionNumber, PartitionResizeOptions options, CancellationToken token) =>
        GetFileSystemType(partitionBlock.DosType) switch
        {
            FileSystemType.FastFileSystem =>
                ToResult(await FastFileSystemResizer.Resize(stream, partitionNumber, options, token)),
            FileSystemType.Pfs3 => ToResult(await Pfs3Resizer.Resize(stream, partitionNumber, options, token)),
            FileSystemType.SmartFileSystem =>
                ToResult(await SmartFileSystemResizer.Resize(stream, partitionNumber, options, token)),
            _ => UnsupportedResult(partitionBlock)
        };

    /// <summary>
    /// Move partition and update file system in it. Cancelling a move, which isn't a dry run, can damage file system.
    /// </summary>
    public static async Task<Result<PartitionOperationResult>> Move(Stream stream, PartitionBlock partitionBlock,
        int partitionNumber, PartitionMoveOptions options, CancellationToken token) =>
        GetFileSystemType(partitionBlock.DosType) switch
        {
            FileSystemType.FastFileSystem =>
                ToResult(await FastFileSystemMover.Move(stream, partitionNumber, options, token)),
            FileSystemType.Pfs3 => ToResult(await Pfs3Mover.Move(stream, partitionNumber, options, token)),
            FileSystemType.SmartFileSystem =>
                ToResult(await SmartFileSystemMover.Move(stream, partitionNumber, options, token)),
            _ => UnsupportedResult(partitionBlock)
        };

    /// <summary>
    /// Get min size partition can be shrunk to without changing it. Checks file system, so it can take a while for
    /// large partitions.
    /// </summary>
    public static async Task<Result<PartitionMinSizeResult>> GetMinSize(Stream stream, PartitionBlock partitionBlock,
        int partitionNumber, CancellationToken token)
    {
        PartitionMinSizeResult result;
        switch (GetFileSystemType(partitionBlock.DosType))
        {
            case FileSystemType.FastFileSystem:
                result = await FastFileSystemResizer.GetMinSize(stream, partitionNumber, token);
                break;
            case FileSystemType.Pfs3:
                result = await Pfs3Resizer.GetMinSize(stream, partitionNumber, token);
                break;
            case FileSystemType.SmartFileSystem:
                result = await SmartFileSystemResizer.GetMinSize(stream, partitionNumber, token);
                break;
            default:
                return new Result<PartitionMinSizeResult>(UnsupportedError(partitionBlock));
        }

        return result.Success
            ? new Result<PartitionMinSizeResult>(result)
            : new Result<PartitionMinSizeResult>(new Error(string.Join(". ", result.Errors)));
    }

    private static Result<PartitionOperationResult> UnsupportedResult(PartitionBlock partitionBlock) =>
        new(UnsupportedError(partitionBlock));

    private static Error UnsupportedError(PartitionBlock partitionBlock) =>
        new($"Partition '{partitionBlock.DriveName}' has unsupported file system with DOS type '{partitionBlock.DosType.FormatDosType()}'. Supported DOS types are DOS0-DOS7, PFS3, PDS3 and SFS0");

    private static Result<PartitionOperationResult> ToResult(PartitionOperationResult result) =>
        result.Success
            ? new Result<PartitionOperationResult>(result)
            : new Result<PartitionOperationResult>(new Error(string.Join(". ", result.Errors)));

    private static FileSystemType GetFileSystemType(byte[] dosType)
    {
        if (dosType is not { Length: 4 })
        {
            return FileSystemType.Unsupported;
        }

        if (FileSystemHelper.IsPfs3DosType(dosType))
        {
            return FileSystemType.Pfs3;
        }

        if (StartsWith(dosType, "DOS") && dosType[3] <= 7)
        {
            return FileSystemType.FastFileSystem;
        }

        return StartsWith(dosType, "SFS") && dosType[3] == 0
            ? FileSystemType.SmartFileSystem
            : FileSystemType.Unsupported;
    }

    private static bool StartsWith(byte[] bytes, string identifier) =>
        bytes.Take(identifier.Length).SequenceEqual(identifier.Select(x => (byte)x));
}

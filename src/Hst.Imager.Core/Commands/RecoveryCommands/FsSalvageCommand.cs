using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;
using Hst.Core;
using Hst.Imager.Core.UaeMetadatas;
using Microsoft.Extensions.Logging;
using SalvageUaeMetadata = Hst.Amiga.FileSystems.Salvage.UaeMetadata;
using UaeMetadata = Hst.Imager.Core.UaeMetadatas.UaeMetadata;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Salvage directories and files from Amiga, FAT32, NTFS, exFAT or ext2/3/4 file system to a directory. Amiga
/// names, protection bits and comments are stored as UAE metadata. Directories and files from FAT32, NTFS, exFAT and
/// ext2/3/4 file systems are written as plain directories and files with their long names. The file system is never written to.
/// </summary>
public class FsSalvageCommand(
    ILogger<FsSalvageCommand> logger,
    ICommandHelper commandHelper,
    IEnumerable<IPhysicalDrive> physicalDrives,
    string path,
    string outputPath,
    UaeMetadata uaeMetadata = UaeMetadata.Auto,
    bool salvageOrphans = true,
    string logPath = null)
    : FileSystemRecoveryCommandBase(logger, commandHelper, physicalDrives, path, logPath)
{
    protected override RecoveryOperation Operation => RecoveryOperation.FileSystemSalvage;

    protected override IEnumerable<(string Name, object Value)> LogOptions =>
    [
        ("Output directory", outputPath),
        ("UAE metadata", uaeMetadata),
        ("Salvage orphans", salvageOrphans)
    ];

    public override async Task<Result> Execute(CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return new Result(new Error("Output directory to write salvaged directories and files is required"));
        }

        // FAT32, NTFS, exFAT and ext2/3/4 file systems in master boot record and guid partition table partitions are
        // salvaged without uae metadata, other file systems are Amiga file systems requiring uae metadata
        if (uaeMetadata == UaeMetadata.None && !IsPartitionTablePartitionPath())
        {
            return new Result(new Error(UaeMetadataRequiredMessage));
        }

        if (File.Exists(outputPath))
        {
            return new Result(new Error($"Output path '{outputPath}' is a file, a directory is required"));
        }

        return await base.Execute(token);
    }

    private const string UaeMetadataRequiredMessage =
        "Salvage requires UAE metadata to preserve Amiga names, protection bits and comments. Use Auto, UaeFsDb or UaeMetafile";

    /// <summary>
    /// Resolve UAE metadata type to write salvaged directories and files with. Auto uses UAE metadata type
    /// already used in output directory or UAEFSDB, if none is used.
    /// </summary>
    /// <param name="fullOutputPath">Full path to output directory.</param>
    /// <returns>UAE metadata type to write.</returns>
    private async Task<SalvageUaeMetadata> ResolveSalvageUaeMetadata(string fullOutputPath)
    {
        var resolvedUaeMetadata = uaeMetadata;
        if (resolvedUaeMetadata == UaeMetadata.Auto)
        {
            using var appCache = new Caching.MemoryAppCache();
            resolvedUaeMetadata = await new UaeMetadataHelper(appCache).DetectUaeMetadata(fullOutputPath);
            if (resolvedUaeMetadata == UaeMetadata.None)
            {
                resolvedUaeMetadata = UaeMetadata.UaeFsDb;
            }

            OnDebugMessage($"Auto UAE metadata resolved to '{resolvedUaeMetadata}' for output directory '{fullOutputPath}'");
        }

        return resolvedUaeMetadata == UaeMetadata.UaeMetafile
            ? SalvageUaeMetadata.UaeMetafile
            : SalvageUaeMetadata.UaeFsDb;
    }

    /// <summary>
    /// Path is a master boot record or guid partition table partition, e.g. "disk.img\mbr\1".
    /// </summary>
    private bool IsPartitionTablePartitionPath()
    {
        var mediaResult = CommandHelper.ResolveMedia(Path);
        if (mediaResult.IsFaulted)
        {
            return false;
        }

        var components = (mediaResult.Value.FileSystemPath ?? string.Empty)
            .Split(mediaResult.Value.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return components.Length > 0 && components[0].ToLowerInvariant() is "mbr" or "gpt";
    }

    internal override async Task<Result> Recover(IFileSystemDoctorAdapter adapter, RecoveryReport report,
        CancellationToken token)
    {
        if (adapter.UsesUaeMetadata && uaeMetadata == UaeMetadata.None)
        {
            return new Result(new Error(UaeMetadataRequiredMessage));
        }

        var fullOutputPath = System.IO.Path.GetFullPath(outputPath);

        if (Directory.Exists(fullOutputPath) && Directory.EnumerateFileSystemEntries(fullOutputPath).Any())
        {
            OnWarningMessage($"Output directory '{fullOutputPath}' is not empty, existing files may be overwritten");
        }

        OnInformationMessage($"Salvaging directories and files from '{Path}' to '{fullOutputPath}'");

        ISalvageTarget directoryTarget = adapter.UsesUaeMetadata
            ? new DirectorySalvageTarget(fullOutputPath, await ResolveSalvageUaeMetadata(fullOutputPath))
            : new PlainDirectorySalvageTarget(fullOutputPath);
        var target = new LoggingSalvageTarget(directoryTarget, adapter.UsesUaeMetadata, OnDebugMessage,
            bytes => ReportProgress(bytes, 0));

        var options = new SalvageOptions
        {
            SalvageOrphans = salvageOrphans
        };

        var result = await adapter.Salvage(target, options, token);
        await target.Flush(token);

        foreach (var message in result.Messages)
        {
            AddMessage(report, RecoveryIssueLevel.Warning, message);
        }

        if (!result.RootBlockFound)
        {
            AddMessage(report, RecoveryIssueLevel.Warning,
                "Root block not found, directories and files were salvaged by scanning blocks");
        }

        if (result.Errors > 0)
        {
            AddMessage(report, RecoveryIssueLevel.Error, $"{result.Errors} error(s) occurred during salvage");
        }

        report.Salvage = new RecoverySalvageSummary
        {
            RootBlockFound = result.RootBlockFound,
            Directories = result.Directories,
            Files = result.Files,
            PartialFiles = result.PartialFiles,
            Bytes = result.Bytes,
            OrphanedDirectories = result.OrphanedDirectories,
            Skipped = result.Skipped,
            Errors = result.Errors
        };

        report.AddStat("Output directory", fullOutputPath);
        if (adapter.UsesUaeMetadata)
        {
            report.AddStat("UAE metadata", uaeMetadata);
        }

        OnInformationMessage(
            $"Salvaged {result.Directories} directories and {result.Files} files ({result.Bytes} bytes), {result.PartialFiles} partial files, {result.Skipped} skipped");

        return new Result();
    }

    /// <summary>
    /// Salvage target writing each salvaged directory and file to log and reporting bytes written. Protection bits
    /// and comments are only logged for Amiga file systems.
    /// </summary>
    private class LoggingSalvageTarget(ISalvageTarget target, bool amigaMetadata, Action<string> log,
        Action<long> progress) : ISalvageTarget
    {
        private long _bytes;

        private static string GetPath(IReadOnlyList<string> parentPath, SalvageEntry entry) =>
            string.Join("/", parentPath.Concat([entry.Name]));

        public async Task CreateDirectory(IReadOnlyList<string> parentPath, SalvageEntry entry,
            CancellationToken cancellationToken)
        {
            log($"Directory '{GetPath(parentPath, entry)}'");
            await target.CreateDirectory(parentPath, entry, cancellationToken);
        }

        public Task SetDirectoryMetadata(IReadOnlyList<string> parentPath, SalvageEntry entry,
            CancellationToken cancellationToken) =>
            target.SetDirectoryMetadata(parentPath, entry, cancellationToken);

        public async Task WriteFile(IReadOnlyList<string> parentPath, SalvageEntry entry, Stream data,
            CancellationToken cancellationToken)
        {
            log(amigaMetadata
                ? $"File '{GetPath(parentPath, entry)}', {entry.Size} bytes, protection bits '{entry.ProtectionBits}', date {entry.Date:yyyy-MM-dd HH:mm:ss}{(string.IsNullOrEmpty(entry.Comment) ? string.Empty : $", comment '{entry.Comment}'")}"
                : $"File '{GetPath(parentPath, entry)}', {entry.Size} bytes, date {entry.Date:yyyy-MM-dd HH:mm:ss}");
            await target.WriteFile(parentPath, entry, data, cancellationToken);
            _bytes += entry.Size;
            progress(_bytes);
        }

        public Task Flush(CancellationToken cancellationToken) => target.Flush(cancellationToken);
    }
}

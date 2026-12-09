using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.FileSystems.Salvage;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Salvage target writing salvaged directories and files as plain directories and files without UAE metadata, e.g.
/// for FAT32 file systems. Characters, which are invalid in names on the host, are replaced with underscore and
/// last write time is set to date of directories and files.
/// </summary>
public class PlainDirectorySalvageTarget : ISalvageTarget
{
    private static readonly char[] InvalidNameCharacters = Path.GetInvalidFileNameChars()
        .Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).Distinct().ToArray();

    private readonly string _path;

    public PlainDirectorySalvageTarget(string path)
    {
        _path = path;
        Directory.CreateDirectory(path);
    }

    /// <summary>
    /// Make name valid on all hosts by replacing invalid characters with underscore.
    /// </summary>
    public static string MakeValidName(string name)
    {
        var validName = new string((name ?? string.Empty)
            .Select(c => c < 0x20 || InvalidNameCharacters.Contains(c) ? '_' : c).ToArray()).TrimEnd(' ', '.');
        return validName.Length == 0 || validName is "." or ".." ? "_" : validName;
    }

    private string GetPath(IReadOnlyList<string> parentPath, SalvageEntry entry) =>
        Path.Combine(parentPath.Select(MakeValidName).Prepend(_path).Append(MakeValidName(entry.Name)).ToArray());

    public Task CreateDirectory(IReadOnlyList<string> parentPath, SalvageEntry entry,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(GetPath(parentPath, entry));
        return Task.CompletedTask;
    }

    public Task SetDirectoryMetadata(IReadOnlyList<string> parentPath, SalvageEntry entry,
        CancellationToken cancellationToken)
    {
        SetLastWriteTime(GetPath(parentPath, entry), entry.Date, true);
        return Task.CompletedTask;
    }

    public async Task WriteFile(IReadOnlyList<string> parentPath, SalvageEntry entry, Stream data,
        CancellationToken cancellationToken)
    {
        var path = GetPath(parentPath, entry);
        await using (var stream = File.Create(path))
        {
            await data.CopyToAsync(stream, cancellationToken);
        }

        SetLastWriteTime(path, entry.Date, false);
    }

    public Task Flush(CancellationToken cancellationToken) => Task.CompletedTask;

    private static void SetLastWriteTime(string path, DateTime date, bool isDirectory)
    {
        if (date == default)
        {
            return;
        }

        try
        {
            if (isDirectory)
            {
                Directory.SetLastWriteTime(path, date);
            }
            else
            {
                File.SetLastWriteTime(path, date);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            // last write time is not supported or invalid, which isn't an error for salvaged data
        }
    }
}

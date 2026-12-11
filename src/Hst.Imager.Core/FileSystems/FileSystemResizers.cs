using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.FileSystems.ExFat;
using Hst.Imager.Core.FileSystems.Ext;
using Hst.Imager.Core.FileSystems.Fat32;
using Hst.Imager.Core.FileSystems.Ntfs;

namespace Hst.Imager.Core.FileSystems;

/// <summary>
/// File system resizers supported for moving and resizing partitions.
/// </summary>
public static class FileSystemResizers
{
    public static readonly IReadOnlyList<IFileSystemResizer> All =
    [
        new Fat32FileSystemResizer(),
        new NtfsFileSystemResizer(),
        new ExFatFileSystemResizer(),
        new ExtFileSystemResizer()
    ];

    /// <summary>
    /// Names of file systems, which partitions can be moved and resized with.
    /// </summary>
    public static readonly IReadOnlySet<string> SupportedFileSystemTypes =
        new HashSet<string>(All.SelectMany(x => x.FileSystemTypes), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Supported file systems as text, e.g. "FAT32, NTFS, exFAT or ext2/3/4".
    /// </summary>
    public static string SupportedFileSystemsText => All.Count > 1
        ? $"{string.Join(", ", All.Take(All.Count - 1).Select(x => x.Name))} or {All[^1].Name}"
        : All[0].Name;

    /// <summary>
    /// Find resizer for file system at offset in stream. Returns null, if file system isn't supported.
    /// </summary>
    public static async Task<IFileSystemResizer> Find(Stream stream, long offset, CancellationToken token)
    {
        foreach (var resizer in All)
        {
            if (await resizer.HasFileSystem(stream, offset, token))
            {
                return resizer;
            }
        }

        return null;
    }
}

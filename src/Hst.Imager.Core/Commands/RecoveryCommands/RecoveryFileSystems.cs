using System;
using System.Linq;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// File systems supported by file system scan, repair and salvage: Amiga file systems in rigid disk block
/// partitions identified by dos type and FAT32, NTFS, exFAT and ext2/3/4 in master boot record and guid partition
/// table partitions.
/// </summary>
public static class RecoveryFileSystems
{
    private static readonly string[] SupportedDosTypes =
    [
        "DOS\\0", "DOS\\1", "DOS\\2", "DOS\\3", "DOS\\4", "DOS\\5", "DOS\\6", "DOS\\7",
        "PFS\\3", "PDS\\3", "SFS\\0"
    ];

    /// <summary>
    /// File system with formatted dos type, e.g. "PFS\3", is supported.
    /// </summary>
    public static bool IsSupported(string dosTypeFormatted) =>
        SupportedDosTypes.Contains(dosTypeFormatted ?? string.Empty, StringComparer.Ordinal);

    /// <summary>
    /// File system in master boot record or guid partition table partition, e.g. "FAT32", "NTFS", "exFAT" or
    /// "EXT4", is supported.
    /// </summary>
    public static bool IsSupportedPartitionFileSystem(string fileSystem) =>
        string.Equals(fileSystem, "FAT32", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileSystem, "NTFS", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileSystem, "exFAT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileSystem, "EXT2", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileSystem, "EXT3", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(fileSystem, "EXT4", StringComparison.OrdinalIgnoreCase);
}

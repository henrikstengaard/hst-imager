using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.VolumeNames;

/// <summary>
/// Validates and changes volume name of FAT12/16/32, exFAT, NTFS and ext2/3/4 file systems without formatting them.
/// </summary>
public static class VolumeNames
{
    /// <summary>
    /// Supported file systems as text.
    /// </summary>
    public const string SupportedFileSystemsText = "FAT12/16/32, exFAT, NTFS or ext2/3/4";

    private const string ExFatOemId = "EXFAT   ";
    private const string NtfsOemId = "NTFS    ";
    private const string InvalidFatCharacters = "*?/\\|.,;:+=[]<>\"";

    private static readonly HashSet<string> SupportedFileSystemTypes =
        new(["FAT12", "FAT16", "FAT32", "EXFAT", "NTFS", "EXT2", "EXT3", "EXT4"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Volume name of file system type read from a partition, e.g. FAT32, can be changed.
    /// </summary>
    public static bool IsSupported(string fileSystemType) =>
        fileSystemType != null && SupportedFileSystemTypes.Contains(fileSystemType);

    /// <summary>
    /// Validate volume name for file system type and get it as it's stored, which is uppercase for FAT file systems.
    /// An empty name removes volume name.
    /// </summary>
    public static Result<string> Normalize(string fileSystemType, string name)
    {
        name ??= string.Empty;
        if (!IsSupported(fileSystemType))
        {
            return new Result<string>(new Error(
                $"Volume name can't be changed for file system '{fileSystemType}'. Supported file systems are {SupportedFileSystemsText}"));
        }

        if (name.Any(char.IsControl))
        {
            return new Result<string>(new Error("Volume name can't contain control characters"));
        }

        if (fileSystemType.StartsWith("FAT", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeFat(name);
        }

        if (fileSystemType.StartsWith("EXT", StringComparison.OrdinalIgnoreCase))
        {
            return Encoding.UTF8.GetByteCount(name) > Ext.ExtSuperBlock.MaxVolumeNameLength
                ? TooLong(name, "ext2/3/4", $"{Ext.ExtSuperBlock.MaxVolumeNameLength} bytes")
                : new Result<string>(name);
        }

        var maxLength = fileSystemType.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
            ? NtfsVolumeName.MaxLength
            : ExFat.ExFatDirectoryEntries.MaxVolumeLabelLength;
        return name.Length > maxLength
            ? TooLong(name, fileSystemType, $"{maxLength} characters")
            : new Result<string>(name);
    }

    private static Result<string> NormalizeFat(string name)
    {
        // names are padded with spaces
        name = name.TrimEnd().ToUpperInvariant();
        if (name.Length > FatVolumeName.MaxLength)
        {
            return TooLong(name, "FAT", $"{FatVolumeName.MaxLength} characters");
        }

        if (name.StartsWith(' '))
        {
            return new Result<string>(new Error("Volume name for FAT file system can't start with a space"));
        }

        return name.Any(x => x > 0x7e || InvalidFatCharacters.Contains(x))
            ? new Result<string>(new Error(
                $"Volume name '{name}' for FAT file system can only contain ASCII characters and can't contain any of {string.Join(" ", InvalidFatCharacters.ToCharArray())}"))
            : new Result<string>(name);
    }

    private static Result<string> TooLong(string name, string fileSystemType, string max) =>
        new(new Error($"Volume name '{name}' is longer than {max} supported by {fileSystemType}"));

    /// <summary>
    /// Read volume name of FAT12/16/32 or exFAT file system at offset in stream, which DiscUtils doesn't read
    /// correctly: FAT volume names are cut at first space and exFAT volume names are empty. Returns null, if volume
    /// name can't be read, and empty, if file system doesn't have a volume name.
    /// </summary>
    public static async Task<string> ReadFatOrExFat(Stream stream, long offset, CancellationToken token)
    {
        try
        {
            var bootSector = await ReadBootSector(stream, offset, token);
            if (bootSector == null)
            {
                return null;
            }

            var result = GetOemId(bootSector) == ExFatOemId
                ? await ExFatVolumeName.Read(stream, offset, token)
                : FatVolumeName.IsFat(bootSector)
                    ? await FatVolumeName.Read(stream, offset, bootSector, token)
                    : new Result<string>(new Error("Not a FAT or exFAT file system"));
            return result.IsSuccess ? result.Value : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<byte[]> ReadBootSector(Stream stream, long offset, CancellationToken token)
    {
        var bootSector = new byte[512];
        stream.Seek(offset, SeekOrigin.Begin);
        return await stream.ReadAtLeastAsync(bootSector, bootSector.Length, false, token) < bootSector.Length
            ? null
            : bootSector;
    }

    private static string GetOemId(byte[] bootSector) => Encoding.ASCII.GetString(bootSector, 3, 8);

    /// <summary>
    /// Change volume name of file system at offset in stream. An empty name removes volume name.
    /// </summary>
    public static async Task<Result> Change(Stream stream, long offset, string name, CancellationToken token)
    {
        var bootSector = await ReadBootSector(stream, offset, token);
        if (bootSector == null)
        {
            return new Result(new Error("Boot sector can't be read"));
        }

        switch (GetOemId(bootSector))
        {
            case ExFatOemId:
                return await Change("exFAT", name, x => ExFatVolumeName.Change(stream, offset, x, token));
            case NtfsOemId:
                return await Change("NTFS", name, x => NtfsVolumeName.Change(stream, offset, x, token));
        }

        if (FatVolumeName.IsFat(bootSector))
        {
            return await Change("FAT32", name, x => FatVolumeName.Change(stream, offset, bootSector, x, token));
        }

        // ext is last like when reading partition tables, as other file systems can have an old ext superblock
        return (await Ext.ExtVolume.ReadSuperBlock(stream, offset, token)).IsSuccess
            ? await Change("EXT4", name, x => ExtVolumeName.Change(stream, offset, x, token))
            : new Result(new Error($"Partition doesn't contain a {SupportedFileSystemsText} file system"));
    }

    private static async Task<Result> Change(string fileSystemType, string name, Func<string, Task<Result>> change)
    {
        var nameResult = Normalize(fileSystemType, name);
        return nameResult.IsFaulted ? new Result(nameResult.Error) : await change(nameResult.Value);
    }
}

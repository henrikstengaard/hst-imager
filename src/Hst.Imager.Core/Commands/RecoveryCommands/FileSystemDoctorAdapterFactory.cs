using System.IO;
using Hst.Amiga.RigidDiskBlocks;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

internal static class FileSystemDoctorAdapterFactory
{
    /// <summary>
    /// Create adapter for partition block dos type. Returns null, if file system is not supported.
    /// </summary>
    public static IFileSystemDoctorAdapter Create(Stream stream, PartitionBlock partitionBlock,
        FileSystemDoctorCallbacks callbacks) =>
        partitionBlock.DosTypeFormatted switch
        {
            "DOS\\0" or "DOS\\1" or "DOS\\2" or "DOS\\3" or "DOS\\4" or "DOS\\5" or "DOS\\6" or "DOS\\7" =>
                new FastFileSystemDoctorAdapter(stream, partitionBlock, callbacks),
            "PFS\\3" or "PDS\\3" => new Pfs3DoctorAdapter(stream, partitionBlock, callbacks),
            "SFS\\0" => new SmartFileSystemDoctorAdapter(stream, partitionBlock, callbacks),
            _ => null
        };

    /// <summary>
    /// Create adapter for adf.
    /// </summary>
    public static IFileSystemDoctorAdapter CreateAdf(Stream stream, FileSystemDoctorCallbacks callbacks) =>
        new FastFileSystemDoctorAdapter(stream, null, callbacks);

    /// <summary>
    /// Create adapter for FAT32 file system at offset in stream.
    /// </summary>
    public static IFileSystemDoctorAdapter CreateFat32(Stream stream, long offset,
        FileSystemDoctorCallbacks callbacks) =>
        new Fat32DoctorAdapter(stream, offset, callbacks);

    /// <summary>
    /// Create adapter for NTFS file system at offset in stream. Size of partition is used to find backup boot
    /// sector, if boot sector is damaged.
    /// </summary>
    public static IFileSystemDoctorAdapter CreateNtfs(Stream stream, long offset, long size,
        FileSystemDoctorCallbacks callbacks) =>
        new NtfsDoctorAdapter(stream, offset, size, callbacks);

    /// <summary>
    /// Create adapter for exFAT file system at offset in stream.
    /// </summary>
    public static IFileSystemDoctorAdapter CreateExFat(Stream stream, long offset,
        FileSystemDoctorCallbacks callbacks) =>
        new ExFatDoctorAdapter(stream, offset, callbacks);

    /// <summary>
    /// Create adapter for ext2, ext3 or ext4 file system at offset in stream with name of ext version, e.g. "ext4".
    /// Size of partition is used to find backup superblocks, if primary superblock is damaged.
    /// </summary>
    public static IFileSystemDoctorAdapter CreateExt(Stream stream, long offset, long size, string name,
        FileSystemDoctorCallbacks callbacks) =>
        new ExtDoctorAdapter(stream, offset, size, name, callbacks);
}

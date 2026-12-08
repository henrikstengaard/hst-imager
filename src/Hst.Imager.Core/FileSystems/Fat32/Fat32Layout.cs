using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Fat32;

/// <summary>
/// Layout of a FAT32 file system read from its boot sector.
/// </summary>
public record Fat32Layout
{
    /// <summary>
    /// Min number of clusters for a FAT32 file system. File systems with less clusters are FAT12 or FAT16.
    /// </summary>
    public const uint MinClusterCount = 65525;

    /// <summary>
    /// Max number of clusters for a FAT32 file system, as upper 4 bits of FAT entries are reserved.
    /// </summary>
    public const uint MaxClusterCount = 0x0FFFFFF5;

    public int BytesPerSector { get; init; }
    public int SectorsPerCluster { get; init; }
    public int ReservedSectors { get; init; }
    public int NumberOfFats { get; init; }
    public uint FatSize { get; init; }
    public uint TotalSectors { get; init; }
    public uint RootCluster { get; init; }
    public int FsInfoSector { get; init; }
    public int BackupBootSector { get; init; }

    /// <summary>
    /// FAT mirroring is disabled and only FAT with active fat number is used.
    /// </summary>
    public bool IsMirroringDisabled { get; init; }

    public int ActiveFat { get; init; }

    public long ClusterSize => (long)BytesPerSector * SectorsPerCluster;

    public long DataStartSector => ReservedSectors + (long)NumberOfFats * FatSize;

    public uint ClusterCount => (uint)((TotalSectors - DataStartSector) / SectorsPerCluster);

    /// <summary>
    /// Highest valid cluster number, first cluster is 2.
    /// </summary>
    public uint MaxCluster => ClusterCount + 1;

    /// <summary>
    /// Number of clusters FAT has room for.
    /// </summary>
    public long FatCapacity => (long)FatSize * BytesPerSector / 4 - 2;

    public long Size => (long)TotalSectors * BytesPerSector;

    public long GetClusterOffset(uint cluster) =>
        (DataStartSector + (long)(cluster - 2) * SectorsPerCluster) * BytesPerSector;

    public long GetFatOffset(int fatNumber) => ((long)ReservedSectors + (long)fatNumber * FatSize) * BytesPerSector;

    /// <summary>
    /// Read layout from boot sector of FAT32 file system at offset in stream.
    /// </summary>
    public static async Task<Result<Fat32Layout>> Read(Stream stream, long offset, CancellationToken token)
    {
        var bootSector = new byte[512];
        stream.Seek(offset, SeekOrigin.Begin);
        if (await stream.ReadAtLeastAsync(bootSector, bootSector.Length, false, token) < bootSector.Length)
        {
            return new Result<Fat32Layout>(new Error("Boot sector of FAT32 file system can't be read"));
        }

        return Parse(bootSector);
    }

    /// <summary>
    /// Parse layout from boot sector. Returns error, if boot sector isn't a valid FAT32 boot sector.
    /// </summary>
    public static Result<Fat32Layout> Parse(byte[] bootSector)
    {
        var span = bootSector.AsSpan();
        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(span[0x0b..]);
        var sectorsPerCluster = span[0x0d];
        var reservedSectors = BinaryPrimitives.ReadUInt16LittleEndian(span[0x0e..]);
        var numberOfFats = span[0x10];
        var rootEntryCount = BinaryPrimitives.ReadUInt16LittleEndian(span[0x11..]);
        var totalSectors16 = BinaryPrimitives.ReadUInt16LittleEndian(span[0x13..]);
        var fatSize16 = BinaryPrimitives.ReadUInt16LittleEndian(span[0x16..]);
        var totalSectors32 = BinaryPrimitives.ReadUInt32LittleEndian(span[0x20..]);
        var fatSize32 = BinaryPrimitives.ReadUInt32LittleEndian(span[0x24..]);
        var extFlags = BinaryPrimitives.ReadUInt16LittleEndian(span[0x28..]);
        var rootCluster = BinaryPrimitives.ReadUInt32LittleEndian(span[0x2c..]);
        var fsInfoSector = BinaryPrimitives.ReadUInt16LittleEndian(span[0x30..]);
        var backupBootSector = BinaryPrimitives.ReadUInt16LittleEndian(span[0x32..]);

        var isValid = span[0x1fe] == 0x55 && span[0x1ff] == 0xaa &&
                      bytesPerSector is 512 or 1024 or 2048 or 4096 &&
                      sectorsPerCluster != 0 && (sectorsPerCluster & (sectorsPerCluster - 1)) == 0 &&
                      reservedSectors > 0 && numberOfFats > 0 && rootEntryCount == 0 && totalSectors16 == 0 &&
                      fatSize16 == 0 && fatSize32 > 0 && totalSectors32 > 0;
        if (!isValid)
        {
            return new Result<Fat32Layout>(new Error("Partition doesn't contain a FAT32 file system"));
        }

        var layout = new Fat32Layout
        {
            BytesPerSector = bytesPerSector,
            SectorsPerCluster = sectorsPerCluster,
            ReservedSectors = reservedSectors,
            NumberOfFats = numberOfFats,
            FatSize = fatSize32,
            TotalSectors = totalSectors32,
            RootCluster = rootCluster,
            FsInfoSector = fsInfoSector,
            BackupBootSector = backupBootSector,
            IsMirroringDisabled = (extFlags & 0x80) != 0,
            ActiveFat = extFlags & 0xf
        };

        if (layout.DataStartSector >= totalSectors32 || layout.ClusterCount < MinClusterCount)
        {
            return new Result<Fat32Layout>(new Error("Partition doesn't contain a FAT32 file system"));
        }

        if (layout.FatCapacity < layout.ClusterCount || rootCluster < 2 || rootCluster > layout.MaxCluster ||
            (layout.IsMirroringDisabled && layout.ActiveFat >= numberOfFats))
        {
            return new Result<Fat32Layout>(new Error("FAT32 file system has an invalid boot sector"));
        }

        return new Result<Fat32Layout>(layout);
    }
}

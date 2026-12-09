using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.ExFat;

/// <summary>
/// Boot sector of exFAT file system with layout of regions and fields used to move and resize file system.
/// </summary>
/// <param name="Layout">Layout of exFAT regions.</param>
/// <param name="RootCluster">First cluster of root directory.</param>
/// <param name="VolumeFlags">Volume flags with active fat (bit 0), volume dirty (bit 1) and media failure
/// (bit 2).</param>
/// <param name="NumberOfFats">Number of fats, 2 for TexFAT.</param>
/// <param name="PercentInUse">Percent of clusters in cluster heap, which are allocated. 0xff is not available.</param>
/// <param name="PartitionOffset">Start sector of partition, 0 means ignored.</param>
public record ExFatBootSector(ExFatLayout Layout, uint RootCluster, ushort VolumeFlags, byte NumberOfFats,
    byte PercentInUse, ulong PartitionOffset)
{
    public const int BootRegionSectors = 12;
    public const ushort VolumeFlagActiveFat = 0x1;
    public const ushort VolumeFlagVolumeDirty = 0x2;

    /// <summary>
    /// Read boot sector of exFAT file system at offset in stream.
    /// </summary>
    public static async Task<Result<ExFatBootSector>> Read(Stream stream, long offset, CancellationToken token)
    {
        var bytes = new byte[512];
        stream.Seek(offset, SeekOrigin.Begin);
        var bytesRead = await stream.ReadAsync(bytes, token);
        return bytesRead < bytes.Length
            ? new Result<ExFatBootSector>(new Error("Boot sector can't be read"))
            : Parse(bytes);
    }

    /// <summary>
    /// Parse exFAT boot sector.
    /// </summary>
    public static Result<ExFatBootSector> Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 512 || Encoding.ASCII.GetString(bytes.Slice(3, 8)) != "EXFAT   " ||
            bytes[510] != 0x55 || bytes[511] != 0xaa)
        {
            return new Result<ExFatBootSector>(new Error("Not an exFAT file system"));
        }

        var partitionOffset = BinaryPrimitives.ReadUInt64LittleEndian(bytes[64..]);
        var volumeLength = BinaryPrimitives.ReadUInt64LittleEndian(bytes[72..]);
        var fatOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[80..]);
        var fatLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes[84..]);
        var clusterHeapOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes[88..]);
        var clusterCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes[92..]);
        var rootCluster = BinaryPrimitives.ReadUInt32LittleEndian(bytes[96..]);
        var volumeFlags = BinaryPrimitives.ReadUInt16LittleEndian(bytes[106..]);
        var bytesPerSectorShift = bytes[108];
        var sectorsPerClusterShift = bytes[109];
        var numberOfFats = bytes[110];
        var percentInUse = bytes[112];

        if (bytesPerSectorShift is < 9 or > 12 || sectorsPerClusterShift > 25 - bytesPerSectorShift ||
            numberOfFats is < 1 or > 2 || fatOffset < 24 || fatLength == 0 || clusterCount == 0 ||
            clusterHeapOffset < fatOffset + (ulong)fatLength * numberOfFats ||
            clusterHeapOffset + ((ulong)clusterCount << sectorsPerClusterShift) > volumeLength ||
            rootCluster < 2 || rootCluster > (ulong)clusterCount + 1)
        {
            return new Result<ExFatBootSector>(new Error("Invalid exFAT boot sector"));
        }

        var layout = new ExFatLayout(1 << bytesPerSectorShift, 1 << sectorsPerClusterShift, volumeLength, fatOffset,
            fatLength, clusterHeapOffset, clusterCount);
        return new Result<ExFatBootSector>(new ExFatBootSector(layout, rootCluster, volumeFlags, numberOfFats,
            percentInUse, partitionOffset));
    }

    /// <summary>
    /// Update main and backup boot regions. Each boot region is read, updated and written with a new boot checksum,
    /// so fields not updated are kept as they are in each boot region.
    /// </summary>
    public static async Task UpdateBootRegions(Stream stream, long offset, int bytesPerSector,
        Action<byte[]> update)
    {
        var bootRegion = new byte[BootRegionSectors * bytesPerSector];
        foreach (var regionOffset in new[] { 0L, (long)BootRegionSectors * bytesPerSector })
        {
            stream.Seek(offset + regionOffset, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(bootRegion, CancellationToken.None);

            update(bootRegion);

            var checksum = ExFatFormatter.CalculateBootChecksum(bootRegion, bytesPerSector);
            for (var i = 11 * bytesPerSector; i < 12 * bytesPerSector; i += 4)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bootRegion.AsSpan(i), checksum);
            }

            stream.Seek(offset + regionOffset, SeekOrigin.Begin);
            await stream.WriteAsync(bootRegion, CancellationToken.None);
        }
    }
}

using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Ntfs;

/// <summary>
/// NTFS boot sector with BIOS parameter block. A backup of boot sector is stored in sector after last sector of file
/// system, which is at total sectors relative to start of file system.
/// </summary>
public class NtfsBootSector
{
    public const string OemId = "NTFS    ";
    public const int HiddenSectorsOffset = 0x1c;
    public const int TotalSectorsOffset = 0x28;
    public const int MftLcnOffset = 0x30;
    public const int MftMirrorLcnOffset = 0x38;

    public int BytesPerSector { get; private init; }
    public int SectorsPerCluster { get; private init; }
    public uint HiddenSectors { get; private init; }
    public long TotalSectors { get; private init; }
    public long MftLcn { get; private init; }
    public long MftMirrorLcn { get; private init; }
    public int MftRecordSize { get; private init; }
    public int IndexRecordSize { get; private init; }

    public int ClusterSize => BytesPerSector * SectorsPerCluster;
    public long ClusterCount => TotalSectors / SectorsPerCluster;

    /// <summary>
    /// Size of file system including backup boot sector.
    /// </summary>
    public long Size => (TotalSectors + 1) * BytesPerSector;

    /// <summary>
    /// Offset of backup boot sector relative to start of file system.
    /// </summary>
    public long BackupBootSectorOffset => TotalSectors * BytesPerSector;

    public static Result<NtfsBootSector> Parse(byte[] bytes)
    {
        // boot sector signature 0x55aa isn't checked, as it isn't written by all formatters, e.g. DiscUtils
        if (bytes.Length < 512 || Encoding.ASCII.GetString(bytes, 3, 8) != OemId)
        {
            return new Result<NtfsBootSector>(new Error("Boot sector doesn't contain a NTFS file system"));
        }

        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0x0b));
        if (bytesPerSector != 512 && bytesPerSector != 1024 && bytesPerSector != 2048 && bytesPerSector != 4096)
        {
            return new Result<NtfsBootSector>(new Error($"Invalid NTFS bytes per sector '{bytesPerSector}'"));
        }

        // sectors per cluster larger than 128 are stored as negative power of 2
        var sectorsPerClusterValue = bytes[0x0d];
        var sectorsPerCluster = sectorsPerClusterValue > 0x80
            ? 1 << (256 - sectorsPerClusterValue)
            : sectorsPerClusterValue;
        if (sectorsPerCluster == 0 || (sectorsPerCluster & (sectorsPerCluster - 1)) != 0 ||
            (long)sectorsPerCluster * bytesPerSector > 2 * 1024 * 1024)
        {
            return new Result<NtfsBootSector>(
                new Error($"Invalid NTFS sectors per cluster '{sectorsPerClusterValue}'"));
        }

        var clusterSize = sectorsPerCluster * bytesPerSector;
        var totalSectors = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(TotalSectorsOffset));
        var mftLcn = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(MftLcnOffset));
        var mftMirrorLcn = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(MftMirrorLcnOffset));
        var clusterCount = totalSectors / sectorsPerCluster;
        if (totalSectors <= 0 || mftLcn <= 0 || mftLcn >= clusterCount || mftMirrorLcn <= 0 ||
            mftMirrorLcn >= clusterCount)
        {
            return new Result<NtfsBootSector>(new Error("Invalid NTFS total sectors or MFT location"));
        }

        var mftRecordSize = GetRecordSize((sbyte)bytes[0x40], clusterSize);
        var indexRecordSize = GetRecordSize((sbyte)bytes[0x44], clusterSize);
        if (mftRecordSize < 512 || mftRecordSize > 64 * 1024 || (mftRecordSize & (mftRecordSize - 1)) != 0 ||
            indexRecordSize < 512 || (indexRecordSize & (indexRecordSize - 1)) != 0)
        {
            return new Result<NtfsBootSector>(new Error("Invalid NTFS MFT record or index record size"));
        }

        return new Result<NtfsBootSector>(new NtfsBootSector
        {
            BytesPerSector = bytesPerSector,
            SectorsPerCluster = sectorsPerCluster,
            HiddenSectors = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(HiddenSectorsOffset)),
            TotalSectors = totalSectors,
            MftLcn = mftLcn,
            MftMirrorLcn = mftMirrorLcn,
            MftRecordSize = mftRecordSize,
            IndexRecordSize = indexRecordSize
        });
    }

    /// <summary>
    /// Record size is stored as clusters per record or as negative power of 2 in bytes, when record is smaller than
    /// a cluster.
    /// </summary>
    private static int GetRecordSize(sbyte value, int clusterSize) =>
        value < 0 ? (-value > 30 ? 0 : 1 << -value) : value * clusterSize;

    public static async Task<Result<NtfsBootSector>> Read(Stream stream, long offset, CancellationToken token)
    {
        var bytesResult = await ReadSector(stream, offset, token);
        return bytesResult.IsFaulted
            ? new Result<NtfsBootSector>(bytesResult.Error)
            : Parse(bytesResult.Value);
    }

    public static async Task<Result<byte[]>> ReadSector(Stream stream, long offset, CancellationToken token)
    {
        if (offset < 0 || offset + 512 > stream.Length)
        {
            return new Result<byte[]>(new Error("Boot sector is outside of disk"));
        }

        var bytes = new byte[512];
        stream.Seek(offset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bytes, token);
        return new Result<byte[]>(bytes);
    }
}

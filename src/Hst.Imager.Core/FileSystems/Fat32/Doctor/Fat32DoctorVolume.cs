using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.Fat32.Doctor;

/// <summary>
/// FAT32 file system opened for checking, repairing or salvaging. Layout is read from boot sector or backup boot
/// sector, if boot sector is invalid. All reads and writes are whole sectors, as physical drives only support
/// reading and writing sectors.
/// </summary>
public class Fat32DoctorVolume
{
    public const uint EntryMask = 0x0FFFFFFF;
    public const uint BadCluster = 0x0FFFFFF7;
    public const uint EndOfChain = 0x0FFFFFF8;
    public const uint EndOfChainMarker = 0x0FFFFFFF;

    /// <summary>
    /// Default sector of backup boot sector used, if boot sector is invalid.
    /// </summary>
    public const int DefaultBackupBootSector = 6;

    private const int ChunkSize = 1024 * 1024;

    private Fat32DoctorVolume(Stream stream, long offset, Fat32Layout layout, byte[] bootSector,
        bool bootSectorValid, int backupBootSector, byte[] backupBootSectorBytes, bool backupBootSectorValid)
    {
        Stream = stream;
        Offset = offset;
        Layout = layout;
        BootSector = bootSector;
        BootSectorValid = bootSectorValid;
        BackupBootSector = backupBootSector;
        BackupBootSectorBytes = backupBootSectorBytes;
        BackupBootSectorValid = backupBootSectorValid;
    }

    public Stream Stream { get; }

    /// <summary>
    /// Offset of file system in stream.
    /// </summary>
    public long Offset { get; }

    /// <summary>
    /// Layout read from boot sector or backup boot sector, if boot sector is invalid.
    /// </summary>
    public Fat32Layout Layout { get; }

    /// <summary>
    /// Bytes of boot sector.
    /// </summary>
    public byte[] BootSector { get; }

    public bool BootSectorValid { get; }

    /// <summary>
    /// Sector number of backup boot sector. 0, if file system doesn't have a backup boot sector.
    /// </summary>
    public int BackupBootSector { get; }

    /// <summary>
    /// Bytes of backup boot sector. Null, if file system doesn't have a backup boot sector.
    /// </summary>
    public byte[] BackupBootSectorBytes { get; }

    public bool BackupBootSectorValid { get; }

    /// <summary>
    /// Fat number used, which is active fat, if mirroring is disabled. Otherwise first fat.
    /// </summary>
    public int ActiveFat => Layout.IsMirroringDisabled ? Layout.ActiveFat : 0;

    public uint MaxCluster => Layout.MaxCluster;

    public bool IsPointer(uint value) => value >= 2 && value <= Layout.MaxCluster;

    /// <summary>
    /// Fat entry value is valid: free, bad, end of chain or pointer to valid cluster.
    /// </summary>
    public bool IsValidEntry(uint value)
    {
        var masked = value & EntryMask;
        return masked == 0 || masked == BadCluster || masked >= EndOfChain || IsPointer(masked);
    }

    public static bool IsUsed(uint value)
    {
        var masked = value & EntryMask;
        return masked != 0 && masked != BadCluster;
    }

    /// <summary>
    /// Stream at offset contains a FAT32 file system with a valid boot sector or backup boot sector.
    /// </summary>
    public static async Task<bool> HasFileSystem(Stream stream, long offset, CancellationToken token = default)
    {
        try
        {
            return (await Open(stream, offset, token)).IsSuccess;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Open FAT32 file system at offset in stream. Layout is read from boot sector or backup boot sector, if boot
    /// sector is invalid.
    /// </summary>
    public static async Task<Result<Fat32DoctorVolume>> Open(Stream stream, long offset, CancellationToken token)
    {
        var bootSector = await TryReadSector(stream, offset, 0, 512, token);
        var bootSectorLayout = bootSector == null ? null : Parse(bootSector);

        if (bootSectorLayout != null)
        {
            if (bootSectorLayout.BytesPerSector != 512)
            {
                bootSector = await TryReadSector(stream, offset, 0, bootSectorLayout.BytesPerSector, token);
            }

            var backupBootSector = bootSectorLayout.BackupBootSector > 0 &&
                                   bootSectorLayout.BackupBootSector < bootSectorLayout.ReservedSectors
                ? bootSectorLayout.BackupBootSector
                : 0;
            var backupBytes = backupBootSector > 0
                ? await TryReadSector(stream, offset, backupBootSector, bootSectorLayout.BytesPerSector, token)
                : null;
            var backupLayout = backupBytes == null ? null : Parse(backupBytes);

            return new Result<Fat32DoctorVolume>(new Fat32DoctorVolume(stream, offset, bootSectorLayout,
                bootSector, true, backupBytes == null ? 0 : backupBootSector, backupBytes, backupLayout != null));
        }

        // boot sector is invalid, try backup boot sector at default sector for supported sector sizes
        foreach (var bytesPerSector in new[] { 512, 1024, 2048, 4096 })
        {
            var backupBytes = await TryReadSector(stream, offset, DefaultBackupBootSector, bytesPerSector, token);
            var backupLayout = backupBytes == null ? null : Parse(backupBytes);
            if (backupLayout == null || backupLayout.BytesPerSector != bytesPerSector ||
                backupLayout.BackupBootSector != DefaultBackupBootSector)
            {
                continue;
            }

            var primaryBytes = await TryReadSector(stream, offset, 0, bytesPerSector, token) ??
                               new byte[bytesPerSector];
            return new Result<Fat32DoctorVolume>(new Fat32DoctorVolume(stream, offset, backupLayout,
                primaryBytes, false, DefaultBackupBootSector, backupBytes, true));
        }

        return new Result<Fat32DoctorVolume>(new Error(
            "No FAT32 file system found, boot sector and backup boot sector are invalid"));
    }

    private static Fat32Layout Parse(byte[] sector)
    {
        var result = Fat32Layout.Parse(sector);
        return result.IsSuccess ? result.Value : null;
    }

    private static async Task<byte[]> TryReadSector(Stream stream, long offset, long sector, int bytesPerSector,
        CancellationToken token)
    {
        var position = offset + sector * bytesPerSector;
        if (stream.CanSeek && position + bytesPerSector > stream.Length && stream.Length > 0)
        {
            return null;
        }

        var bytes = new byte[bytesPerSector];
        stream.Seek(position, SeekOrigin.Begin);
        return await stream.ReadAtLeastAsync(bytes, bytes.Length, false, token) < bytes.Length ? null : bytes;
    }

    public async Task<byte[]> ReadSectors(long sector, int count, CancellationToken token)
    {
        var bytes = new byte[count * Layout.BytesPerSector];
        Stream.Seek(Offset + sector * Layout.BytesPerSector, SeekOrigin.Begin);
        await Stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    public async Task WriteSectors(long sector, byte[] bytes)
    {
        Stream.Seek(Offset + sector * Layout.BytesPerSector, SeekOrigin.Begin);
        await Stream.WriteAsync(bytes, CancellationToken.None);
    }

    public async Task<byte[]> ReadCluster(uint cluster, CancellationToken token)
    {
        var bytes = new byte[Layout.ClusterSize];
        Stream.Seek(Offset + Layout.GetClusterOffset(cluster), SeekOrigin.Begin);
        await Stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    /// <summary>
    /// Read clusters into buffer at offset. Consecutive clusters are read with one read.
    /// </summary>
    public async Task ReadClusters(IReadOnlyList<uint> clusters, byte[] buffer, CancellationToken token)
    {
        var clusterSize = (int)Layout.ClusterSize;
        for (var i = 0; i < clusters.Count;)
        {
            var run = 1;
            while (i + run < clusters.Count && clusters[i + run] == clusters[i] + run &&
                   (run + 1) * clusterSize <= ChunkSize)
            {
                run++;
            }

            Stream.Seek(Offset + Layout.GetClusterOffset(clusters[i]), SeekOrigin.Begin);
            await Stream.ReadExactlyAsync(buffer.AsMemory(i * clusterSize, run * clusterSize), token);
            i += run;
        }
    }

    /// <summary>
    /// Write buffer to clusters. Buffer must be number of clusters times cluster size.
    /// </summary>
    public async Task WriteClusters(IReadOnlyList<uint> clusters, byte[] buffer)
    {
        var clusterSize = (int)Layout.ClusterSize;
        for (var i = 0; i < clusters.Count; i++)
        {
            Stream.Seek(Offset + Layout.GetClusterOffset(clusters[i]), SeekOrigin.Begin);
            await Stream.WriteAsync(buffer.AsMemory(i * clusterSize, clusterSize), CancellationToken.None);
        }
    }

    /// <summary>
    /// Read entries of fat number. Entries for cluster 0 to max cluster are returned.
    /// </summary>
    public async Task<uint[]> ReadFat(int fatNumber, CancellationToken token)
    {
        var entries = new uint[Layout.MaxCluster + 1];
        var buffer = new byte[ChunkSize];
        var size = GetFatReadSize(entries.Length);

        Stream.Seek(Offset + Layout.GetFatOffset(fatNumber), SeekOrigin.Begin);
        for (long position = 0; position < size; position += buffer.Length)
        {
            var length = (int)Math.Min(buffer.Length, size - position);
            await Stream.ReadExactlyAsync(buffer.AsMemory(0, length), token);
            var first = position / 4;
            var count = (int)Math.Min(length / 4, entries.Length - first);
            for (var i = 0; i < count; i++)
            {
                entries[first + i] = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(i * 4));
            }
        }

        return entries;
    }

    /// <summary>
    /// Write entries to all fats, if mirroring is enabled. Otherwise only to active fat. Only sectors with entries
    /// for clusters are written, so remaining sectors of fats are kept.
    /// </summary>
    public async Task WriteFat(uint[] entries)
    {
        var buffer = new byte[ChunkSize];
        var size = GetFatReadSize(entries.Length);
        var fatNumbers = Layout.IsMirroringDisabled
            ? new[] { Layout.ActiveFat }
            : EnumerateFats();

        foreach (var fatNumber in fatNumbers)
        {
            for (long position = 0; position < size; position += buffer.Length)
            {
                var length = (int)Math.Min(buffer.Length, size - position);
                var fatPosition = Offset + Layout.GetFatOffset(fatNumber) + position;

                // read chunk first to keep entries after last cluster in last sector
                Stream.Seek(fatPosition, SeekOrigin.Begin);
                await Stream.ReadExactlyAsync(buffer.AsMemory(0, length), CancellationToken.None);

                var first = position / 4;
                var count = (int)Math.Min(length / 4, entries.Length - first);
                for (var i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(i * 4), entries[first + i]);
                }

                Stream.Seek(fatPosition, SeekOrigin.Begin);
                await Stream.WriteAsync(buffer.AsMemory(0, length), CancellationToken.None);
            }
        }
    }

    private IEnumerable<int> EnumerateFats()
    {
        for (var fatNumber = 0; fatNumber < Layout.NumberOfFats; fatNumber++)
        {
            yield return fatNumber;
        }
    }

    /// <summary>
    /// Size of fat entries for clusters rounded up to whole sectors.
    /// </summary>
    private long GetFatReadSize(long entries) =>
        (entries * 4 + Layout.BytesPerSector - 1) / Layout.BytesPerSector * Layout.BytesPerSector;
}

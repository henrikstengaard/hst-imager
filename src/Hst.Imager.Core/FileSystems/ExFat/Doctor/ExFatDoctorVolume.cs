using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;

namespace Hst.Imager.Core.FileSystems.ExFat.Doctor;

/// <summary>
/// exFAT file system opened for checking, repairing or salvaging. Layout is read from main boot region or backup
/// boot region, if main boot region is invalid. All reads and writes are whole sectors, as physical drives only
/// support reading and writing sectors.
/// </summary>
public class ExFatDoctorVolume
{
    public const uint BadCluster = 0xFFFFFFF7;
    public const uint EndOfChain = 0xFFFFFFFF;
    public const uint MediaEntry = 0xFFFFFFF8;

    private const int ChunkSize = 1024 * 1024;

    private ExFatDoctorVolume(Stream stream, long offset, ExFatBootSector bootSector, byte[] mainBootRegion,
        bool mainBootRegionValid, byte[] backupBootRegion, bool backupBootRegionValid)
    {
        Stream = stream;
        Offset = offset;
        BootSector = bootSector;
        MainBootRegion = mainBootRegion;
        MainBootRegionValid = mainBootRegionValid;
        BackupBootRegion = backupBootRegion;
        BackupBootRegionValid = backupBootRegionValid;
    }

    public Stream Stream { get; }

    /// <summary>
    /// Offset of file system in stream.
    /// </summary>
    public long Offset { get; }

    /// <summary>
    /// Boot sector read from main boot region or backup boot region, if main boot region is invalid.
    /// </summary>
    public ExFatBootSector BootSector { get; }

    public ExFatLayout Layout => BootSector.Layout;

    /// <summary>
    /// Bytes of main boot region. Null, if main boot region can't be read.
    /// </summary>
    public byte[] MainBootRegion { get; }

    /// <summary>
    /// Main boot region has a valid boot sector and boot checksum.
    /// </summary>
    public bool MainBootRegionValid { get; }

    /// <summary>
    /// Bytes of backup boot region. Null, if backup boot region can't be read.
    /// </summary>
    public byte[] BackupBootRegion { get; }

    /// <summary>
    /// Backup boot region has a valid boot sector and boot checksum.
    /// </summary>
    public bool BackupBootRegionValid { get; }

    /// <summary>
    /// Layout is read from backup boot region, as main boot region is invalid.
    /// </summary>
    public bool UsesBackupBootRegion => !MainBootRegionValid && BackupBootRegionValid;

    /// <summary>
    /// File system has two file allocation tables and allocation bitmaps (TexFAT).
    /// </summary>
    public bool IsTexFat => BootSector.NumberOfFats == 2;

    /// <summary>
    /// Fat and allocation bitmap number used.
    /// </summary>
    public int ActiveFat => IsTexFat && (BootSector.VolumeFlags & ExFatBootSector.VolumeFlagActiveFat) != 0 ? 1 : 0;

    public uint MaxCluster => Layout.ClusterCount + 1;

    public long ClusterSize => Layout.BytesPerCluster;

    public bool IsPointer(uint value) => value >= 2 && value <= MaxCluster;

    /// <summary>
    /// Stream at offset contains an exFAT file system with a valid main boot region or backup boot region.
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
    /// Open exFAT file system at offset in stream. Layout is read from main boot region, backup boot region, if main
    /// boot region is invalid, or main boot sector, if both boot regions have invalid boot checksums.
    /// </summary>
    public static async Task<Result<ExFatDoctorVolume>> Open(Stream stream, long offset, CancellationToken token)
    {
        var mainSector = await TryRead(stream, offset, 512, token);
        var mainBootSector = mainSector == null ? null : Parse(mainSector);

        if (mainBootSector != null)
        {
            var bytesPerSector = mainBootSector.Layout.BytesPerSector;
            var mainRegion = await TryRead(stream, offset, ExFatBootSector.BootRegionSectors * bytesPerSector,
                token);
            var backupRegion = await TryRead(stream,
                offset + (long)ExFatBootSector.BootRegionSectors * bytesPerSector,
                ExFatBootSector.BootRegionSectors * bytesPerSector, token);
            var mainValid = IsValidBootRegion(mainRegion, bytesPerSector);
            var backupValid = IsValidBootRegion(backupRegion, bytesPerSector);
            var bootSector = !mainValid && backupValid ? Parse(backupRegion) : mainBootSector;
            if (mainRegion == null || OutsideStream(stream, offset, bootSector))
            {
                return CreateNotFoundError();
            }

            return new Result<ExFatDoctorVolume>(new ExFatDoctorVolume(stream, offset, bootSector, mainRegion,
                mainValid, backupRegion, backupValid));
        }

        // main boot sector is invalid, try backup boot region for supported sector sizes
        foreach (var bytesPerSector in new[] { 512, 1024, 2048, 4096 })
        {
            var backupRegion = await TryRead(stream,
                offset + (long)ExFatBootSector.BootRegionSectors * bytesPerSector,
                ExFatBootSector.BootRegionSectors * bytesPerSector, token);
            var backupBootSector = backupRegion == null ? null : Parse(backupRegion);
            if (backupBootSector == null || backupBootSector.Layout.BytesPerSector != bytesPerSector ||
                !IsValidBootRegion(backupRegion, bytesPerSector) || OutsideStream(stream, offset, backupBootSector))
            {
                continue;
            }

            var mainRegion = await TryRead(stream, offset, ExFatBootSector.BootRegionSectors * bytesPerSector,
                token) ?? new byte[ExFatBootSector.BootRegionSectors * bytesPerSector];
            return new Result<ExFatDoctorVolume>(new ExFatDoctorVolume(stream, offset, backupBootSector,
                mainRegion, false, backupRegion, true));
        }

        return CreateNotFoundError();
    }

    private static Result<ExFatDoctorVolume> CreateNotFoundError() =>
        new(new Error("No exFAT file system found, main and backup boot regions are invalid"));

    private static bool OutsideStream(Stream stream, long offset, ExFatBootSector bootSector) =>
        stream.CanSeek && stream.Length > 0 &&
        offset + (long)bootSector.Layout.ClusterHeapOffset * bootSector.Layout.BytesPerSector > stream.Length;

    private static ExFatBootSector Parse(byte[] bytes)
    {
        var result = ExFatBootSector.Parse(bytes);
        return result.IsSuccess ? result.Value : null;
    }

    /// <summary>
    /// Boot region has a valid boot sector and boot checksum sector with boot checksum of first 11 sectors.
    /// </summary>
    public static bool IsValidBootRegion(byte[] region, int bytesPerSector)
    {
        if (region == null || region.Length < ExFatBootSector.BootRegionSectors * bytesPerSector)
        {
            return false;
        }

        var bootSector = Parse(region);
        if (bootSector == null || bootSector.Layout.BytesPerSector != bytesPerSector)
        {
            return false;
        }

        var checksum = ExFatFormatter.CalculateBootChecksum(region, bytesPerSector);
        for (var i = 11 * bytesPerSector; i < 12 * bytesPerSector; i += 4)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(region.AsSpan(i)) != checksum)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task<byte[]> TryRead(Stream stream, long position, int length, CancellationToken token)
    {
        if (stream.CanSeek && stream.Length > 0 && position + length > stream.Length)
        {
            return null;
        }

        var bytes = new byte[length];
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
        var bytes = new byte[ClusterSize];
        Stream.Seek(Layout.GetClusterOffset(Offset, cluster), SeekOrigin.Begin);
        await Stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    /// <summary>
    /// Read clusters into buffer. Consecutive clusters are read with one read.
    /// </summary>
    public async Task ReadClusters(IReadOnlyList<uint> clusters, byte[] buffer, CancellationToken token)
    {
        var clusterSize = (int)ClusterSize;
        for (var i = 0; i < clusters.Count;)
        {
            var run = 1;
            while (i + run < clusters.Count && clusters[i + run] == clusters[i] + run &&
                   (long)(run + 1) * clusterSize <= ChunkSize)
            {
                run++;
            }

            Stream.Seek(Layout.GetClusterOffset(Offset, clusters[i]), SeekOrigin.Begin);
            await Stream.ReadExactlyAsync(buffer.AsMemory(i * clusterSize, run * clusterSize), token);
            i += run;
        }
    }

    /// <summary>
    /// Write buffer to clusters. Buffer must be number of clusters times cluster size.
    /// </summary>
    public async Task WriteClusters(IReadOnlyList<uint> clusters, byte[] buffer)
    {
        var clusterSize = (int)ClusterSize;
        for (var i = 0; i < clusters.Count; i++)
        {
            Stream.Seek(Layout.GetClusterOffset(Offset, clusters[i]), SeekOrigin.Begin);
            await Stream.WriteAsync(buffer.AsMemory(i * clusterSize, clusterSize), CancellationToken.None);
        }
    }

    private long GetFatOffset(int fatNumber) =>
        Offset + ((long)Layout.FatOffset + (long)fatNumber * Layout.FatLength) * Layout.BytesPerSector;

    /// <summary>
    /// Read entries of fat number. Entries for cluster 0 to max cluster are returned.
    /// </summary>
    public async Task<uint[]> ReadFat(int fatNumber, CancellationToken token)
    {
        var entries = new uint[MaxCluster + 1];
        var buffer = new byte[ChunkSize];
        var size = GetFatSize(entries.Length);

        Stream.Seek(GetFatOffset(fatNumber), SeekOrigin.Begin);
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
    /// Write entries to fat number. Only sectors with entries for clusters are written, so remaining sectors of fat
    /// are kept.
    /// </summary>
    public async Task WriteFat(int fatNumber, uint[] entries)
    {
        var buffer = new byte[ChunkSize];
        var size = GetFatSize(entries.Length);
        for (long position = 0; position < size; position += buffer.Length)
        {
            var length = (int)Math.Min(buffer.Length, size - position);
            var fatPosition = GetFatOffset(fatNumber) + position;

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

    /// <summary>
    /// Size of fat entries for clusters rounded up to whole sectors.
    /// </summary>
    private long GetFatSize(long entries) =>
        (entries * 4 + Layout.BytesPerSector - 1) / Layout.BytesPerSector * Layout.BytesPerSector;
}

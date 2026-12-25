using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.FileSystems.Fat32;

namespace Hst.Imager.Core.FileSystems.VolumeNames;

/// <summary>
/// Changes volume name of FAT12, FAT16 and FAT32 file systems, which is stored in a root directory entry and boot
/// sector.
/// </summary>
internal static class FatVolumeName
{
    public const int MaxLength = 11;
    public const string NoName = "NO NAME";

    private const byte AttributeVolumeId = 0x08;
    private const byte AttributeMask = 0x3f;
    private const byte DeletedEntry = 0xe5;
    private const byte ExtendedBootSignature = 0x29;

    // directories have max 65536 entries
    private const int MaxDirectorySize = 65536 * DirectoryData.EntrySize;

    /// <summary>
    /// Boot sector is a FAT12, FAT16 or FAT32 boot sector.
    /// </summary>
    public static bool IsFat(byte[] bootSector) =>
        IsFat32(bootSector) || GetFixedRootDirectory(bootSector).HasValue;

    private static bool IsFat32(byte[] bootSector) => Fat32Layout.Parse(bootSector).IsSuccess;

    /// <summary>
    /// Get offset and size of fixed root directory in FAT12 and FAT16 file systems. Null, if boot sector isn't valid.
    /// </summary>
    private static (long Offset, int Size)? GetFixedRootDirectory(byte[] bootSector)
    {
        var bytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(0x0b));
        var sectorsPerCluster = bootSector[0x0d];
        var reservedSectors = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(0x0e));
        var numberOfFats = bootSector[0x10];
        var rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(0x11));
        long totalSectors = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(0x13));
        var fatSize = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(0x16));
        if (totalSectors == 0)
        {
            totalSectors = BinaryPrimitives.ReadUInt32LittleEndian(bootSector.AsSpan(0x20));
        }

        if (bootSector[0x1fe] != 0x55 || bootSector[0x1ff] != 0xaa ||
            bytesPerSector is not (512 or 1024 or 2048 or 4096) || !BitOperations.IsPow2(sectorsPerCluster) ||
            reservedSectors == 0 || numberOfFats is < 1 or > 2 || rootEntries == 0 || fatSize == 0)
        {
            return null;
        }

        var rootSector = reservedSectors + (long)numberOfFats * fatSize;
        var rootSectors = (rootEntries * DirectoryData.EntrySize + bytesPerSector - 1) / bytesPerSector;
        return rootSector + rootSectors >= totalSectors
            ? null
            : (rootSector * bytesPerSector, rootSectors * bytesPerSector);
    }

    /// <summary>
    /// Read volume name from root directory. Empty, if file system doesn't have a volume name.
    /// </summary>
    public static async Task<Result<string>> Read(Stream stream, long offset, byte[] bootSector,
        CancellationToken token)
    {
        var directoryResult = await ReadRootDirectory(stream, offset, bootSector, token);
        if (directoryResult.IsFaulted)
        {
            return new Result<string>(directoryResult.Error);
        }

        var directory = directoryResult.Value;
        var (labelIndex, _, _) = FindEntries(directory);
        return new Result<string>(labelIndex == -1
            ? string.Empty
            : Encoding.ASCII.GetString(directory.GetEntry(labelIndex)[..MaxLength]).TrimEnd());
    }

    private static async Task<Result<DirectoryData>> ReadRootDirectory(Stream stream, long offset, byte[] bootSector,
        CancellationToken token)
    {
        var sectorSize = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(0x0b));
        var layoutResult = Fat32Layout.Parse(bootSector);
        if (layoutResult.IsFaulted)
        {
            var rootDirectory = GetFixedRootDirectory(bootSector)!.Value;
            return new Result<DirectoryData>(await DirectoryData.Read(stream, [offset + rootDirectory.Offset],
                rootDirectory.Size, sectorSize, token));
        }

        var clustersResult = await ReadRootClusters(stream, offset, layoutResult.Value, token);
        return clustersResult.IsFaulted
            ? new Result<DirectoryData>(clustersResult.Error)
            : new Result<DirectoryData>(await DirectoryData.Read(stream, clustersResult.Value,
                (int)layoutResult.Value.ClusterSize, sectorSize, token));
    }

    public static async Task<Result> Change(Stream stream, long offset, byte[] bootSector, string name,
        CancellationToken token)
    {
        var rootDirectoryResult = await ReadRootDirectory(stream, offset, bootSector, token);
        if (rootDirectoryResult.IsFaulted)
        {
            return new Result(rootDirectoryResult.Error);
        }

        var directoryResult = await UpdateDirectory(rootDirectoryResult.Value, name);
        if (directoryResult.IsFaulted)
        {
            return directoryResult;
        }

        // boot sector and backup boot sector of FAT32 file systems
        var sectorSize = BinaryPrimitives.ReadUInt16LittleEndian(bootSector.AsSpan(0x0b));
        var layoutResult = Fat32Layout.Parse(bootSector);
        var isFat32 = layoutResult.IsSuccess;
        await UpdateBootSector(stream, offset, sectorSize, isFat32, name);
        if (isFat32 && layoutResult.Value.BackupBootSector is var backup and > 0 and not 0xffff &&
            backup < layoutResult.Value.ReservedSectors)
        {
            await UpdateBootSector(stream, offset + (long)backup * sectorSize, sectorSize, true, name);
        }

        await stream.FlushAsync(CancellationToken.None);
        return new Result();
    }

    private static async Task<Result<List<long>>> ReadRootClusters(Stream stream, long offset, Fat32Layout layout,
        CancellationToken token)
    {
        var fatOffset = offset + layout.GetFatOffset(layout.IsMirroringDisabled ? layout.ActiveFat : 0);
        var maxClusters = Math.Max(1, MaxDirectorySize / layout.ClusterSize);
        var offsets = new List<long>();
        var cluster = layout.RootCluster;
        var sector = new byte[layout.BytesPerSector];
        while (true)
        {
            if (cluster < 2 || cluster > layout.MaxCluster || offsets.Count >= maxClusters)
            {
                return new Result<List<long>>(new Error("FAT32 root directory has an invalid cluster chain"));
            }

            offsets.Add(offset + layout.GetClusterOffset(cluster));

            var position = cluster * 4L;
            stream.Seek(fatOffset + position / sector.Length * sector.Length, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(sector, token);
            cluster = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan((int)(position % sector.Length))) &
                      0x0fffffff;
            if (cluster >= 0x0ffffff8)
            {
                return new Result<List<long>>(offsets);
            }
        }
    }

    /// <summary>
    /// Find volume name entry, first deleted entry and end of directory. Indexes are -1, if not found.
    /// </summary>
    private static (int LabelIndex, int FreeIndex, int EndIndex) FindEntries(DirectoryData directory)
    {
        var freeIndex = -1;
        for (var i = 0; i < directory.Count; i++)
        {
            var entry = directory.GetEntry(i);
            if (entry[0] == 0)
            {
                return (-1, freeIndex, i);
            }

            if (entry[0] == DeletedEntry)
            {
                freeIndex = freeIndex == -1 ? i : freeIndex;
            }
            else if ((entry[0x0b] & AttributeMask) == AttributeVolumeId)
            {
                return (i, freeIndex, -1);
            }
        }

        return (-1, freeIndex, -1);
    }

    private static async Task<Result> UpdateDirectory(DirectoryData directory, string name)
    {
        var (labelIndex, freeIndex, endIndex) = FindEntries(directory);

        if (name.Length == 0)
        {
            if (labelIndex != -1)
            {
                directory.GetEntry(labelIndex)[0] = DeletedEntry;
                await directory.WriteEntry(labelIndex);
            }

            return new Result();
        }

        var index = labelIndex != -1 ? labelIndex : freeIndex != -1 ? freeIndex : endIndex;
        if (index == -1)
        {
            return new Result(new Error("Root directory doesn't have room for a volume name"));
        }

        if (labelIndex == -1)
        {
            if (index == endIndex)
            {
                await directory.MoveEnd(endIndex);
            }

            directory.GetEntry(index).Clear();
            directory.GetEntry(index)[0x0b] = AttributeVolumeId;
        }

        WriteName(directory.GetEntry(index), name);
        var now = DateTime.Now;
        BinaryPrimitives.WriteUInt16LittleEndian(directory.GetEntry(index)[0x16..],
            (ushort)(now.Hour << 11 | now.Minute << 5 | now.Second / 2));
        BinaryPrimitives.WriteUInt16LittleEndian(directory.GetEntry(index)[0x18..],
            (ushort)((now.Year - 1980) << 9 | now.Month << 5 | now.Day));
        await directory.WriteEntry(index);
        return new Result();
    }

    private static void WriteName(Span<byte> destination, string name) =>
        Encoding.ASCII.GetBytes(name.PadRight(MaxLength), destination);

    private static async Task UpdateBootSector(Stream stream, long offset, int sectorSize, bool isFat32, string name)
    {
        var sector = new byte[sectorSize];
        stream.Seek(offset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(sector, CancellationToken.None);

        // boot sector only has a volume name with extended boot signature. backup boot sector might not be used
        var signatureOffset = isFat32 ? 0x42 : 0x26;
        if (sector[0x1fe] != 0x55 || sector[0x1ff] != 0xaa || sector[signatureOffset] != ExtendedBootSignature)
        {
            return;
        }

        WriteName(sector.AsSpan(signatureOffset + 5), name.Length == 0 ? NoName : name);
        stream.Seek(offset, SeekOrigin.Begin);
        await stream.WriteAsync(sector, CancellationToken.None);
    }
}

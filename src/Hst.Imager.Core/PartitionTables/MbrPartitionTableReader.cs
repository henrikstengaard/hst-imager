using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Partitions;
using Hst.Imager.Core.Commands;
using PartitionInfo = Hst.Imager.Core.Commands.PartitionInfo;

namespace Hst.Imager.Core.PartitionTables;

public static class MbrPartitionTableReader
{
    public static BiosPartitionTable Read(VirtualDisk disk)
    {
        try
        {
            disk.Content.Position = 0;
            return new BiosPartitionTable(disk);
        }
        catch (Exception)
        {
            // ignored, if read bios partition table fails
        }

        return null;
    }

    public static async Task<PartitionTableInfo> Read(VirtualDisk disk, BiosPartitionTable biosPartitionTable)
    {
        if (!biosPartitionTable.DiskGeometry.HasValue)
        {
            throw new InvalidOperationException("Disk geometry is not available in BIOS partition table");
        }

        var totalSectors = disk.Capacity / disk.SectorSize;
        var lastSector = totalSectors - 100;

        var mbrPartitionNumber = 0;
        var mbrPartitions = new List<PartitionInfo>();
        foreach (var partition in biosPartitionTable.Partitions.OfType<BiosPartitionInfo>())
        {
            mbrPartitions.Add(await ReadMbrPartitionInfo(++mbrPartitionNumber, disk, partition));
        }

        return new PartitionTableInfo
        {
            Type = PartitionTableType.MasterBootRecord,
            DiskGeometry = new DiskGeometryInfo
            {
                Capacity = disk.Capacity,
                TotalSectors = totalSectors,
                BytesPerSector = biosPartitionTable.DiskGeometry.Value.BytesPerSector,
                HeadsPerCylinder = biosPartitionTable.DiskGeometry.Value.HeadsPerCylinder,
                Cylinders = biosPartitionTable.DiskGeometry.Value.Cylinders,
                SectorsPerTrack = biosPartitionTable.DiskGeometry.Value.SectorsPerTrack
            },
            Size = disk.Capacity,
            Sectors = totalSectors,
            Cylinders = 0,
            Partitions = mbrPartitions,
            ExtendedPartitions = (await ReadExtendedPartitions(disk.Content, disk.SectorSize))
                .Select(x => new PartitionTableReservedInfo
                {
                    StartOffset = x.StartSector * disk.SectorSize,
                    EndOffset = (x.EndSector + 1) * disk.SectorSize - 1,
                    StartSector = x.StartSector,
                    EndSector = x.EndSector,
                    Size = (x.EndSector - x.StartSector + 1) * disk.SectorSize
                }).ToList(),
            Reserved = new PartitionTableReservedInfo
            {
                StartOffset = 0,
                EndOffset = 511,
                StartSector = 0,
                EndSector = 0,
                StartCylinder = 0,
                EndCylinder = 0,
                Size = 512
            },
            StartOffset = 0,
            EndOffset = disk.Capacity - 1,
            StartSector = 0,
            EndSector = lastSector
        };
    }
    
    /// <summary>
    /// Partition types of extended partitions, which contain logical partitions.
    /// </summary>
    private static readonly byte[] ExtendedPartitionTypes = [0x05, 0x0f, 0x85];

    /// <summary>
    /// Read start and end sector of extended partitions from primary partition entries in master boot record.
    /// </summary>
    public static async Task<IReadOnlyList<(long StartSector, long EndSector)>> ReadExtendedPartitions(
        Stream stream, int sectorSize)
    {
        var sector = new byte[sectorSize];
        stream.Seek(0, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(sector);

        var extendedPartitions = new List<(long StartSector, long EndSector)>();
        for (var i = 0; i < 4; i++)
        {
            var entry = sector.AsSpan(0x1be + i * 16, 16);
            var startSector = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            var sectors = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (ExtendedPartitionTypes.Contains(entry[4]) && sectors > 0)
            {
                extendedPartitions.Add((startSector, (long)startSector + sectors - 1));
            }
        }

        return extendedPartitions;
    }

    private static async Task<PartitionInfo> ReadMbrPartitionInfo(int mbrPartitionNumber, VirtualDisk disk,
        BiosPartitionInfo biosPartitionInfo)
    {
        var fileSystemInfo = await FileSystemReader.ReadFileSystem(disk, biosPartitionInfo);

        var partitionType = GetPartitionType(biosPartitionInfo);
        
        return new PartitionInfo
        {
            IsActive = biosPartitionInfo.IsActive,
            IsPrimary = biosPartitionInfo.IsPrimary,
            PartitionNumber = mbrPartitionNumber,
            PartitionType = partitionType,
            FileSystem = fileSystemInfo?.FileSystemType,
            Size = biosPartitionInfo.SectorCount * disk.BlockSize,
            StartOffset = biosPartitionInfo.FirstSector * disk.BlockSize,
            EndOffset = ((biosPartitionInfo.LastSector + 1) * disk.BlockSize) - 1,
            StartSector = biosPartitionInfo.FirstSector,
            EndSector = biosPartitionInfo.LastSector,
            StartChs = new ChsAddressInfo
            {
                Cylinder = biosPartitionInfo.Start.Cylinder,
                Head = biosPartitionInfo.Start.Head,
                Sector = biosPartitionInfo.Start.Sector
            },
            EndChs = new ChsAddressInfo
            {
                Cylinder = biosPartitionInfo.End.Cylinder,
                Head = biosPartitionInfo.End.Head,
                Sector = biosPartitionInfo.End.Sector
            },
            VolumeSize = fileSystemInfo?.VolumeSize,
            VolumeFree = fileSystemInfo?.VolumeFree,
            VolumeName = fileSystemInfo?.VolumeName,
            BiosType = biosPartitionInfo.BiosType
        };
    }

    public static string GetPartitionType(DiscUtils.Partitions.PartitionInfo partitionInfo)
    {
        return partitionInfo.BiosType == Constants.BiosPartitionTypes.PiStormRdb
            ? Constants.FileSystemNames.PiStormRdb
            : partitionInfo.TypeAsString;
    }
}
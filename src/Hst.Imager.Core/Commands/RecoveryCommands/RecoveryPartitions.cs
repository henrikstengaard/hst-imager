using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DiscUtils.Partitions;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Models;

namespace Hst.Imager.Core.Commands.RecoveryCommands;

/// <summary>
/// Partition in master boot record or guid partition table.
/// </summary>
/// <param name="PartitionTable">Partition table, "mbr" or "gpt".</param>
/// <param name="Number">Partition number starting from 1, same as used in paths, e.g. "disk.img\mbr\1".</param>
/// <param name="Offset">Offset of partition in bytes.</param>
/// <param name="Size">Size of partition in bytes.</param>
/// <param name="IsPiStormRdb">Partition is a PiStorm rigid disk block partition.</param>
/// <param name="IsProtective">Partition is a protective master boot record partition for a guid partition table.</param>
public record RecoveryPartition(
    string PartitionTable,
    int Number,
    long Offset,
    long Size,
    bool IsPiStormRdb,
    bool IsProtective);

/// <summary>
/// Reads partitions in master boot record and guid partition table for file system recovery. Partitions are
/// numbered in the same order as DiscUtils lists them, which is the same as used by paths in other commands.
/// </summary>
public static class RecoveryPartitions
{
    private const byte GptProtectiveBiosType = 0xee;

    /// <summary>
    /// Read partitions in partition table "mbr" or "gpt". Returns null, if partition table isn't found.
    /// </summary>
    public static async Task<IReadOnlyList<RecoveryPartition>> Read(Media media, string partitionTable)
    {
        DiscUtils.VirtualDisk disk;
        try
        {
            disk = await MediaHelper.ResolveVirtualDisk(media);
        }
        catch (Exception)
        {
            return null;
        }

        var isGpt = partitionTable.Equals("gpt", StringComparison.OrdinalIgnoreCase);
        DiscUtils.Partitions.PartitionTable table;
        try
        {
            table = isGpt ? new GuidPartitionTable(disk) : new BiosPartitionTable(disk);
        }
        catch (Exception)
        {
            return null;
        }

        var sectorSize = disk.SectorSize;
        return table.Partitions.Select((x, i) => new RecoveryPartition(
                isGpt ? "gpt" : "mbr",
                i + 1,
                x.FirstSector * sectorSize,
                x.SectorCount * sectorSize,
                isGpt
                    ? x.GuidType == Constants.GuidPartitionTypes.PiStormRdb
                    : x.BiosType == Constants.BiosPartitionTypes.PiStormRdb,
                !isGpt && x.BiosType == GptProtectiveBiosType))
            .ToList();
    }
}

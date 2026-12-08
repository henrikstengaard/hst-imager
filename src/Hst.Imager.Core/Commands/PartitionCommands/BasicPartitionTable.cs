using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Partitions;
using Hst.Core;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Hst.Imager.Core.Helpers;
using Hst.Imager.Core.Models;
using Hst.Imager.Core.PartitionTables;

namespace Hst.Imager.Core.Commands.PartitionCommands;

/// <summary>
/// Partition in master boot record or guid partition table.
/// </summary>
/// <param name="Number">Partition number starting from 1.</param>
/// <param name="StartSector">Start sector.</param>
/// <param name="EndSector">End sector.</param>
/// <param name="CanChange">Start and end sector can be changed. Logical master boot record partitions can't.</param>
public record BasicPartition(int Number, long StartSector, long EndSector, bool CanChange)
{
    public long Sectors => EndSector - StartSector + 1;
}

/// <summary>
/// Master boot record or guid partition table with partitions, which can be moved and resized by changing their
/// start and end sector. Partitions are read with DiscUtils using same partition numbers as info commands and
/// changed by writing partition entries directly, as DiscUtils doesn't support changing partitions.
/// </summary>
public abstract class BasicPartitionTable
{
    protected BasicPartitionTable(Stream stream, int sectorSize, long firstUsableSector, long lastUsableSector,
        IReadOnlyList<BasicPartition> partitions, IReadOnlyList<(long StartSector, long EndSector)> reservedRanges)
    {
        Stream = stream;
        SectorSize = sectorSize;
        FirstUsableSector = firstUsableSector;
        LastUsableSector = lastUsableSector;
        Partitions = partitions;
        ReservedRanges = reservedRanges;
    }

    protected Stream Stream { get; }

    public abstract string Name { get; }

    public int SectorSize { get; }

    public long FirstUsableSector { get; }

    public long LastUsableSector { get; }

    public IReadOnlyList<BasicPartition> Partitions { get; private set; }

    /// <summary>
    /// Ranges of sectors, which are used without being a partition and can't be used by partitions, e.g. extended
    /// master boot record partitions containing logical partitions and their extended boot records.
    /// </summary>
    public IReadOnlyList<(long StartSector, long EndSector)> ReservedRanges { get; }

    /// <summary>
    /// Change start and end sector of partition.
    /// </summary>
    public async Task<Result> Update(BasicPartition partition, long startSector, long endSector)
    {
        var writeResult = await WriteEntry(partition, startSector, endSector);
        if (writeResult.IsFaulted)
        {
            return writeResult;
        }

        await Stream.FlushAsync(CancellationToken.None);
        Partitions = Partitions
            .Select(x => x.Number == partition.Number ? x with { StartSector = startSector, EndSector = endSector } : x)
            .ToList();
        return new Result();
    }

    /// <summary>
    /// Write start and end sector of partition in its partition entries. Nothing is written, if an entry isn't
    /// found.
    /// </summary>
    protected abstract Task<Result> WriteEntry(BasicPartition partition, long startSector, long endSector);

    /// <summary>
    /// Check partition table has entries for partition, which can be changed. Checked before partition data is
    /// moved, so partition table can be updated after moving it.
    /// </summary>
    public abstract Task<Result> CheckEntry(BasicPartition partition);

    /// <summary>
    /// Range is within usable sectors and doesn't overlap other partitions than partition or reserved ranges.
    /// </summary>
    public bool IsAvailable(BasicPartition partition, long startSector, long endSector) =>
        startSector >= FirstUsableSector && endSector <= LastUsableSector && startSector <= endSector &&
        !GetUsedRanges(partition).Any(x => x.StartSector <= endSector && startSector <= x.EndSector);

    /// <summary>
    /// Get last sector available for partition starting at start sector, which is the sector before next partition
    /// or reserved range or last usable sector.
    /// </summary>
    public long GetLastAvailableSector(BasicPartition partition, long startSector) =>
        GetUsedRanges(partition).Where(x => x.StartSector > startSector)
            .Select(x => x.StartSector - 1)
            .Append(LastUsableSector)
            .Min();

    /// <summary>
    /// Get ranges used by other partitions than partition and reserved ranges.
    /// </summary>
    private IEnumerable<(long StartSector, long EndSector)> GetUsedRanges(BasicPartition partition) =>
        Partitions.Where(x => x.Number != partition.Number)
            .Select(x => (x.StartSector, x.EndSector))
            .Concat(ReservedRanges);

    protected async Task<byte[]> ReadSectors(long sector, int count)
    {
        var bytes = new byte[count * SectorSize];
        Stream.Seek(sector * SectorSize, SeekOrigin.Begin);
        await Stream.ReadExactlyAsync(bytes);
        return bytes;
    }

    protected async Task WriteSectors(long sector, byte[] bytes)
    {
        Stream.Seek(sector * SectorSize, SeekOrigin.Begin);
        await Stream.WriteAsync(bytes);
    }

    /// <summary>
    /// Read master boot record or guid partition table from media.
    /// </summary>
    public static async Task<Result<BasicPartitionTable>> Read(ICommandHelper commandHelper, Media media,
        PartitionTableType tableType)
    {
        var disk = await MediaHelper.ResolveVirtualDisk(media);
        var stream = MediaHelper.GetStreamFromMedia(media);

        return tableType switch
        {
            PartitionTableType.MasterBootRecord => await MbrPartitionTable.Read(commandHelper, media, disk, stream),
            PartitionTableType.GuidPartitionTable => GptPartitionTable.Read(disk, stream),
            _ => new Result<BasicPartitionTable>(new Error($"Unsupported partition table '{tableType}'"))
        };
    }

    private class MbrPartitionTable(
        Stream stream,
        int sectorSize,
        long firstUsableSector,
        long lastUsableSector,
        IReadOnlyList<BasicPartition> partitions,
        IReadOnlyList<(long StartSector, long EndSector)> reservedRanges,
        Geometry geometry)
        : BasicPartitionTable(stream, sectorSize, firstUsableSector, lastUsableSector, partitions, reservedRanges)
    {
        public override string Name => "Master Boot Record";

        public static async Task<Result<BasicPartitionTable>> Read(ICommandHelper commandHelper, Media media,
            VirtualDisk disk, Stream stream)
        {
            BiosPartitionTable biosPartitionTable;
            try
            {
                biosPartitionTable = new BiosPartitionTable(disk);
            }
            catch (Exception)
            {
                return new Result<BasicPartitionTable>(new Error("Master Boot Record not found"));
            }

            var partitions = biosPartitionTable.Partitions.OfType<BiosPartitionInfo>()
                .Select((x, i) => new BasicPartition(i + 1, x.FirstSector, x.LastSector, x.IsPrimary))
                .ToList();

            // master boot record partitions in hybrid disk are placed after rigid disk block
            var firstUsableSector = 1L;
            var diskInfo = await commandHelper.ReadDiskInfo(media);
            var rdbPartitionTable = diskInfo?.PartitionTables.FirstOrDefault(x =>
                x.Type == PartitionTableType.RigidDiskBlock);
            if (rdbPartitionTable != null)
            {
                firstUsableSector = Math.Max(firstUsableSector,
                    (rdbPartitionTable.Size + disk.SectorSize - 1) / disk.SectorSize);
            }

            // master boot record stores start and number of sectors as 32-bit values
            var totalSectors = disk.Capacity / disk.SectorSize;
            var lastUsableSector = Math.Min(totalSectors - 1, uint.MaxValue - 1L);
            var geometry = biosPartitionTable.DiskGeometry ?? Geometry.FromCapacity(disk.Capacity, disk.SectorSize);

            // extended partitions aren't listed as partitions, but contain logical partitions and their extended
            // boot records, which primary partitions can't overlap
            var reservedRanges = await MbrPartitionTableReader.ReadExtendedPartitions(stream, disk.SectorSize);

            return new Result<BasicPartitionTable>(new MbrPartitionTable(stream, disk.SectorSize,
                firstUsableSector, lastUsableSector, partitions, reservedRanges, geometry));
        }

        public override async Task<Result> CheckEntry(BasicPartition partition) =>
            FindEntry(await ReadSectors(0, 1), partition) >= 0
                ? new Result()
                : new Result(CreateEntryNotFoundError(partition));

        private static Error CreateEntryNotFoundError(BasicPartition partition) =>
            new($"Master Boot Record partition entry for partition number '{partition.Number}' not found");

        /// <summary>
        /// Find offset of primary partition entry with start and size of partition or -1, if not found.
        /// </summary>
        private static int FindEntry(byte[] sector, BasicPartition partition)
        {
            for (var i = 0; i < 4; i++)
            {
                var offset = 0x1be + i * 16;
                var entry = sector.AsSpan(offset, 16);
                if (entry[4] != 0 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]) == partition.StartSector &&
                    BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]) == partition.Sectors)
                {
                    return offset;
                }
            }

            return -1;
        }

        protected override async Task<Result> WriteEntry(BasicPartition partition, long startSector,
            long endSector)
        {
            var sector = await ReadSectors(0, 1);
            var entryOffset = FindEntry(sector, partition);
            if (entryOffset < 0)
            {
                return new Result(CreateEntryNotFoundError(partition));
            }

            var newEntry = sector.AsSpan(entryOffset, 16);
            WriteChs(newEntry[1..], startSector);
            WriteChs(newEntry[5..], endSector);
            BinaryPrimitives.WriteUInt32LittleEndian(newEntry[8..], (uint)startSector);
            BinaryPrimitives.WriteUInt32LittleEndian(newEntry[12..], (uint)(endSector - startSector + 1));

            await WriteSectors(0, sector);
            return new Result();
        }

        /// <summary>
        /// Write cylinder, head and sector address. Addresses beyond 1023 cylinders use max address.
        /// </summary>
        private void WriteChs(Span<byte> bytes, long sector)
        {
            var chs = geometry.ToChsAddress(sector);
            int cylinder = chs.Cylinder, head = chs.Head, sectorNumber = chs.Sector;
            if (cylinder > 1023)
            {
                cylinder = 1023;
                head = 254;
                sectorNumber = 63;
            }

            bytes[0] = (byte)head;
            bytes[1] = (byte)((sectorNumber & 0x3f) | ((cylinder >> 2) & 0xc0));
            bytes[2] = (byte)(cylinder & 0xff);
        }
    }

    private class GptPartitionTable(
        Stream stream,
        int sectorSize,
        long firstUsableSector,
        long lastUsableSector,
        IReadOnlyList<BasicPartition> partitions,
        IReadOnlyDictionary<int, Guid> identities)
        : BasicPartitionTable(stream, sectorSize, firstUsableSector, lastUsableSector, partitions, [])
    {
        public override string Name => "Guid Partition Table";

        public static Result<BasicPartitionTable> Read(VirtualDisk disk, Stream stream)
        {
            GuidPartitionTable guidPartitionTable;
            try
            {
                guidPartitionTable = new GuidPartitionTable(disk);
            }
            catch (Exception)
            {
                return new Result<BasicPartitionTable>(new Error("Guid Partition Table not found"));
            }

            var guidPartitions = guidPartitionTable.Partitions.OfType<GuidPartitionInfo>().ToList();
            var partitions = guidPartitions
                .Select((x, i) => new BasicPartition(i + 1, x.FirstSector, x.LastSector, true))
                .ToList();
            var identities = guidPartitions.Select((x, i) => (Number: i + 1, x.Identity))
                .ToDictionary(x => x.Number, x => x.Identity);

            return new Result<BasicPartitionTable>(new GptPartitionTable(stream, disk.SectorSize,
                guidPartitionTable.FirstUsableSector, guidPartitionTable.LastUsableSector, partitions,
                identities));
        }

        /// <summary>
        /// Partition entries of primary or backup guid partition table.
        /// </summary>
        private record EntriesCopy(string Name, byte[] Header, long HeaderLba, byte[] Entries, int EntryCount,
            int EntrySize, long EntriesLba);

        public override async Task<Result> CheckEntry(BasicPartition partition)
        {
            var (_, error) = await FindEntries(partition);
            return error == null ? new Result() : new Result(error);
        }

        /// <summary>
        /// Read primary and backup partition entries, if backup header is valid, and find entry of partition in them.
        /// Returns error, if entry isn't found in one of them.
        /// </summary>
        private async Task<(IReadOnlyList<(EntriesCopy Copy, int EntryOffset)> Entries, Error Error)> FindEntries(
            BasicPartition partition)
        {
            var primaryHeader = await ReadSectors(1, 1);
            var backupLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(primaryHeader.AsSpan(32));
            var copies = new List<EntriesCopy> { await ReadEntriesCopy("primary", primaryHeader, 1) };

            var backupHeader = backupLba > 1 && (backupLba + 1) * SectorSize <= Stream.Length
                ? await ReadSectors(backupLba, 1)
                : null;
            if (backupHeader != null && backupHeader.AsSpan(0, 8).SequenceEqual("EFI PART"u8))
            {
                copies.Add(await ReadEntriesCopy("backup", backupHeader, backupLba));
            }

            var entries = new List<(EntriesCopy Copy, int EntryOffset)>();
            foreach (var copy in copies)
            {
                var entryOffset = FindEntry(copy.Entries, copy.EntryCount, copy.EntrySize, partition);
                if (entryOffset < 0)
                {
                    return ([], new Error(
                        $"Guid Partition Table {copy.Name} partition entry for partition number '{partition.Number}' not found or is different from primary partition entry. Repair Guid Partition Table, before partition is changed"));
                }

                entries.Add((copy, entryOffset));
            }

            return (entries, null);
        }

        private async Task<EntriesCopy> ReadEntriesCopy(string name, byte[] header, long headerLba)
        {
            var (entries, entryCount, entrySize, entriesLba) = await ReadEntries(header);
            return new EntriesCopy(name, header, headerLba, entries, entryCount, entrySize, entriesLba);
        }

        /// <summary>
        /// Read partition entries of header.
        /// </summary>
        private async Task<(byte[] Entries, int EntryCount, int EntrySize, long EntriesLba)> ReadEntries(
            byte[] header)
        {
            var entriesLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(72));
            var entryCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80));
            var entrySize = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84));
            var entriesSectors = ((long)entryCount * entrySize + SectorSize - 1) / SectorSize;
            return (await ReadSectors(entriesLba, (int)entriesSectors), entryCount, entrySize, entriesLba);
        }

        /// <summary>
        /// Find offset of partition entry with unique partition guid, first and last sector of partition or -1, if
        /// not found. Sectors are matched too, as cloned disks can have partitions with same unique partition guid.
        /// </summary>
        private int FindEntry(byte[] entries, int entryCount, int entrySize, BasicPartition partition)
        {
            var identity = identities[partition.Number];
            for (var i = 0; i < entryCount; i++)
            {
                var entry = entries.AsSpan(i * entrySize, entrySize);
                if (new Guid(entry.Slice(16, 16)) == identity &&
                    (long)BinaryPrimitives.ReadUInt64LittleEndian(entry[32..]) == partition.StartSector &&
                    (long)BinaryPrimitives.ReadUInt64LittleEndian(entry[40..]) == partition.EndSector)
                {
                    return i * entrySize;
                }
            }

            return -1;
        }

        protected override async Task<Result> WriteEntry(BasicPartition partition, long startSector,
            long endSector)
        {
            // entries are found in primary and backup partition entries before any of them are written
            var (entries, error) = await FindEntries(partition);
            if (error != null)
            {
                return new Result(error);
            }

            foreach (var (copy, entryOffset) in entries)
            {
                await WriteEntry(copy, entryOffset, startSector, endSector);
            }

            return new Result();
        }

        /// <summary>
        /// Write partition entry in partition entries and update checksums of header.
        /// </summary>
        private async Task WriteEntry(EntriesCopy copy, int entryOffset, long startSector, long endSector)
        {
            var header = copy.Header;
            var entries = copy.Entries;
            var headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));

            BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(entryOffset + 32), (ulong)startSector);
            BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(entryOffset + 40), (ulong)endSector);

            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(88),
                Crc32.Compute(entries.AsSpan(0, copy.EntryCount * copy.EntrySize)));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), Crc32.Compute(header.AsSpan(0, headerSize)));

            await WriteSectors(copy.EntriesLba, entries);
            await WriteSectors(copy.HeaderLba, header);
        }
    }
}

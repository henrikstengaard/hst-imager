using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.PartitionCommands;
using Hst.Imager.Core.Commands.RecoveryCommands;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartMoveCommandWithFat32 : Fat32PartitionTestBase
{
    private const long StartSector = 2048;

    private static Task<Result> Move(TestCommandHelper testCommandHelper, string path, PartitionTableType tableType,
        long startSector, int partitionNumber = 1, bool checkOnly = false) =>
        new PartMoveCommand(new NullLogger<PartMoveCommand>(), testCommandHelper, [], tableType, path,
            partitionNumber, startSector, checkOnly).Execute(default);

    /// <summary>
    /// Set unique partition guid of second guid partition table entry to unique partition guid of first entry like
    /// a cloned partition.
    /// </summary>
    private static Task SetSameUniquePartitionGuid(TestCommandHelper testCommandHelper, string path) =>
        UpdateGptEntries(testCommandHelper, path, true, true,
            (entries, entrySize) => entries.AsSpan(16, 16).CopyTo(entries.AsSpan(entrySize + 16, 16)));

    /// <summary>
    /// Set first sector of first partition entry in only primary or backup guid partition table. Setting a different
    /// first sector makes primary and backup partition entries different.
    /// </summary>
    private static Task SetFirstSector(TestCommandHelper testCommandHelper, string path, bool primary,
        long firstSector) =>
        UpdateGptEntries(testCommandHelper, path, primary, !primary,
            (entries, _) => BinaryPrimitives.WriteUInt64LittleEndian(entries.AsSpan(32), (ulong)firstSector));

    /// <summary>
    /// Update partition entries in primary and backup guid partition table and their checksums.
    /// </summary>
    private static async Task UpdateGptEntries(TestCommandHelper testCommandHelper, string path,
        bool updatePrimary, bool updateBackup, Action<byte[], int> update)
    {
        using var media = (await testCommandHelper.GetWritableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);

        async Task<byte[]> ReadSectors(long sector, int count)
        {
            var bytes = new byte[count * SectorSize];
            stream.Seek(sector * SectorSize, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(bytes);
            return bytes;
        }

        var primaryHeader = await ReadSectors(1, 1);
        var backupLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(primaryHeader.AsSpan(32));
        var headerLbas = new List<long>();
        if (updatePrimary)
        {
            headerLbas.Add(1);
        }

        if (updateBackup)
        {
            headerLbas.Add(backupLba);
        }

        foreach (var headerLba in headerLbas)
        {
            var header = await ReadSectors(headerLba, 1);
            var headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12));
            var entriesLba = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(72));
            var entryCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(80));
            var entrySize = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(84));
            var entries = await ReadSectors(entriesLba, entryCount * entrySize / SectorSize);

            update(entries, entrySize);

            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(88), Crc32.Compute(entries));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), Crc32.Compute(header.AsSpan(0, headerSize)));

            stream.Seek(entriesLba * SectorSize, SeekOrigin.Begin);
            await stream.WriteAsync(entries);
            stream.Seek(headerLba * SectorSize, SeekOrigin.Begin);
            await stream.WriteAsync(header);
        }
    }

    private static async Task<byte[]> ReadSector(TestCommandHelper testCommandHelper, string path, long sector)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = Helpers.MediaHelper.GetStreamFromMedia(media);
        var bytes = new byte[SectorSize];
        stream.Seek(sector * SectorSize, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bytes);
        return bytes;
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord, 20000)]
    [InlineData(PartitionTableType.MasterBootRecord, 200000)]
    [InlineData(PartitionTableType.GuidPartitionTable, 20000)]
    [InlineData(PartitionTableType.GuidPartitionTable, 200000)]
    public async Task When_MovingPartitionForward_Then_PartitionIsMovedAndFilesAreKept(
        PartitionTableType tableType, long sectors)
    {
        // arrange - disk with fat32 partition and file
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var data = CreateFileData(3 * 1024 * 1024, 1);
        await WriteFile(testCommandHelper, path, tableType, "dir\\file.bin", data);
        var newStartSector = StartSector + sectors;

        // act - move partition
        var result = await Move(testCommandHelper, path, tableType, newStartSector);

        // assert - partition is moved keeping its size
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, endSector) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(newStartSector, startSector);
        Assert.Equal(newStartSector + 64.MB() / SectorSize - 1, endSector);

        // assert - hidden sectors of file system is new start sector and file is kept
        Assert.Equal((uint)newStartSector, await ReadHiddenSectors(testCommandHelper, path, tableType));
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "dir\\file.bin"));
    }

    [Fact]
    public async Task When_MovingPartitionBackward_Then_PartitionIsMovedAndFilesAreKept()
    {
        // arrange - disk with fat32 partition and file
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var oldStartSector = StartSector + 30.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (oldStartSector, 64.MB() / SectorSize));
        var data = CreateFileData(3 * 1024 * 1024, 1);
        await WriteFile(testCommandHelper, path, tableType, "file.bin", data);

        // act - move partition backward
        var result = await Move(testCommandHelper, path, tableType, StartSector);

        // assert - partition is moved and file is kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
        Assert.Equal((uint)StartSector, await ReadHiddenSectors(testCommandHelper, path, tableType));
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file.bin"));
    }

    [Fact]
    public async Task When_MovingPartitionOverOtherPartition_Then_ErrorIsReturned()
    {
        // arrange - disk with two fat32 partitions
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var secondStartSector = StartSector + 70.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize),
            (secondStartSector, 40.MB() / SectorSize));

        // act - move first partition overlapping second partition
        var result = await Move(testCommandHelper, path, tableType, StartSector + 20.MB() / SectorSize);

        // assert - move fails and partition is unchanged
        Assert.True(result.IsFaulted);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_MovingPartitionAfterOtherPartition_Then_PartitionNumbersAreKept(
        PartitionTableType tableType)
    {
        // arrange - disk with two fat32 partitions and free space after them
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var secondStartSector = StartSector + 64.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 240.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize),
            (secondStartSector, 40.MB() / SectorSize));
        var data = CreateFileData(1024 * 1024, 1);
        await WriteFile(testCommandHelper, path, tableType, "file.bin", data);
        var newStartSector = StartSector + 120.MB() / SectorSize;

        // act - move first partition after second partition
        var result = await Move(testCommandHelper, path, tableType, newStartSector);

        // assert - first partition is moved and partition numbers are kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(newStartSector, (await ReadPartition(testCommandHelper, path, tableType, 1)).StartSector);
        Assert.Equal(secondStartSector, (await ReadPartition(testCommandHelper, path, tableType, 2)).StartSector);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file.bin"));
    }

    [Fact]
    public async Task When_CheckingPartition_Then_PartitionIsNotMoved()
    {
        // arrange - disk with fat32 partition
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 200.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));

        // act - check partition
        var result = await Move(testCommandHelper, path, tableType, 0, checkOnly: true);

        // assert - check succeeds and partition is not moved
        Assert.True(result.IsSuccess, result.Error?.Message);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
    }

    [Fact]
    public async Task When_MovingPartitionWithoutFat32_Then_ErrorIsReturnedAndPartitionIsNotMoved()
    {
        // arrange - disk with partition, which isn't formatted with fat32
        var tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512);
        using (var media = (await testCommandHelper.GetWritableFileMedia(path)).Value)
        {
            var disk = await Helpers.MediaHelper.ResolveVirtualDisk(media);
            new DiscUtils.Partitions.BiosPartitionTable(disk).CreatePrimaryBySector(StartSector,
                StartSector + 64.MB() / SectorSize - 1, DiscUtils.Partitions.BiosPartitionTypes.Fat32Lba, false);
        }

        // act - move partition
        var result = await Move(testCommandHelper, path, tableType, StartSector + 80.MB() / SectorSize);

        // assert - move fails and partition is not moved
        Assert.True(result.IsFaulted);
        Assert.Contains("FAT32", result.Error.Message);
        var (startSector, _) = await ReadPartition(testCommandHelper, path, tableType);
        Assert.Equal(StartSector, startSector);
    }

    [Fact]
    public async Task When_MovingGptPartitionWithSameUniqueGuidAsOtherPartition_Then_OnlyPartitionIsMoved()
    {
        // arrange - guid partition table disk with two fat32 partitions with same unique partition guid
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var secondStartSector = StartSector + 64.MB() / SectorSize;
        await CreateDisk(testCommandHelper, path, 240.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize),
            (secondStartSector, 40.MB() / SectorSize));
        var data = CreateFileData(1024 * 1024, 1);
        await WriteFile(testCommandHelper, path, tableType, "file.bin", data, 2);
        await SetSameUniquePartitionGuid(testCommandHelper, path);
        var newStartSector = StartSector + 120.MB() / SectorSize;

        // act - move second partition
        var result = await Move(testCommandHelper, path, tableType, newStartSector, 2);

        // assert - second partition is moved and first partition is unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal((StartSector, secondStartSector - 1), await ReadPartition(testCommandHelper, path, tableType, 1));
        Assert.Equal(newStartSector, (await ReadPartition(testCommandHelper, path, tableType, 2)).StartSector);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file.bin", 2));
        await CheckFileSystem(testCommandHelper, path, tableType, 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task When_MovingGptPartitionWithDifferentPrimaryAndBackupEntry_Then_ErrorIsReturnedAndNothingIsChanged(
        bool changePrimary)
    {
        // arrange - guid partition table disk with fat32 partition, which primary and backup partition entries are
        // different
        var tableType = PartitionTableType.GuidPartitionTable;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 160.MB(), tableType, 512, (StartSector, 64.MB() / SectorSize));
        var data = CreateFileData(1024 * 1024, 1);
        await WriteFile(testCommandHelper, path, tableType, "file.bin", data);
        var partition = await ReadPartition(testCommandHelper, path, tableType);
        var mbr = await ReadSector(testCommandHelper, path, 0);
        await SetFirstSector(testCommandHelper, path, changePrimary, 1000);

        // act - move partition
        var result = await Move(testCommandHelper, path, tableType, StartSector + 80.MB() / SectorSize);

        // assert - move fails before anything is changed
        Assert.True(result.IsFaulted);
        Assert.Contains("partition entry", result.Error.Message);

        // assert - partition, hidden sectors and file are unchanged, when changed partition entry is restored
        await SetFirstSector(testCommandHelper, path, changePrimary, StartSector);
        Assert.Equal(partition, await ReadPartition(testCommandHelper, path, tableType));
        Assert.Equal(mbr, await ReadSector(testCommandHelper, path, 0));
        Assert.Equal(StartSector, await ReadHiddenSectors(testCommandHelper, path, tableType));
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file.bin"));
    }
}

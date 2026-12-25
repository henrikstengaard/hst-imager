using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Helpers;
using Xunit;
using static Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests.PartLabelTestHelper;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartLabelCommandWithFat : Fat32PartitionTestBase
{
    private const long StartSector = 2048;
    private const long Sectors = 70 * 1024 * 1024 / 512;

    private static Task CreateDisk(TestCommandHelper testCommandHelper, string path, PartitionTableType tableType) =>
        CreateDisk(testCommandHelper, path, 100.MB(), tableType, 512, (StartSector, Sectors));

    private static async Task<byte[]> ReadBytes(TestCommandHelper testCommandHelper, string path, long offset,
        int count)
    {
        using var media = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var stream = MediaHelper.GetStreamFromMedia(media);
        var bytes = new byte[count];
        stream.Seek(offset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(bytes);
        return bytes;
    }

    private static async Task<string[]> ReadBootSectorNames(TestCommandHelper testCommandHelper, string path,
        PartitionTableType tableType)
    {
        var layout = await ReadLayout(testCommandHelper, path, tableType);
        var names = new string[2];
        for (var i = 0; i < names.Length; i++)
        {
            var sector = StartSector + i * layout.BackupBootSector;
            var bytes = await ReadBytes(testCommandHelper, path, sector * SectorSize, SectorSize);
            names[i] = Encoding.ASCII.GetString(bytes, 0x47, 11);
        }

        return names;
    }

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ChangingVolumeName_Then_NameIsChangedAndFilesAreKept(PartitionTableType tableType)
    {
        // arrange - disk with FAT32 partition and files
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, tableType);
        var files = GetFileNames(20).Select((x, i) => (Name: x, Data: CreateFileData(5000 + i, i))).ToArray();
        foreach (var (name, data) in files)
        {
            await WriteFile(testCommandHelper, path, tableType, name, data);
        }

        // act - change volume name
        var result = await ChangeLabel(testCommandHelper, path, tableType, "New name");

        // assert - volume name is changed to uppercase in root directory and both boot sectors
        Assert.True(result.IsSuccess, result.Error?.Message);
        await AssertVolumeName(testCommandHelper, path, tableType, "NEW NAME");
        Assert.Equal(new[] { "NEW NAME   ", "NEW NAME   " }, await ReadBootSectorNames(testCommandHelper, path, tableType));

        // assert - files are kept
        await CheckFileSystem(testCommandHelper, path, tableType);
        foreach (var (name, data) in files)
        {
            Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, name));
        }
    }

    [Fact]
    public async Task When_RemovingAndAddingVolumeName_Then_NameIsChanged()
    {
        // arrange - disk with FAT32 partition and file
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, tableType);
        var data = CreateFileData(5000, 1);
        await WriteFile(testCommandHelper, path, tableType, "file.bin", data);

        // act & assert - remove volume name
        var result = await ChangeLabel(testCommandHelper, path, tableType, string.Empty);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await AssertVolumeName(testCommandHelper, path, tableType, string.Empty);
        Assert.Equal(new[] { "NO NAME    ", "NO NAME    " }, await ReadBootSectorNames(testCommandHelper, path, tableType));

        // act & assert - file created uses directory entry of removed volume name, so volume name is added at end
        await WriteFile(testCommandHelper, path, tableType, "file2.bin", data);
        result = await ChangeLabel(testCommandHelper, path, tableType, "ADDED");
        Assert.True(result.IsSuccess, result.Error?.Message);
        await AssertVolumeName(testCommandHelper, path, tableType, "ADDED");
        await CheckFileSystem(testCommandHelper, path, tableType);
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file.bin"));
        Assert.Equal(data, await ReadFile(testCommandHelper, path, tableType, "file2.bin"));
    }

    [Theory]
    [InlineData(2880, "FAT12")]
    [InlineData(81920, "FAT16")]
    public async Task When_ChangingVolumeNameOfFat12AndFat16_Then_NameIsChanged(int sectors, string fileSystem)
    {
        // arrange - disk with partition formatted with FAT12 or FAT16
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        testCommandHelper.AddTestMedia(path, 60.MB());
        var data = CreateFileData(5000, 1);
        using (var media = (await testCommandHelper.GetWritableFileMedia(path)).Value)
        {
            var disk = await MediaHelper.ResolveVirtualDisk(media);
            var partitionTable = BiosPartitionTable.Initialize(disk);
            partitionTable.CreatePrimaryBySector(StartSector, StartSector + sectors - 1, BiosPartitionTypes.Fat16,
                false);
            using var partitionStream = partitionTable.Partitions[0].Open();
            using var formatted = fileSystem == "FAT12"
                ? FatFileSystem.FormatFloppy(partitionStream, FloppyDiskType.HighDensity, "TEST")
                : FatFileSystem.FormatPartition(partitionStream, "TEST",
                    Geometry.FromCapacity(sectors * SectorSize), (int)StartSector, sectors, 1);
            using var fileStream = formatted.OpenFile("file.bin", FileMode.Create);
            fileStream.Write(data);
        }

        Assert.Equal(fileSystem, (await ReadPart(testCommandHelper, path, tableType)).FileSystem);

        // act - change volume name
        var result = await ChangeLabel(testCommandHelper, path, tableType, "NEW NAME");

        // assert - volume name is changed in root directory and boot sector and file is kept
        Assert.True(result.IsSuccess, result.Error?.Message);
        await AssertVolumeName(testCommandHelper, path, tableType, "NEW NAME");
        var bootSector = await ReadBytes(testCommandHelper, path, StartSector * SectorSize, SectorSize);
        Assert.Equal("NEW NAME   ", Encoding.ASCII.GetString(bootSector, 0x2b, 11));
        using var readableMedia = (await testCommandHelper.GetReadableFileMedia(path)).Value;
        var readableDisk = await MediaHelper.ResolveVirtualDisk(readableMedia);
        using var stream = new BiosPartitionTable(readableDisk).Partitions[0].Open();
        using var fatFileSystem = new FatFileSystem(stream);
        Assert.Equal(data, fatFileSystem.ReadAllBytes("file.bin"));
    }

    [Theory]
    [InlineData("TWELVE CHARS", "longer than 11 characters")]
    [InlineData("A.B", "can't contain any of")]
    [InlineData("BLÅ", "ASCII")]
    [InlineData(" A", "start with a space")]
    [InlineData("A\tB", "control characters")]
    public async Task When_VolumeNameIsInvalid_Then_ErrorIsReturnedAndDiskIsNotChanged(string name, string error)
    {
        // arrange - disk with FAT32 partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, PartitionTableType.MasterBootRecord);

        // act & assert - changing volume name fails
        await AssertChangeLabelFails(testCommandHelper, path, PartitionTableType.MasterBootRecord, name, error);
    }

    [Fact]
    public async Task When_PartitionIsInvalid_Then_ErrorIsReturned()
    {
        // arrange - disk with partition, which isn't formatted
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        testCommandHelper.AddTestMedia(path, 10.MB());
        using (var media = (await testCommandHelper.GetWritableFileMedia(path)).Value)
        {
            var disk = await MediaHelper.ResolveVirtualDisk(media);
            BiosPartitionTable.Initialize(disk).CreatePrimaryBySector(StartSector, StartSector + 4095,
                BiosPartitionTypes.Fat16, false);
        }

        // act & assert - changing volume name fails
        await AssertChangeLabelFails(testCommandHelper, path, tableType, "NEW", "doesn't contain a FAT12/16/32");
        await AssertChangeLabelFails(testCommandHelper, path, tableType, "NEW", "Invalid partition number", 2);
    }
}

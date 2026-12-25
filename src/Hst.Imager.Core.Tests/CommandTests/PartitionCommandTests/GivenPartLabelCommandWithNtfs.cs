using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Xunit;
using static Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests.PartLabelTestHelper;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartLabelCommandWithNtfs : NtfsPartitionTestBase
{
    private const long StartSector = 2048;

    private static Task CreateDisk(TestCommandHelper testCommandHelper, string path, PartitionTableType tableType) =>
        CreateDisk(testCommandHelper, path, 60.MB(), tableType, (StartSector, 40.MB() / SectorSize));

    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ChangingVolumeName_Then_NameIsChangedAndFilesAreKept(PartitionTableType tableType)
    {
        // arrange - disk with NTFS partition and files
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, tableType);
        var files = new Dictionary<string, byte[]>
        {
            ["file1.bin"] = CreateFileData(100, 1),
            ["file2.bin"] = CreateFileData(500000, 2)
        };
        await WriteFiles(testCommandHelper, path, tableType, files);

        // act & assert - change, remove and add volume name with max length
        foreach (var name in new[] { "Ny æøå navn", "A", string.Empty, new string('x', 32) })
        {
            var result = await ChangeLabel(testCommandHelper, path, tableType, name);
            Assert.True(result.IsSuccess, result.Error?.Message);
            await AssertVolumeName(testCommandHelper, path, tableType, name);
            await AssertFileSystem(testCommandHelper, path, tableType, files);
        }
    }

    [Fact]
    public async Task When_VolumeDoesNotHaveVolumeNameAttribute_Then_AttributeIsAdded()
    {
        // arrange - disk with NTFS partition, where volume record only has attributes after volume name removed
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, tableType);
        var record = await ReadRecord(testCommandHelper, path, tableType, 3);
        var attribute = record.GetAttribute(0x60);
        var bytes = (byte[])record.Bytes.Clone();
        var end = attribute.Offset + attribute.Length;
        Array.Copy(bytes, end, bytes, attribute.Offset, bytes.Length - end);
        BitConverter.GetBytes(record.BytesInUse - attribute.Length).CopyTo(bytes, 0x18);
        var parsed = ParseRecord(3, bytes);
        Assert.Null(parsed.GetAttribute(0x60));

        // act - set volume name in record
        var result = parsed.SetResidentValue(0x60, Encoding.Unicode.GetBytes("Added"));

        // assert - attribute is added before volume information
        Assert.True(result.IsSuccess, result.Error?.Message);
        var added = parsed.GetAttribute(0x60);
        Assert.Equal("Added", Encoding.Unicode.GetString(parsed.GetResidentValue(added)));
        Assert.True(added.Offset < parsed.GetAttribute(0x70).Offset);
        Assert.Equal(record.GetResidentValue(record.GetAttribute(0x70)).ToArray(),
            parsed.GetResidentValue(parsed.GetAttribute(0x70)).ToArray());
    }

    /// <summary>
    /// Parse record with update sequence array prepared like a record read from disk.
    /// </summary>
    private static FileSystems.Ntfs.NtfsFileRecord ParseRecord(long number, byte[] bytes)
    {
        var result = FileSystems.Ntfs.NtfsFileRecord.Parse(number, FileSystems.Ntfs.NtfsFixup.Prepare(bytes));
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    [Fact]
    public async Task When_WindowsIsHibernated_Then_ErrorIsReturnedAndDiskIsNotChanged()
    {
        // arrange - disk with NTFS partition and active hibernation file
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, tableType);
        var hibernationFile = new byte[100000];
        Encoding.ASCII.GetBytes("HIBR").CopyTo(hibernationFile, 0);
        await WriteFiles(testCommandHelper, path, tableType,
            new Dictionary<string, byte[]> { ["hiberfil.sys"] = hibernationFile });

        // act & assert - changing volume name fails
        await AssertChangeLabelFails(testCommandHelper, path, tableType, "New", "hibernated");
    }

    [Fact]
    public async Task When_VolumeNameIsTooLong_Then_ErrorIsReturnedAndDiskIsNotChanged()
    {
        // arrange - disk with NTFS partition
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, tableType);

        // act & assert - changing volume name fails
        await AssertChangeLabelFails(testCommandHelper, path, tableType, new string('x', 33),
            "longer than 32 characters");
    }
}

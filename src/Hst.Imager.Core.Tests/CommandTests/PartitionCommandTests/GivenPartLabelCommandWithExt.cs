using System;
using System.Buffers.Binary;
using System.Threading.Tasks;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Xunit;
using static Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests.PartLabelTestHelper;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartLabelCommandWithExt : ExtPartitionTestBase
{
    private const PartitionTableType TableType = PartitionTableType.MasterBootRecord;

    [Theory]
    [MemberData(nameof(Images))]
    public async Task When_ChangingVolumeName_Then_NameIsChangedAndFilesAreKept(string imageName)
    {
        // arrange - disk with ext partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var image = ReadImage(imageName);
        await CreateDisk(testCommandHelper, path, image.Length + 10.MB(), TableType, image);
        var files = await ReadFiles(testCommandHelper, path, TableType);

        // act & assert - change volume name to max 16 bytes, remove and add volume name
        foreach (var name in new[] { "Ny æøå navn 1", string.Empty, "Added" })
        {
            var result = await ChangeLabel(testCommandHelper, path, TableType, name);
            Assert.True(result.IsSuccess, result.Error?.Message);
            await AssertVolumeName(testCommandHelper, path, TableType, name);
            await CheckFileSystem(testCommandHelper, path, TableType);
        }

        Assert.Equal(files, await ReadFiles(testCommandHelper, path, TableType));
    }

    [Fact]
    public async Task When_VolumeNameCanNotBeChanged_Then_ErrorIsReturnedAndDiskIsNotChanged()
    {
        // arrange - disk with ext4 partition
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        var image = ReadImage("resize-ext4.img");
        await CreateDisk(testCommandHelper, path, image.Length + 10.MB(), TableType, image);

        // act & assert - volume name with more than 16 bytes fails
        await AssertChangeLabelFails(testCommandHelper, path, TableType, "Ny æøå navn 1234", "longer than 16 bytes");

        // act & assert - file system with journal needing recovery fails
        await UpdateSuperBlock(testCommandHelper, path, TableType, x =>
            BinaryPrimitives.WriteUInt32LittleEndian(x.AsSpan(0x60),
                BinaryPrimitives.ReadUInt32LittleEndian(x.AsSpan(0x60)) | 0x4));
        await AssertChangeLabelFails(testCommandHelper, path, TableType, "New", "journal needs recovery");
    }
}

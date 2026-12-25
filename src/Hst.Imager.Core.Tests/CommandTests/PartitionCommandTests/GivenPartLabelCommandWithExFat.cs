using System;
using System.Threading.Tasks;
using Hst.Core.Extensions;
using Hst.Imager.Core.Commands;
using Xunit;
using static Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests.PartLabelTestHelper;

namespace Hst.Imager.Core.Tests.CommandTests.PartitionCommandTests;

public class GivenPartLabelCommandWithExFat : ExFatPartitionTestBase
{
    [Theory]
    [InlineData(PartitionTableType.MasterBootRecord)]
    [InlineData(PartitionTableType.GuidPartitionTable)]
    public async Task When_ChangingVolumeName_Then_NameIsChangedAndFilesAreKept(PartitionTableType tableType)
    {
        // arrange - disk with exFAT partition and files
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 60.MB(), tableType, 4096, (2048, 40.MB() / SectorSize));
        var files = await WriteFiles(testCommandHelper, path, tableType);

        // act & assert - change, remove and add volume name
        foreach (var name in new[] { "Ny æøå navn", "A", string.Empty, "Added" })
        {
            var result = await ChangeLabel(testCommandHelper, path, tableType, name);
            Assert.True(result.IsSuccess, result.Error?.Message);
            await AssertVolumeName(testCommandHelper, path, tableType, name);
            await AssertFiles(testCommandHelper, path, tableType, files);
        }
    }

    [Fact]
    public async Task When_VolumeNameIsTooLong_Then_ErrorIsReturnedAndDiskIsNotChanged()
    {
        // arrange - disk with exFAT partition
        const PartitionTableType tableType = PartitionTableType.MasterBootRecord;
        var path = $"{Guid.NewGuid()}.img";
        using var testCommandHelper = new TestCommandHelper();
        await CreateDisk(testCommandHelper, path, 20.MB(), tableType, 4096, (2048, 10.MB() / SectorSize));

        // act & assert - changing volume name fails
        await AssertChangeLabelFails(testCommandHelper, path, tableType, "Twelve chars", "longer than 11 characters");
    }
}

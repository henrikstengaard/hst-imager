using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Amiga.DataTypes.UaeMetafiles;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.FsCommands;
using Hst.Imager.Core.Commands.GptCommands;
using Hst.Imager.Core.Models;
using Hst.Imager.Core.UaeMetadatas;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.FsCommandTests;

public class GivenFsDateCommand : FsEntryCommandTestBase
{
    private const string Date = "1993-04-05 06:07:08";
    private static readonly DateTime ExpectedDate = new(1993, 4, 5, 6, 7, 8);

    private static void AssertDate(DateTime expected, DateTime? actual) =>
        Assert.True(actual.HasValue && Math.Abs((actual.Value - expected).TotalSeconds) <= 2,
            $"Expected {expected}, actual {actual}");

    private static void AssertNotDate(DateTime notExpected, DateTime? actual) =>
        Assert.False(actual.HasValue && Math.Abs((actual.Value - notExpected).TotalSeconds) <= 2);

    private static async Task Execute(TestCommandHelper testCommandHelper, string path, bool recursive = false)
    {
        var result = await new FsDateCommand(testCommandHelper, [], path, Date, recursive)
            .Execute(CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("DOS7")]
    [InlineData("SFS0")]
    [InlineData(Adf)]
    public async Task When_SettingDateOfFileAndDirectory_Then_OnlyTheirDatesAreChanged(string dosType)
    {
        // arrange - amiga media with file having comment and script protection bit
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, "dir1/", "dir1/file1.txt", "dir1/file2.txt",
            "dir2/");
        var filePath = Path.Combine(rootPath, "dir1", "file1.txt");
        Assert.True((await new FsAttribCommand(testCommandHelper, [], filePath, ["+s"], false)
            .Execute(CancellationToken.None)).IsSuccess);
        Assert.True((await new FsCommentCommand(testCommandHelper, [], filePath, "comment", false)
            .Execute(CancellationToken.None)).IsSuccess);
        var protectionBits = GetProtectionBits(await GetEntry(testCommandHelper, filePath));

        // act - set date of file and directory
        await Execute(testCommandHelper, filePath);
        await Execute(testCommandHelper, Path.Combine(rootPath, "dir2"));

        // assert - dates are changed, comment and protection bits are not
        var entry = await GetEntry(testCommandHelper, filePath);
        AssertDate(ExpectedDate, entry.Date);
        Assert.Equal("comment", GetComment(entry));
        Assert.Equal(protectionBits, GetProtectionBits(entry));
        Assert.Equal(3, entry.Size);
        AssertDate(ExpectedDate, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir2"))).Date);

        // assert - dates of other entries are not changed
        AssertNotDate(ExpectedDate, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir1"))).Date);
        AssertNotDate(ExpectedDate,
            (await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir1", "file2.txt"))).Date);
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    public async Task When_SettingDateWithWildcard_Then_MatchingEntriesAreChanged(string dosType)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, "file1.txt", "file2.txt", "file3.bin");

        // act - set date of .txt files
        await Execute(testCommandHelper, Path.Combine(rootPath, "*.txt"));

        // assert - only dates of .txt files are changed
        AssertDate(ExpectedDate, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "file1.txt"))).Date);
        AssertDate(ExpectedDate, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "file2.txt"))).Date);
        AssertNotDate(ExpectedDate, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "file3.bin"))).Date);
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("SFS0")]
    public async Task When_SettingDateRecursively_Then_DirectoryAndAllEntriesInItAreChanged(string dosType)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, "dir1/", "dir1/dir2/",
            "dir1/dir2/file1.txt", "file2.txt");

        // act - set date recursively
        await Execute(testCommandHelper, Path.Combine(rootPath, "dir1"), true);

        // assert - directory and entries in it are changed
        foreach (var path in new[] { "dir1", "dir1/dir2", "dir1/dir2/file1.txt" })
        {
            AssertDate(ExpectedDate,
                (await GetEntry(testCommandHelper, Path.Combine([rootPath, ..path.Split('/')]))).Date);
        }
        AssertNotDate(ExpectedDate, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "file2.txt"))).Date);
    }

    [Fact]
    public async Task When_SettingDateInFat_Then_LastWriteTimeIsChanged()
    {
        // arrange - mbr disk with fat formatted partition
        using var testCommandHelper = new TestCommandHelper();
        var diskPath = $"{Guid.NewGuid()}.vhd";
        testCommandHelper.AddTestMedia(diskPath, 0);
        await TestHelper.CreateMbrFatFormattedDisk(testCommandHelper, diskPath);

        await AssertDateIsSet(testCommandHelper, Path.Combine(diskPath, "mbr", "1"));
    }

    [Theory]
    [InlineData("fat32")]
    [InlineData("exfat")]
    [InlineData("ntfs")]
    public async Task When_SettingDateInGptPartition_Then_LastWriteTimeIsChanged(string fileSystem)
    {
        // arrange - gpt disk formatted with file system
        using var testCommandHelper = new TestCommandHelper();
        var diskPath = $"{Guid.NewGuid()}.vhd";
        testCommandHelper.AddTestMedia(diskPath, 0);
        await TestHelper.CreateGptDisk(testCommandHelper, diskPath, 100 * 1024 * 1024);
        var addResult = await new GptPartAddCommand(new NullLogger<GptPartAddCommand>(), testCommandHelper, [],
            diskPath, fileSystem, "TEST", new Size(0, Unit.Bytes), null, null).Execute(CancellationToken.None);
        Assert.True(addResult.IsSuccess, addResult.Error?.Message);
        var formatResult = await new GptPartFormatCommand(new NullLogger<GptPartFormatCommand>(), testCommandHelper,
            [], diskPath, 1, Enum.Parse<GptPartType>(fileSystem, true), "TEST").Execute(CancellationToken.None);
        Assert.True(formatResult.IsSuccess, formatResult.Error?.Message);

        await AssertDateIsSet(testCommandHelper, Path.Combine(diskPath, "gpt", "1"));
    }

    private static async Task AssertDateIsSet(TestCommandHelper testCommandHelper, string rootPath)
    {
        // arrange - directory and file
        await CreateEntries(testCommandHelper, rootPath, ["dir1/", "dir1/file1.txt"]);

        // act - set date recursively
        await Execute(testCommandHelper, Path.Combine(rootPath, "dir1"), true);

        // assert - dates are changed
        AssertDate(ExpectedDate, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir1"))).Date);
        AssertDate(ExpectedDate,
            (await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir1", "file1.txt"))).Date);
    }

    [Theory]
    [InlineData(UaeMetadata.UaeFsDb)]
    [InlineData(UaeMetadata.UaeMetafile)]
    public async Task When_SettingDateInLocalDirectoryWithUaeMetadata_Then_DateIsChangedAndMetadataIsKept(
        UaeMetadata uaeMetadata)
    {
        // arrange - local directory with uae metadata for file1.txt
        using var testCommandHelper = new TestCommandHelper();
        var dirPath = Guid.NewGuid().ToString();
        var filePath = Path.Combine(dirPath, "dir1", "file1.txt");

        try
        {
            await LocalTestHelper.CreateDirectoriesAndFiles(dirPath);
            Assert.True((await new FsAttribCommand(testCommandHelper, [], filePath, ["+s"], false,
                uaeMetadata: uaeMetadata).Execute(CancellationToken.None)).IsSuccess);
            Assert.True((await new FsCommentCommand(testCommandHelper, [], filePath, "comment", false, uaeMetadata)
                .Execute(CancellationToken.None)).IsSuccess);
            var protectionBits = GetProtectionBits(await GetEntry(testCommandHelper, filePath, uaeMetadata));

            // act - set date recursively
            await Execute(testCommandHelper, Path.Combine(dirPath, "dir1"), true);

            // assert - local dates are changed
            AssertDate(ExpectedDate, File.GetLastWriteTime(filePath));
            AssertDate(ExpectedDate, Directory.GetLastWriteTime(Path.Combine(dirPath, "dir1")));

            // assert - uae metadata has date, comment and protection bits
            var entry = await GetEntry(testCommandHelper, filePath, uaeMetadata);
            AssertDate(ExpectedDate, entry.Date);
            Assert.Equal("comment", GetComment(entry));
            Assert.Equal(protectionBits, GetProtectionBits(entry));

            if (uaeMetadata == UaeMetadata.UaeMetafile)
            {
                AssertDate(ExpectedDate, UaeMetafileReader.Read(
                    await File.ReadAllBytesAsync($"{filePath}.uaem")).Date);
            }
        }
        finally
        {
            TestHelper.DeletePaths(dirPath);
        }
    }

    [Fact]
    public async Task When_SettingDateInLocalDirectoryWithoutUaeMetadata_Then_UaeMetadataIsNotCreated()
    {
        // arrange - local directory
        using var testCommandHelper = new TestCommandHelper();
        var dirPath = Guid.NewGuid().ToString();

        try
        {
            await LocalTestHelper.CreateDirectoriesAndFiles(dirPath);

            // act - set date of file
            await Execute(testCommandHelper, Path.Combine(dirPath, "dir1", "file1.txt"));

            // assert - only file exists and has date
            AssertDate(ExpectedDate, File.GetLastWriteTime(Assert.Single(
                Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories))));
        }
        finally
        {
            TestHelper.DeletePaths(dirPath);
        }
    }

    [Theory]
    [InlineData("1993-04-05", "1993-04-05T00:00:00")]
    [InlineData("1993-04-05 06:07", "1993-04-05T06:07:00")]
    [InlineData("1993-04-05 06:07:08", "1993-04-05T06:07:08")]
    [InlineData("1993-04-05T06:07", "1993-04-05T06:07:00")]
    [InlineData("1993-04-05T06:07:08", "1993-04-05T06:07:08")]
    public void When_ParsingValidDate_Then_DateIsReturned(string date, string expected)
    {
        // act - parse date
        var result = FsDateCommand.ParseDate(date);

        // assert - date is equal
        Assert.True(result.IsSuccess);
        Assert.Equal(DateTime.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), result.Value);
    }

    [Fact]
    public void When_ParsingNow_Then_CurrentDateIsReturned()
    {
        // act - parse now
        var result = FsDateCommand.ParseDate("now");

        // assert - date is current date
        Assert.True(result.IsSuccess);
        Assert.InRange((DateTime.Now - result.Value).TotalSeconds, 0, 10);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("05/04/1993")]
    [InlineData("1993-02-30")]
    [InlineData("1993-04-05 25:00")]
    [InlineData("1977-12-31")]
    public async Task When_SettingInvalidDate_Then_ErrorIsReturnedAndDateIsUnchanged(string date)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, Adf, "file1.txt");
        var filePath = Path.Combine(rootPath, "file1.txt");
        var dateBefore = (await GetEntry(testCommandHelper, filePath)).Date;

        // act - set invalid date
        var result = await new FsDateCommand(testCommandHelper, [], filePath, date, false)
            .Execute(CancellationToken.None);

        // assert - error is returned and date is unchanged
        Assert.True(result.IsFaulted);
        Assert.Equal(dateBefore, (await GetEntry(testCommandHelper, filePath)).Date);
    }

    [Fact]
    public async Task When_SettingDateOfPathNotFound_Then_ErrorIsReturned()
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, Adf, "file1.txt");

        // act - set date of file, which doesn't exist
        var result = await new FsDateCommand(testCommandHelper, [], Path.Combine(rootPath, "file2.txt"), Date, false)
            .Execute(CancellationToken.None);

        // assert - path not found error
        Assert.True(result.IsFaulted);
        Assert.IsType<PathNotFoundError>(result.Error);
    }

    [Fact]
    public async Task When_SettingDateInArchive_Then_ErrorIsReturned()
    {
        // arrange - zip archive
        using var testCommandHelper = new TestCommandHelper();
        var zipPath = $"{Guid.NewGuid()}.zip";

        try
        {
            await CreateZip(zipPath);

            // act - set date of file in archive
            var result = await new FsDateCommand(testCommandHelper, [], Path.Combine(zipPath, "file1.txt"), Date,
                false).Execute(CancellationToken.None);

            // assert - error is returned
            Assert.True(result.IsFaulted);
        }
        finally
        {
            TestHelper.DeletePaths(zipPath);
        }
    }
}

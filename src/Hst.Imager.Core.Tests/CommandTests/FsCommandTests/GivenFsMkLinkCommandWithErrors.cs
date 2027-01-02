using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.FsCommands;
using Hst.Imager.Core.Models.FileSystems;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.FsCommandTests;

public class GivenFsMkLinkCommandWithErrors : FsEntryCommandTestBase
{
    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("SFS0")]
    [InlineData(Adf)]
    public async Task When_TargetDoesNotExist_Then_ErrorIsReturnedAndLinkIsNotCreated(string dosType)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, "dir1/", "dir1/file1.txt");

        // act - create link to file, which doesn't exist
        var result = await new FsMkLinkCommand(testCommandHelper, [], Path.Combine(rootPath, "link"),
            "dir1/file2.txt").Execute(CancellationToken.None);

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains("can't be created", result.Error.Message);

        // assert - existing file is unchanged and the same link can be created to it
        Assert.Equal(3, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir1", "file1.txt"))).Size);
        result = await new FsMkLinkCommand(testCommandHelper, [], Path.Combine(rootPath, "link"),
            "dir1/file1.txt").Execute(CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Message);
        await GetEntry(testCommandHelper, Path.Combine(rootPath, "link"));
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("SFS0")]
    public async Task When_LinkPathExists_Then_ErrorIsReturnedAndEntryIsUnchanged(string dosType)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, "file1.txt", "file2.txt");

        // act - create link with name of existing file
        var result = await new FsMkLinkCommand(testCommandHelper, [], Path.Combine(rootPath, "file2.txt"),
            "file1.txt").Execute(CancellationToken.None);

        // assert - path exists error and file is unchanged
        Assert.True(result.IsFaulted);
        Assert.IsType<PathExistsError>(result.Error);
        Assert.Equal(EntryType.File, (await GetEntry(testCommandHelper, Path.Combine(rootPath, "file2.txt"))).Type);
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("SFS0")]
    public async Task When_CreatingLinkInSubDirectoryToAbsolutePath_Then_LinkIsCreated(string dosType)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, "dir1/", "dir2/", "dir2/file1.txt");

        // act - create link in dir1 to file in dir2
        var result = await new FsMkLinkCommand(testCommandHelper, [], Path.Combine(rootPath, "dir1", "link"),
            "/dir2/file1.txt").Execute(CancellationToken.None);

        // assert - link is created in dir1. smart file system creates a soft link, which is listed as a file
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(dosType == "SFS0" ? EntryType.File : EntryType.LinkFile,
            (await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir1", "link"))).Type);
    }
}

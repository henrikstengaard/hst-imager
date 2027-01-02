using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Core;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.FsCommands;
using Hst.Imager.Core.UaeMetadatas;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.FsCommandTests;

public class GivenFsCommentCommand : FsEntryCommandTestBase
{
    private static Task<Result> Execute(TestCommandHelper testCommandHelper, string path, string comment,
        bool recursive = false, UaeMetadata uaeMetadata = UaeMetadata.Auto) =>
        new FsCommentCommand(testCommandHelper, [], path, comment, recursive, uaeMetadata)
            .Execute(CancellationToken.None);

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("DOS5")]
    [InlineData("SFS0")]
    [InlineData(Adf)]
    public async Task When_SettingAndRemovingComment_Then_OnlyCommentIsChanged(string dosType)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, "dir1/", "dir1/file1.txt",
            "dir1/file2.txt");
        var filePath = Path.Combine(rootPath, "dir1", "file1.txt");
        var entryBefore = await GetEntry(testCommandHelper, filePath);

        // act - set comment with max length
        var comment = new string('\u00e5', FsCommentCommand.MaxCommentLength);
        var result = await Execute(testCommandHelper, filePath, comment);
        Assert.True(result.IsSuccess, result.Error?.Message);

        // assert - only comment of file is changed
        var entry = await GetEntry(testCommandHelper, filePath);
        Assert.Equal(comment, GetComment(entry));
        Assert.Equal(entryBefore.Date, entry.Date);
        Assert.Equal(entryBefore.Size, entry.Size);
        Assert.Equal(GetProtectionBits(entryBefore), GetProtectionBits(entry));
        Assert.Empty(GetComment(await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir1", "file2.txt"))));
        Assert.Empty(GetComment(await GetEntry(testCommandHelper, Path.Combine(rootPath, "dir1"))));

        // act - remove comment
        result = await Execute(testCommandHelper, filePath, string.Empty);
        Assert.True(result.IsSuccess, result.Error?.Message);

        // assert - comment is removed
        Assert.Empty(GetComment(await GetEntry(testCommandHelper, filePath)));
    }

    [Theory]
    [InlineData("PFS3")]
    [InlineData("DOS3")]
    [InlineData("SFS0")]
    public async Task When_SettingCommentRecursively_Then_DirectoryAndAllEntriesInItAreChanged(string dosType)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, "dir1/", "dir1/dir2/",
            "dir1/dir2/file1.txt", "file2.txt");

        // act - set comment recursively
        var result = await Execute(testCommandHelper, Path.Combine(rootPath, "dir1"), "comment", true);

        // assert - directory and entries in it are changed
        Assert.True(result.IsSuccess, result.Error?.Message);
        foreach (var path in new[] { "dir1", "dir1/dir2", "dir1/dir2/file1.txt" })
        {
            Assert.Equal("comment",
                GetComment(await GetEntry(testCommandHelper, Path.Combine([rootPath, ..path.Split('/')]))));
        }
        Assert.Empty(GetComment(await GetEntry(testCommandHelper, Path.Combine(rootPath, "file2.txt"))));
    }

    [Theory]
    [InlineData("PFS3", 30)]
    [InlineData("DOS7", 30)]
    [InlineData("DOS7", 60)]
    [InlineData("DOS7", 107)]
    public async Task When_SettingMaxLengthCommentForLongName_Then_CommentIsSetAndNameIsKept(string dosType,
        int nameLength)
    {
        // arrange - amiga media with long file name
        using var testCommandHelper = new TestCommandHelper();
        var name = new string('n', nameLength);
        var rootPath = await CreateAmigaMedia(testCommandHelper, dosType, name);
        var comment = new string('c', FsCommentCommand.MaxCommentLength);

        // act - set comment
        var result = await Execute(testCommandHelper, Path.Combine(rootPath, name), comment);

        // assert - comment is set and name is unchanged
        Assert.True(result.IsSuccess, result.Error?.Message);
        var entry = await GetEntry(testCommandHelper, Path.Combine(rootPath, name));
        Assert.Equal(name, entry.Name);
        Assert.Equal(comment, GetComment(entry));
    }

    [Theory]
    [InlineData(5, 0, 79, true)]
    [InlineData(5, 79, 5, true)]
    [InlineData(5, 79, 0, false)]
    [InlineData(60, 79, 70, true)]
    [InlineData(60, 20, 79, true)]
    [InlineData(60, 20, 50, true)]
    [InlineData(60, 0, 50, true)]
    [InlineData(60, 0, 51, false)]
    [InlineData(60, 0, 52, false)]
    [InlineData(60, 0, 53, true)]
    [InlineData(60, 79, 5, false)]
    [InlineData(60, 79, 0, false)]
    [InlineData(107, 0, 3, true)]
    [InlineData(107, 0, 4, false)]
    [InlineData(107, 0, 6, true)]
    public async Task When_ChangingCommentInLongNameFileSystem_Then_CommentIsSetOrErrorIsReturned(int nameLength,
        int currentLength, int length, bool expectedSuccess)
    {
        // arrange - dos7 media with file having current comment
        using var testCommandHelper = new TestCommandHelper();
        var name = new string('n', nameLength);
        var rootPath = await CreateAmigaMedia(testCommandHelper, "DOS7", name);
        var filePath = Path.Combine(rootPath, name);
        var currentComment = new string('a', currentLength);
        var result = await Execute(testCommandHelper, filePath, currentComment);
        Assert.True(result.IsSuccess, result.Error?.Message);

        // act - change comment
        var comment = new string('b', length);
        result = await Execute(testCommandHelper, filePath, comment);

        // assert - comment is changed or error is returned and comment is unchanged
        Assert.Equal(expectedSuccess, result.IsSuccess);
        var entry = await GetEntry(testCommandHelper, filePath);
        Assert.Equal(name, entry.Name);
        Assert.Equal(expectedSuccess ? comment : currentComment, GetComment(entry));
    }

    [Theory]
    [InlineData(UaeMetadata.Auto, "_UAEFSDB.___")]
    [InlineData(UaeMetadata.UaeFsDb, "_UAEFSDB.___")]
    [InlineData(UaeMetadata.UaeMetafile, "file1.txt.uaem")]
    public async Task When_SettingCommentInLocalDirectory_Then_CommentIsWrittenToUaeMetadata(UaeMetadata uaeMetadata,
        string uaeMetadataFileName)
    {
        // arrange - local directory
        using var testCommandHelper = new TestCommandHelper();
        var dirPath = Guid.NewGuid().ToString();
        var filePath = Path.Combine(dirPath, "dir1", "file1.txt");

        try
        {
            await LocalTestHelper.CreateDirectoriesAndFiles(dirPath);

            // act - remove comment, which doesn't exist
            var result = await Execute(testCommandHelper, filePath, string.Empty, uaeMetadata: uaeMetadata);

            // assert - uae metadata is not created
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.False(File.Exists(Path.Combine(dirPath, "dir1", uaeMetadataFileName)));

            // act - set comment
            result = await Execute(testCommandHelper, filePath, "comment", uaeMetadata: uaeMetadata);

            // assert - comment is written to uae metadata
            Assert.True(result.IsSuccess, result.Error?.Message);
            Assert.True(File.Exists(Path.Combine(dirPath, "dir1", uaeMetadataFileName)));
            Assert.Equal("comment", GetComment(await GetEntry(testCommandHelper, filePath, UaeMetadata.Auto)));

            // arrange - set script protection bit
            Assert.True((await new FsAttribCommand(testCommandHelper, [], filePath, ["+s"], false,
                uaeMetadata: uaeMetadata).Execute(CancellationToken.None)).IsSuccess);
            var protectionBits = GetProtectionBits(await GetEntry(testCommandHelper, filePath, UaeMetadata.Auto));

            // act - remove comment
            result = await Execute(testCommandHelper, filePath, string.Empty, uaeMetadata: uaeMetadata);

            // assert - comment is removed and protection bits are kept
            Assert.True(result.IsSuccess, result.Error?.Message);
            var entry = await GetEntry(testCommandHelper, filePath, UaeMetadata.Auto);
            Assert.Empty(GetComment(entry));
            Assert.Equal(protectionBits, GetProtectionBits(entry));
        }
        finally
        {
            TestHelper.DeletePaths(dirPath);
        }
    }

    [Fact]
    public async Task When_SettingCommentInLocalDirectoryWithoutUsingUaeMetadata_Then_ErrorIsReturned()
    {
        // arrange - local directory
        using var testCommandHelper = new TestCommandHelper();
        var dirPath = Guid.NewGuid().ToString();

        try
        {
            await LocalTestHelper.CreateDirectoriesAndFiles(dirPath);

            // act - set comment without uae metadata
            var result = await Execute(testCommandHelper, Path.Combine(dirPath, "dir1", "file1.txt"), "comment",
                uaeMetadata: UaeMetadata.None);

            // assert - error is returned
            Assert.True(result.IsFaulted);
            Assert.Contains("UAE metadata is required", result.Error.Message);
        }
        finally
        {
            TestHelper.DeletePaths(dirPath);
        }
    }

    [Fact]
    public async Task When_SettingCommentInFat_Then_ErrorIsReturned()
    {
        // arrange - mbr disk with fat formatted partition
        using var testCommandHelper = new TestCommandHelper();
        var diskPath = $"{Guid.NewGuid()}.vhd";
        testCommandHelper.AddTestMedia(diskPath, 0);
        await TestHelper.CreateMbrFatFormattedDisk(testCommandHelper, diskPath);
        await MbrTestHelper.CreateDirectoriesAndFiles(testCommandHelper, diskPath);

        // act - set comment
        var result = await Execute(testCommandHelper, Path.Combine(diskPath, "mbr", "1", "dir1", "file1.txt"),
            "comment");

        // assert - error is returned
        Assert.True(result.IsFaulted);
        Assert.Contains("not supported", result.Error.Message);
    }

    [Theory]
    [InlineData(80, 'c')]
    [InlineData(1, '\u20ac')]
    [InlineData(1, '\n')]
    public async Task When_SettingInvalidComment_Then_ErrorIsReturnedAndCommentIsUnchanged(int length, char character)
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, Adf, "file1.txt");
        var filePath = Path.Combine(rootPath, "file1.txt");

        // act - set invalid comment
        var result = await Execute(testCommandHelper, filePath, new string(character, length));

        // assert - error is returned and comment is unchanged
        Assert.True(result.IsFaulted);
        Assert.Empty(GetComment(await GetEntry(testCommandHelper, filePath)));
    }

    [Fact]
    public async Task When_SettingCommentOfPathNotFound_Then_ErrorIsReturned()
    {
        // arrange - amiga media
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateAmigaMedia(testCommandHelper, Adf, "file1.txt");

        // act - set comment of file, which doesn't exist
        var result = await Execute(testCommandHelper, Path.Combine(rootPath, "file2.txt"), "comment");

        // assert - path not found error
        Assert.True(result.IsFaulted);
        Assert.IsType<PathNotFoundError>(result.Error);
    }

    [Fact]
    public async Task When_SettingCommentInArchive_Then_ErrorIsReturned()
    {
        // arrange - zip archive
        using var testCommandHelper = new TestCommandHelper();
        var zipPath = $"{Guid.NewGuid()}.zip";

        try
        {
            await CreateZip(zipPath);

            // act - set comment of file in archive
            var result = await Execute(testCommandHelper, Path.Combine(zipPath, "file1.txt"), "comment");

            // assert - error is returned
            Assert.True(result.IsFaulted);
        }
        finally
        {
            TestHelper.DeletePaths(zipPath);
        }
    }
}

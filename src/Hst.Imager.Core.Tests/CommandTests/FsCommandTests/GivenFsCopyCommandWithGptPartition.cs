using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands.FsCommands;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests.FsCommandTests;

public class GivenFsCopyCommandWithGptPartition : FsEntryCommandTestBase
{
    [Theory]
    [InlineData("fat32")]
    [InlineData("exfat")]
    [InlineData("ntfs")]
    public async Task When_CopyingSubDirectories_Then_EntriesAreCreatedInTheirDirectories(string fileSystem)
    {
        // arrange - local directory with file in subdirectories and gpt disk formatted with file system
        var srcPath = Guid.NewGuid().ToString();
        using var testCommandHelper = new TestCommandHelper();
        var rootPath = await CreateGptMedia(testCommandHelper, fileSystem);

        try
        {
            Directory.CreateDirectory(Path.Combine(srcPath, "dir1", "dir2"));
            await File.WriteAllBytesAsync(Path.Combine(srcPath, "dir1", "dir2", "file1.txt"), [1, 2, 3]);

            // act - copy recursively
            var result = await new FsCopyCommand(new NullLogger<FsCopyCommand>(), testCommandHelper, [], srcPath,
                rootPath, true, false, true).Execute(CancellationToken.None);
            Assert.True(result.IsSuccess, result.Error?.Message);

            // assert - each directory only has its own entry
            Assert.Equal(["dir1"], await ListEntryNames(testCommandHelper, rootPath));
            Assert.Equal(["dir2"], await ListEntryNames(testCommandHelper, Path.Combine(rootPath, "dir1")));
            Assert.Equal(["file1.txt"],
                await ListEntryNames(testCommandHelper, Path.Combine(rootPath, "dir1", "dir2")));
        }
        finally
        {
            TestHelper.DeletePaths(srcPath);
        }
    }
}

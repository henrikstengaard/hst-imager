using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.FsCommands;
using Hst.Imager.Core.Models;
using Hst.Imager.Core.UaeMetadatas;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests;

public class GivenFsCopyCommandWithAutoUaeMetadata : FsCommandTestBase
{
    private static readonly string UaeFsDbFileName = Amiga.DataTypes.UaeFsDbs.Constants.UaeFsDbFileName;
    private static readonly string UaeMetafileExtension = Amiga.DataTypes.UaeMetafiles.Constants.UaeMetafileExtension;

    private static async Task<Models.FileSystems.Entry> ReadEntry(TestCommandHelper testCommandHelper,
        string dirPath, string name)
    {
        EntriesInfo entriesInfo = null;
        var fsDirCommand = new FsDirCommand(new NullLogger<FsDirCommand>(), testCommandHelper,
            new List<IPhysicalDrive>(), dirPath, false, uaeMetadata: UaeMetadata.Auto);
        fsDirCommand.EntriesRead += (_, e) => entriesInfo = e.EntriesInfo;
        Assert.True((await fsDirCommand.Execute(CancellationToken.None)).IsSuccess);
        Assert.NotNull(entriesInfo);
        return Assert.Single(entriesInfo.Entries, x => x.Name == name);
    }

    [Fact]
    public async Task When_CopyingFileWithUaeMetafileToDirectoryWithoutUaeMetadata_Then_UaeFsDbIsWritten()
    {
        // arrange - paths
        var mediaPath = $"{Guid.NewGuid()}-local";
        var srcPath = Path.Combine(mediaPath, "src");
        var destPath = Path.Combine(mediaPath, "dest");

        try
        {
            // arrange - test command helper
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create source with file1.txt with comment in uae metafile and empty destination
            Directory.CreateDirectory(srcPath);
            Directory.CreateDirectory(destPath);
            await File.WriteAllTextAsync(Path.Combine(srcPath, "file1.txt"), "file1");
            await UaeMetadataHelper.WriteUaeMetafile(srcPath, "file1.txt", 0, DateTime.Now, "comment1");

            // arrange - create fs copy command with default auto uae metadata
            var fsCopyCommand = new FsCopyCommand(new NullLogger<FsCopyCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(), Path.Combine(srcPath, "*"), destPath, false, false, true);

            // act - copy
            var result = await fsCopyCommand.Execute(CancellationToken.None);

            // assert - copy is successful
            Assert.True(result.IsSuccess);

            // assert - file1.txt is copied with uaefsdb and without uae metafile
            Assert.True(File.Exists(Path.Combine(destPath, "file1.txt")));
            Assert.True(File.Exists(Path.Combine(destPath, UaeFsDbFileName)));
            Assert.False(File.Exists(Path.Combine(destPath, string.Concat("file1.txt", UaeMetafileExtension))));

            // assert - file1.txt has comment read from source uae metafile
            var entry = await ReadEntry(testCommandHelper, destPath, "file1.txt");
            Assert.Equal("comment1", entry.Properties[Constants.EntryPropertyNames.Comment]);
        }
        finally
        {
            DeletePaths(mediaPath);
        }
    }

    [Fact]
    public async Task When_CopyingFileToDirectoryWithUaeMetafiles_Then_UaeMetafileIsWritten()
    {
        // arrange - paths
        var mediaPath = $"{Guid.NewGuid()}-local";
        var srcPath = Path.Combine(mediaPath, "src");
        var destPath = Path.Combine(mediaPath, "dest");

        try
        {
            // arrange - test command helper
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create source with file1.txt with comment in uaefsdb
            Directory.CreateDirectory(srcPath);
            await File.WriteAllTextAsync(Path.Combine(srcPath, "file1.txt"), "file1");
            await UaeMetadataHelper.WriteUaeFsDb(srcPath, "file1.txt", "file1.txt", 0, "comment1");

            // arrange - create destination with existing.txt using uae metafile
            Directory.CreateDirectory(destPath);
            await File.WriteAllTextAsync(Path.Combine(destPath, "existing.txt"), "existing");
            await UaeMetadataHelper.WriteUaeMetafile(destPath, "existing.txt", 0, DateTime.Now, "existing");

            // arrange - create fs copy command with auto uae metadata
            var fsCopyCommand = new FsCopyCommand(new NullLogger<FsCopyCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(), Path.Combine(srcPath, "*"), destPath, false, false, true,
                uaeMetadata: UaeMetadata.Auto);

            // act - copy
            var result = await fsCopyCommand.Execute(CancellationToken.None);

            // assert - copy is successful
            Assert.True(result.IsSuccess);

            // assert - file1.txt is copied with uae metafile and without uaefsdb
            Assert.True(File.Exists(Path.Combine(destPath, "file1.txt")));
            Assert.True(File.Exists(Path.Combine(destPath, string.Concat("file1.txt", UaeMetafileExtension))));
            Assert.False(File.Exists(Path.Combine(destPath, UaeFsDbFileName)));

            // assert - file1.txt has comment read from source uaefsdb
            var entry = await ReadEntry(testCommandHelper, destPath, "file1.txt");
            Assert.Equal("comment1", entry.Properties[Constants.EntryPropertyNames.Comment]);
        }
        finally
        {
            DeletePaths(mediaPath);
        }
    }

    [Fact]
    public async Task When_CopyingRecursivelyToDirectoryWithUaeMetafiles_Then_CreatedDirectoriesUseUaeMetafiles()
    {
        // arrange - paths
        var mediaPath = $"{Guid.NewGuid()}-local";
        var srcPath = Path.Combine(mediaPath, "src");
        var srcDir1Path = Path.Combine(srcPath, "dir1");
        var destPath = Path.Combine(mediaPath, "dest");
        var destDir1Path = Path.Combine(destPath, "dir1");

        try
        {
            // arrange - test command helper
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create source with dir1 containing file1.txt with comment in uaefsdb
            Directory.CreateDirectory(srcDir1Path);
            await File.WriteAllTextAsync(Path.Combine(srcDir1Path, "file1.txt"), "file1");
            await UaeMetadataHelper.WriteUaeFsDb(srcDir1Path, "file1.txt", "file1.txt", 0, "comment1");

            // arrange - create destination with existing.txt using uae metafile
            Directory.CreateDirectory(destPath);
            await File.WriteAllTextAsync(Path.Combine(destPath, "existing.txt"), "existing");
            await UaeMetadataHelper.WriteUaeMetafile(destPath, "existing.txt", 0, DateTime.Now, "existing");

            // arrange - create fs copy command with auto uae metadata
            var fsCopyCommand = new FsCopyCommand(new NullLogger<FsCopyCommand>(), testCommandHelper,
                new List<IPhysicalDrive>(), Path.Combine(srcPath, "*"), destPath, true, false, true,
                uaeMetadata: UaeMetadata.Auto);

            // act - copy
            var result = await fsCopyCommand.Execute(CancellationToken.None);

            // assert - copy is successful
            Assert.True(result.IsSuccess);

            // assert - dir1 and file1.txt are copied and file1.txt uses uae metafile like destination
            Assert.True(File.Exists(Path.Combine(destDir1Path, "file1.txt")));
            Assert.True(File.Exists(Path.Combine(destDir1Path, string.Concat("file1.txt", UaeMetafileExtension))));
            Assert.False(File.Exists(Path.Combine(destDir1Path, UaeFsDbFileName)));

            // assert - file1.txt has comment read from source uaefsdb
            var entry = await ReadEntry(testCommandHelper, destDir1Path, "file1.txt");
            Assert.Equal("comment1", entry.Properties[Constants.EntryPropertyNames.Comment]);
            Assert.DoesNotContain(Directory.GetFiles(destDir1Path), x => x.EndsWith(UaeFsDbFileName));
        }
        finally
        {
            DeletePaths(mediaPath);
        }
    }
}

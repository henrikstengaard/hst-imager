using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hst.Imager.Core.Commands;
using Hst.Imager.Core.Commands.FsCommands;
using Hst.Imager.Core.FileSystems;
using Hst.Imager.Core.Models;
using Hst.Imager.Core.UaeMetadatas;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hst.Imager.Core.Tests.CommandTests;

public class GivenFsCommandsWithAutoUaeMetadata : FsCommandTestBase
{
    private static readonly string UaeFsDbFileName = Amiga.DataTypes.UaeFsDbs.Constants.UaeFsDbFileName;
    private static readonly string UaeMetafileExtension = Amiga.DataTypes.UaeMetafiles.Constants.UaeMetafileExtension;

    private static async Task<EntriesInfo> ReadEntries(TestCommandHelper testCommandHelper, string dirPath)
    {
        EntriesInfo entriesInfo = null;
        var fsDirCommand = new FsDirCommand(new NullLogger<FsDirCommand>(), testCommandHelper,
            new List<IPhysicalDrive>(), dirPath, false, uaeMetadata: UaeMetadata.Auto);
        fsDirCommand.EntriesRead += (_, e) => entriesInfo = e.EntriesInfo;
        Assert.True((await fsDirCommand.Execute(CancellationToken.None)).IsSuccess);
        Assert.NotNull(entriesInfo);
        return entriesInfo;
    }

    private static async Task CreateDirectoryWithUaeMetafile(string dirPath)
    {
        Directory.CreateDirectory(dirPath);
        await File.WriteAllTextAsync(Path.Combine(dirPath, "existing.txt"), "existing");
        await UaeMetadataHelper.WriteUaeMetafile(dirPath, "existing.txt", 0, DateTime.Now, "existing");
    }

    [Fact]
    public async Task When_SettingAttributesInDirectoryWithUaeMetafiles_Then_AmigaProtectionBitsAreWrittenToUaeMetafile()
    {
        // arrange - paths
        var mediaPath = $"{Guid.NewGuid()}-local";
        var file1Path = Path.Combine(mediaPath, "file1.txt");

        try
        {
            // arrange - test command helper
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create directory using uae metafiles with file1.txt
            await CreateDirectoryWithUaeMetafile(mediaPath);
            await File.WriteAllTextAsync(file1Path, "file1");

            // act - set script protection bit with auto uae metadata
            var fsAttribCommand = new FsAttribCommand(testCommandHelper, [], file1Path, ["+s"], false,
                uaeMetadata: UaeMetadata.Auto);
            var result = await fsAttribCommand.Execute(CancellationToken.None);

            // assert - attributes are set
            Assert.True(result.IsSuccess);

            // assert - uae metafile is written for file1.txt and uaefsdb is not written
            Assert.True(File.Exists(string.Concat(file1Path, UaeMetafileExtension)));
            Assert.False(File.Exists(Path.Combine(mediaPath, UaeFsDbFileName)));

            // assert - file1.txt has script protection bit
            var entriesInfo = await ReadEntries(testCommandHelper, mediaPath);
            var entry = Assert.Single(entriesInfo.Entries, x => x.Name == "file1.txt");
            Assert.Equal("-S--RWED", AttributesFormatter.FormatAttributes(entry, entriesInfo.AttributesMode));
        }
        finally
        {
            DeletePaths(mediaPath);
        }
    }

    [Fact]
    public async Task When_SettingAmigaAttributesInDirectoryWithoutUaeMetadata_Then_UaeFsDbIsWritten()
    {
        // arrange - paths
        var mediaPath = $"{Guid.NewGuid()}-local";
        var file1Path = Path.Combine(mediaPath, "file1.txt");

        try
        {
            // arrange - test command helper
            using var testCommandHelper = new TestCommandHelper();

            // arrange - create directory without uae metadata with file1.txt
            Directory.CreateDirectory(mediaPath);
            await File.WriteAllTextAsync(file1Path, "file1");

            // act - set script amiga protection bit with auto uae metadata
            var fsAttribCommand = new FsAttribCommand(testCommandHelper, [], file1Path, ["+s"], false,
                AttributesMode.Amiga, UaeMetadata.Auto);
            var result = await fsAttribCommand.Execute(CancellationToken.None);

            // assert - attributes are set and uaefsdb is written
            Assert.True(result.IsSuccess);
            Assert.True(File.Exists(Path.Combine(mediaPath, UaeFsDbFileName)));
            Assert.False(File.Exists(string.Concat(file1Path, UaeMetafileExtension)));
        }
        finally
        {
            DeletePaths(mediaPath);
        }
    }

    [Fact]
    public async Task When_MovingFileToDirectoryWithUaeMetafiles_Then_UaeMetafileIsWritten()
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

            // arrange - create destination using uae metafiles
            await CreateDirectoryWithUaeMetafile(destPath);

            // act - move file1.txt to destination with default auto uae metadata
            var fsMoveCommand = new FsMoveCommand(new NullLogger<FsMoveCommand>(), testCommandHelper, [],
                Path.Combine(srcPath, "file1.txt"), destPath);
            var result = await fsMoveCommand.Execute(CancellationToken.None);

            // assert - file1.txt is moved
            Assert.True(result.IsSuccess);
            Assert.False(File.Exists(Path.Combine(srcPath, "file1.txt")));
            Assert.True(File.Exists(Path.Combine(destPath, "file1.txt")));

            // assert - uae metafile is written for file1.txt and uaefsdb is not written
            Assert.True(File.Exists(Path.Combine(destPath, string.Concat("file1.txt", UaeMetafileExtension))));
            Assert.False(File.Exists(Path.Combine(destPath, UaeFsDbFileName)));

            // assert - file1.txt has comment moved from source uaefsdb
            var entriesInfo = await ReadEntries(testCommandHelper, destPath);
            var entry = Assert.Single(entriesInfo.Entries, x => x.Name == "file1.txt");
            Assert.Equal("comment1", entry.Properties[Constants.EntryPropertyNames.Comment]);
        }
        finally
        {
            DeletePaths(mediaPath);
        }
    }

    [Fact]
    public async Task When_ExtractingLhaToDirectoryWithUaeMetafiles_Then_UaeMetafilesAreWritten()
    {
        // arrange - paths
        var lhaPath = Path.Combine("TestData", "Lha", "special_chars.lha");
        var srcPath = $"{Guid.NewGuid()}.lha";
        var destPath = $"extract-{Guid.NewGuid()}";

        try
        {
            // arrange - test command helper
            using var testCommandHelper = new TestCommandHelper();

            // arrange - copy lha and create destination using uae metafiles
            File.Copy(lhaPath, srcPath, true);
            await CreateDirectoryWithUaeMetafile(destPath);

            // act - extract lha with default auto uae metadata
            var fsExtractCommand = new FsExtractCommand(new NullLogger<FsExtractCommand>(), testCommandHelper,
                [], srcPath, destPath, true, false, true);
            var result = await fsExtractCommand.Execute(CancellationToken.None);

            // assert - lha is extracted with uae metafiles and without uaefsdb
            Assert.True(result.IsSuccess);
            Assert.False(File.Exists(Path.Combine(destPath, UaeFsDbFileName)));
            Assert.True(File.Exists(Path.Combine(destPath, string.Concat("dir2", UaeMetafileExtension))));

            // assert - entries have amiga names and comment from uae metafiles
            var entriesInfo = await ReadEntries(testCommandHelper, destPath);
            var names = entriesInfo.Entries.Select(x => x.Name).ToList();
            Assert.Contains("dir1*", names);
            Assert.Contains("file1*", names);
            var file2Entry = Assert.Single(entriesInfo.Entries, x => x.Name == "file2<");
            Assert.Equal("comment on file2", file2Entry.Properties[Constants.EntryPropertyNames.Comment]);
        }
        finally
        {
            DeletePaths(srcPath, destPath);
        }
    }
}

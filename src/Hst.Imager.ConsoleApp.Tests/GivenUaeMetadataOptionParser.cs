using System.CommandLine;
using System.Linq;
using Hst.Imager.Core.UaeMetadatas;

namespace Hst.Imager.ConsoleApp.Tests;

public class GivenUaeMetadataOptionParser
{
    private static Option<UaeMetadata> GetUaeMetadataOption(ParseResult parseResult) =>
        (Option<UaeMetadata>)parseResult.CommandResult.Command.Options.First(x => x.Name == "--uaemetadata");

    [Theory]
    [InlineData("fs", "dir", "dir1")]
    [InlineData("fs", "copy", "src", "dest")]
    public void When_ParsingCommandWithoutUaeMetadata_Then_UaeMetadataIsAuto(params string[] args)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse command without uae metadata
        var parseResult = rootCommand.Parse(args);

        // assert - no errors and uae metadata is auto
        Assert.Empty(parseResult.Errors);
        Assert.Equal(UaeMetadata.Auto, parseResult.GetValue(GetUaeMetadataOption(parseResult)));
    }

    [Theory]
    [InlineData("Auto", UaeMetadata.Auto)]
    [InlineData("None", UaeMetadata.None)]
    [InlineData("UaeFsDb", UaeMetadata.UaeFsDb)]
    [InlineData("UaeMetafile", UaeMetadata.UaeMetafile)]
    public void When_ParsingFsDirWithUaeMetadata_Then_UaeMetadataIsParsed(string value, UaeMetadata expected)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse fs dir command with uae metadata
        var parseResult = rootCommand.Parse(["fs", "dir", "dir1", "--uaemetadata", value]);

        // assert - no errors and uae metadata is parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal(expected, parseResult.GetValue(GetUaeMetadataOption(parseResult)));
    }

    [Theory]
    [InlineData("Auto", UaeMetadata.Auto)]
    [InlineData("None", UaeMetadata.None)]
    [InlineData("UaeFsDb", UaeMetadata.UaeFsDb)]
    [InlineData("UaeMetafile", UaeMetadata.UaeMetafile)]
    public void When_ParsingFsCopyWithUaeMetadata_Then_UaeMetadataIsParsed(string value, UaeMetadata expected)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse fs copy command with uae metadata
        var parseResult = rootCommand.Parse(["fs", "copy", "src", "dest", "--uaemetadata", value]);

        // assert - no errors and uae metadata is parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal(expected, parseResult.GetValue(GetUaeMetadataOption(parseResult)));
    }

    [Theory]
    [InlineData("fs", "move", "src", "dest")]
    [InlineData("fs", "extract", "src.lha", "dest")]
    [InlineData("recovery", "fs", "salvage", "disk.img", "salvaged")]
    public void When_ParsingWriteCommandWithoutUaeMetadata_Then_UaeMetadataIsAuto(params string[] args)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse command without uae metadata
        var parseResult = rootCommand.Parse(args);

        // assert - no errors and uae metadata is auto
        Assert.Empty(parseResult.Errors);
        Assert.Equal(UaeMetadata.Auto, parseResult.GetValue(GetUaeMetadataOption(parseResult)));
    }

    [Fact]
    public void When_ParsingFsAttribWithoutUaeMetadata_Then_UaeMetadataIsNone()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse fs attrib command without uae metadata
        var parseResult = rootCommand.Parse(["fs", "attrib", "file1.txt", "+s"]);

        // assert - no errors and uae metadata is none
        Assert.Empty(parseResult.Errors);
        Assert.Equal(UaeMetadata.None, parseResult.GetValue(GetUaeMetadataOption(parseResult)));
    }

    [Theory]
    [InlineData("fs", "move", "src", "dest")]
    [InlineData("fs", "extract", "src.lha", "dest")]
    [InlineData("fs", "attrib", "file1.txt", "+s")]
    [InlineData("recovery", "fs", "salvage", "disk.img", "salvaged")]
    public void When_ParsingWriteCommandWithAutoUaeMetadata_Then_UaeMetadataIsAuto(params string[] args)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse command with auto uae metadata
        var parseResult = rootCommand.Parse([..args, "--uaemetadata", "Auto"]);

        // assert - no errors and uae metadata is auto
        Assert.Empty(parseResult.Errors);
        Assert.Equal(UaeMetadata.Auto, parseResult.GetValue(GetUaeMetadataOption(parseResult)));
    }
}

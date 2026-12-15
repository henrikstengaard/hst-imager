using System.CommandLine;
using System.Linq;
using Hst.Imager.Core.UaeMetadatas;

namespace Hst.Imager.ConsoleApp.Tests;

public class GivenUaeMetadataOptionParser
{
    private static Option<UaeMetadata> GetUaeMetadataOption(ParseResult parseResult) =>
        (Option<UaeMetadata>)parseResult.CommandResult.Command.Options.First(x => x.Name == "--uaemetadata");

    [Fact]
    public void When_ParsingFsDirWithoutUaeMetadata_Then_UaeMetadataIsAuto()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse fs dir command without uae metadata
        var parseResult = rootCommand.Parse(["fs", "dir", "dir1"]);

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
    [InlineData("fs", "copy", "src", "dest")]
    [InlineData("fs", "move", "src", "dest")]
    [InlineData("fs", "extract", "src.lha", "dest")]
    [InlineData("fs", "attrib", "file1.txt", "+s")]
    [InlineData("recovery", "fs", "salvage", "disk.img", "salvaged")]
    public void When_ParsingWriteCommandWithAutoUaeMetadata_Then_ErrorIsReturned(params string[] args)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse command with auto uae metadata
        var parseResult = rootCommand.Parse([..args, "--uaemetadata", "Auto"]);

        // assert - error is returned for auto uae metadata
        Assert.Contains(parseResult.Errors, x => x.Message.Contains("Auto"));
    }
}

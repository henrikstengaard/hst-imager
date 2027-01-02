using System.CommandLine;
using System.Linq;
using Hst.Imager.Core.UaeMetadatas;

namespace Hst.Imager.ConsoleApp.Tests;

public class GivenFsEntryCommandsParser
{
    private static string GetArgument(ParseResult parseResult, string name) =>
        parseResult.GetValue((Argument<string>)parseResult.CommandResult.Command.Arguments.First(x => x.Name == name));

    [Theory]
    [InlineData("date", "Date", "1993-04-05 06:07:08")]
    [InlineData("date", "Date", "now")]
    [InlineData("comment", "Comment", "A comment")]
    [InlineData("comment", "Comment", "")]
    public void When_ParsingCommand_Then_ArgumentsAndDefaultsAreParsed(string command, string argument, string value)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse command
        var parseResult = rootCommand.Parse(["fs", command, "disk.img", value]);

        // assert - arguments are parsed, recursive is false and uae metadata is auto
        Assert.Empty(parseResult.Errors);
        Assert.Equal("disk.img", GetArgument(parseResult, "Path"));
        Assert.Equal(value, GetArgument(parseResult, argument));
        Assert.False(parseResult.GetValue<bool>("--recursive"));
        Assert.Equal(UaeMetadata.Auto, parseResult.GetValue<UaeMetadata>("--uaemetadata"));
    }

    [Theory]
    [InlineData("date", "now")]
    [InlineData("comment", "text")]
    public void When_ParsingCommandWithOptions_Then_OptionsAreParsed(string command, string value)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse command with options
        var parseResult = rootCommand.Parse(["fs", command, "disk.img", value, "-r", "-uae", "UaeMetafile"]);

        // assert - options are parsed
        Assert.Empty(parseResult.Errors);
        Assert.True(parseResult.GetValue<bool>("--recursive"));
        Assert.Equal(UaeMetadata.UaeMetafile, parseResult.GetValue<UaeMetadata>("--uaemetadata"));
    }

    [Fact]
    public void When_ParsingMkLink_Then_LinkAndTargetPathsAreParsed()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse fs mklink command
        var parseResult = rootCommand.Parse(["fs", "mklink", "disk.adf\\link", "/dir/file"]);

        // assert - link and target paths are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal("disk.adf\\link", GetArgument(parseResult, "LinkPath"));
        Assert.Equal("/dir/file", GetArgument(parseResult, "TargetPath"));
    }

    [Theory]
    [InlineData("date")]
    [InlineData("comment")]
    [InlineData("mklink")]
    public void When_ParsingCommandWithMissingArgument_Then_ErrorIsReturned(string command)
    {
        // act - parse command with missing argument
        var parseResult = CommandFactory.CreateRootCommand().Parse(["fs", command, "disk.img"]);

        // assert - parse result has errors
        Assert.NotEmpty(parseResult.Errors);
    }
}

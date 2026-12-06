using System.CommandLine;
using System.Linq;
using Xunit;

namespace Hst.Imager.ConsoleApp.Tests;

public class GivenPartResizeCommandParser
{
    private static T GetOption<T>(ParseResult parseResult, string name) =>
        parseResult.GetValue((Option<T>)parseResult.CommandResult.Command.Options.First(x => x.Name == name));

    private static T GetArgument<T>(ParseResult parseResult, string name) =>
        parseResult.GetValue((Argument<T>)parseResult.CommandResult.Command.Arguments.First(x => x.Name == name));

    [Theory]
    [InlineData("mbr")]
    [InlineData("gpt")]
    public void When_ParsingResizeWithoutOptions_Then_ArgumentsAndDefaultsAreParsed(string table)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse part resize command
        var parseResult = rootCommand.Parse([table, "part", "resize", "disk.img", "2", "*"]);

        // assert - no errors and arguments are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal("resize", parseResult.CommandResult.Command.Name);
        Assert.Equal("disk.img", GetArgument<string>(parseResult, "Path"));
        Assert.Equal(2, GetArgument<int>(parseResult, "PartitionNumber"));
        Assert.Equal("*", GetArgument<string>(parseResult, "Size"));

        // assert - options have default values
        Assert.Null(GetOption<long?>(parseResult, "--start-sector"));
        Assert.False(GetOption<bool>(parseResult, "--dry-run"));
    }

    [Theory]
    [InlineData("mbr")]
    [InlineData("gpt")]
    public void When_ParsingResizeWithOptions_Then_OptionsAreParsed(string table)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse part resize command with options
        var parseResult = rootCommand.Parse([table, "part", "resize", "disk.img", "1", "500mb", "--start-sector",
            "4096", "--dry-run"]);

        // assert - no errors and options are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal(4096L, GetOption<long?>(parseResult, "--start-sector"));
        Assert.True(GetOption<bool>(parseResult, "--dry-run"));
    }

    [Theory]
    [InlineData("mbr")]
    [InlineData("gpt")]
    public void When_ParsingMove_Then_ArgumentsAreParsed(string table)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse part move command
        var parseResult = rootCommand.Parse([table, "part", "move", "disk.img", "1", "4096"]);

        // assert - no errors and arguments are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal("move", parseResult.CommandResult.Command.Name);
        Assert.Equal(1, GetArgument<int>(parseResult, "PartitionNumber"));
        Assert.Equal(4096L, GetArgument<long>(parseResult, "StartSector"));
    }

    [Theory]
    [InlineData("mbr")]
    [InlineData("gpt")]
    public void When_ParsingMinSize_Then_ArgumentsAreParsed(string table)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse part min-size command
        var parseResult = rootCommand.Parse([table, "part", "min-size", "disk.img", "2"]);

        // assert - no errors and arguments are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal("min-size", parseResult.CommandResult.Command.Name);
        Assert.Equal(2, GetArgument<int>(parseResult, "PartitionNumber"));
    }
}

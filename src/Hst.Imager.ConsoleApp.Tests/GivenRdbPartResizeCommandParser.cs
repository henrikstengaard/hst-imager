using System.CommandLine;
using System.Linq;
using Xunit;

namespace Hst.Imager.ConsoleApp.Tests;

public class GivenRdbPartResizeCommandParser
{
    private static T GetOption<T>(ParseResult parseResult, string name) =>
        parseResult.GetValue((Option<T>)parseResult.CommandResult.Command.Options.First(x => x.Name == name));

    private static T GetArgument<T>(ParseResult parseResult, string name) =>
        parseResult.GetValue((Argument<T>)parseResult.CommandResult.Command.Arguments.First(x => x.Name == name));

    [Fact]
    public void When_ParsingWithoutOptions_Then_ArgumentsAndDefaultsAreParsed()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse rdb part resize command
        var parseResult = rootCommand.Parse(["rdb", "part", "resize", "disk.img", "2", "*"]);

        // assert - no errors and arguments are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal("resize", parseResult.CommandResult.Command.Name);
        Assert.Equal("disk.img", GetArgument<string>(parseResult, "Path"));
        Assert.Equal(2, GetArgument<int>(parseResult, "PartitionNumber"));
        Assert.Equal("*", GetArgument<string>(parseResult, "Size"));

        // assert - options have default values
        Assert.Null(GetOption<uint?>(parseResult, "--start-cylinder"));
        Assert.False(GetOption<bool>(parseResult, "--use-experimental"));
        Assert.False(GetOption<bool>(parseResult, "--dry-run"));
    }

    [Fact]
    public void When_ParsingWithOptions_Then_OptionsAreParsed()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse rdb part resize command with options
        var parseResult = rootCommand.Parse(["rdb", "part", "resize", "disk.img", "1", "500mb", "--start-cylinder",
            "10", "--use-experimental", "--dry-run"]);

        // assert - no errors and options are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal(10U, GetOption<uint?>(parseResult, "--start-cylinder"));
        Assert.True(GetOption<bool>(parseResult, "--use-experimental"));
        Assert.True(GetOption<bool>(parseResult, "--dry-run"));
    }

    [Fact]
    public void When_ParsingMinSize_Then_ArgumentsAreParsed()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse rdb part min-size command
        var parseResult = rootCommand.Parse(["rdb", "part", "min-size", "disk.img", "2"]);

        // assert - no errors and arguments are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal("min-size", parseResult.CommandResult.Command.Name);
        Assert.Equal("disk.img", GetArgument<string>(parseResult, "Path"));
        Assert.Equal(2, GetArgument<int>(parseResult, "PartitionNumber"));
    }
}

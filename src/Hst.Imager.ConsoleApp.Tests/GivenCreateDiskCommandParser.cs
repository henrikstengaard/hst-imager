using System.CommandLine;
using System.Linq;

namespace Hst.Imager.ConsoleApp.Tests;

public class GivenCreateDiskCommandParser
{
    [Fact]
    public void When_ParsingCreateDiskWithCompatibleOption_Then_ArgumentsAndCompatibleAreParsed()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse create disk command with compatible option
        var parseResult = rootCommand.Parse(["create", "disk", "4gb.vhd", "4gb", "--compatible"]);

        // assert - no errors, disk command is parsed with path, size and compatible
        Assert.Empty(parseResult.Errors);
        Assert.Equal("disk", parseResult.CommandResult.Command.Name);
        Assert.Equal("4gb.vhd", GetStringArgument(parseResult, "Path"));
        Assert.Equal("4gb", GetStringArgument(parseResult, "Size"));
        Assert.True(GetBoolOption(parseResult, "--compatible"));
    }

    [Fact]
    public void When_ParsingCreateDiskWithoutOptions_Then_CompatibleIsFalse()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse create disk command without options
        var parseResult = rootCommand.Parse(["create", "disk", "4gb.img", "4gb"]);

        // assert - no errors and compatible is false
        Assert.Empty(parseResult.Errors);
        Assert.False(GetBoolOption(parseResult, "--compatible"));
    }

    [Fact]
    public void When_ParsingObsoleteBlankCommand_Then_ArgumentsAndCompatibleAreParsed()
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse obsolete blank command with compatible option
        var parseResult = rootCommand.Parse(["blank", "4gb.vhd", "4gb", "-c"]);

        // assert - no errors, blank command is parsed with path, size and compatible
        Assert.Empty(parseResult.Errors);
        Assert.Equal("blank", parseResult.CommandResult.Command.Name);
        Assert.Equal("4gb.vhd", GetStringArgument(parseResult, "Path"));
        Assert.Equal("4gb", GetStringArgument(parseResult, "Size"));
        Assert.True(GetBoolOption(parseResult, "--compatible"));
    }

    private static string GetStringArgument(ParseResult parseResult, string name)
    {
        var argument = (Argument<string>)parseResult.CommandResult.Command.Arguments.First(x => x.Name == name);
        return parseResult.GetValue(argument);
    }

    private static bool GetBoolOption(ParseResult parseResult, string name)
    {
        var option = (Option<bool>)parseResult.CommandResult.Command.Options.First(x => x.Name == name);
        return parseResult.GetValue(option);
    }
}

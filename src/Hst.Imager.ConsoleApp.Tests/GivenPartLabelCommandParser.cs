using System.CommandLine;
using System.Linq;
using Xunit;

namespace Hst.Imager.ConsoleApp.Tests;

public class GivenPartLabelCommandParser
{
    private static T GetArgument<T>(ParseResult parseResult, string name) =>
        parseResult.GetValue((Argument<T>)parseResult.CommandResult.Command.Arguments.First(x => x.Name == name));

    [Theory]
    [InlineData("mbr", "New name")]
    [InlineData("gpt", "")]
    [InlineData("rdb", "Work")]
    public void When_ParsingLabel_Then_ArgumentsAreParsed(string table, string name)
    {
        // arrange - create root command
        var rootCommand = CommandFactory.CreateRootCommand();

        // act - parse part label command
        var parseResult = rootCommand.Parse([table, "part", "label", "disk.img", "2", name]);

        // assert - no errors and arguments are parsed
        Assert.Empty(parseResult.Errors);
        Assert.Equal("label", parseResult.CommandResult.Command.Name);
        Assert.Equal("disk.img", GetArgument<string>(parseResult, "Path"));
        Assert.Equal(2, GetArgument<int>(parseResult, "PartitionNumber"));
        Assert.Equal(name, GetArgument<string>(parseResult, "Name"));
    }
}

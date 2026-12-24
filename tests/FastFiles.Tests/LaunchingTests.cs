using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class LaunchingTests
{
    [Theory]
    [InlineData("file.open", true)]
    [InlineData("file.menu", true)]
    [InlineData("file.menu", false)]
    [InlineData("file.edit", true)]
    [InlineData("file.view", true)]
    [InlineData("tools.measure", false)]
    public void A_raised_window_starts_no_program(string command, bool onFile) =>
        Assert.Equal(Launching.RaisedReason, Launching.Refusal(true, command, onFile));

    [Theory]
    [InlineData("file.open", false)]
    [InlineData("go.up", false)]
    [InlineData("copy.names", true)]
    [InlineData("tab.new", false)]
    public void Folders_and_the_rest_work_when_raised(string command, bool onFile) => Assert.Null(Launching.Refusal(true, command, onFile));

    [Fact]
    public void An_ordinary_window_is_refused_nothing()
    {
        foreach (var command in Commands.All)
            Assert.Null(Launching.Refusal(false, command.Id, onFile: true));
    }
}

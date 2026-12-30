using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class DoorTests
{
    [Theory]
    [InlineData("C:\\a\rb")]
    [InlineData("C:\\a\nb")]
    [InlineData("C:\\a\0b")]
    public void A_folder_that_could_be_read_as_more_is_refused(string folder)
    {
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(folder, ["a.txt"]));
        Assert.Equal(["C:\\a", "a.txt"], Launching.Lines("C:\\a", ["a.txt"]));
        Assert.Contains("Launching.Lines(folder, names)", File.ReadAllText(Path.Combine(Source.App, "Helper.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void Where_settings_cannot_be_opened_the_window_says_why()
    {
        Assert.Equal(Launching.NoSettingsReason, Launching.NoSettings("tools.settings", false));
        Assert.Null(Launching.NoSettings("tools.settings", true));
        Assert.Null(Launching.NoSettings("file.open", false));
        Assert.Contains("Launching.NoSettings(command.Id, _instance is not null)", File.ReadAllText(Path.Combine(Source.App, "MainWindow.Commands.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_button_is_where_the_layout_in_Core_puts_it_and_is_pressed_there_only()
    {
        var bar = File.ReadAllText(Path.Combine(Source.App, "ButtonBar.cs"));
        Assert.Contains("BarLayout.Fit(", bar, StringComparison.Ordinal);
        // The button is arranged by that answer, and a release outside it runs nothing.
        Assert.Contains("Children[i].Arrange(new Rect(places[i].Left, 0, places[i].Width,", bar, StringComparison.Ordinal);
        Assert.Contains("new Rect(Bounds.Size).Contains(e.GetPosition(this))", bar, StringComparison.Ordinal);
        // Nothing else decides where a button is.
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(bar, @"\.Arrange\("));
    }
}

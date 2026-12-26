using System.Text.RegularExpressions;
using Xunit;

namespace FastFiles.Tests;

/// <summary>A window with raised rights starts no other program. Held here by reading the source.</summary>
public partial class ProcessStartTests
{
    [GeneratedRegex(@"Process\.Start\b|\bProcessStartInfo\b|new\s+Process\b|UseShellExecute|ShellExecute|CreateProcess|\bLauncher\.|LaunchUri|LaunchFile")]
    private static partial Regex Starts();

    private static string App
    {
        get
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "src", "FastFiles.App"))) folder = folder.Parent;
            Assert.NotNull(folder);
            return Path.Combine(folder.FullName, "src", "FastFiles.App");
        }
    }

    [Fact]
    public void Programs_are_started_only_by_the_helper_and_the_measurements()
    {
        var found = Directory.EnumerateFiles(App, "*.cs", SearchOption.TopDirectoryOnly)
            .Where(file => Path.GetFileName(file) is not ("Helper.cs" or "Bench.cs"))
            .SelectMany(file => File.ReadLines(file).Where(l => Starts().IsMatch(l)).Select(l => $"{Path.GetFileName(file)}: {l.Trim()}"));
        Assert.Empty(found);
    }

    [Fact]
    public void Every_way_that_starts_one_asks_first_whether_this_window_was_raised()
    {
        // The helper has one door, and it is shut in a raised window.
        var helper = File.ReadAllText(Path.Combine(App, "Helper.cs"));
        var door = Assert.Single(Regex.Matches(helper, @"new Process\b"));
        var start = helper.LastIndexOf("async Task<Process> Start(", door.Index, StringComparison.Ordinal);
        Assert.True(start >= 0);
        Assert.Contains("Program.Raised", helper[start..door.Index], StringComparison.Ordinal);
        // Each measurement that starts programs asks at its own beginning.
        var bench = File.ReadAllText(Path.Combine(App, "Bench.cs"));
        foreach (var method in (string[])["Task<string> CompareDrawing()", "Task<string> CompareStarts()"])
        {
            var at = bench.IndexOf(method, StringComparison.Ordinal);
            Assert.True(at >= 0);
            Assert.Contains("Program.Raised", bench.Substring(at, 200), StringComparison.Ordinal);
        }
        Assert.Equal(2, Regex.Matches(bench, @"Process\.Start\(").Count);
        // What the user asks for is refused with a reason before it gets that far.
        Assert.Contains("Launching.Refusal(Program.Raised, \"file.open\"", File.ReadAllText(Path.Combine(App, "PaneView.cs")), StringComparison.Ordinal);
        Assert.Contains("Launching.Refusal(Program.Raised, \"file.menu\"", File.ReadAllText(Path.Combine(App, "MainWindow.cs")), StringComparison.Ordinal);
    }
}

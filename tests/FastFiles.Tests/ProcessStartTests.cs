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
        // Every folder of the source, but not what the build writes into it.
        var found = Directory.EnumerateFiles(App, "*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetRelativePath(App, file).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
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
        // The whole statement, so that a turned-around or weakened condition is noticed.
        Assert.Contains("if (!OperatingSystem.IsWindows() || Program.Raised) throw new InvalidOperationException();",
            helper[start..door.Index], StringComparison.Ordinal);
        // Each measurement that starts programs asks at its own beginning.
        var bench = File.ReadAllText(Path.Combine(App, "Bench.cs"));
        foreach (var (method, asks) in ((string, string)[])[
            ("Task<string> CompareDrawing()", "if (Program.Raised) return $\"\\n{Launching.RaisedReason}\\n\";"),
            ("Task<string> CompareStarts()", "if (!OperatingSystem.IsWindows() || Program.Raised) return \"\";")])
        {
            var at = bench.IndexOf(method, StringComparison.Ordinal);
            Assert.True(at >= 0);
            Assert.Contains(asks, bench.Substring(at, 200), StringComparison.Ordinal);
        }
        Assert.Equal(2, Regex.Matches(bench, @"Process\.Start\(").Count);
        // What the user asks for is refused with a reason before it gets that far.
        Assert.Contains("if (Launching.Refusal(Program.Raised, \"file.open\", true) is { } reason)",
            File.ReadAllText(Path.Combine(App, "PaneView.cs")), StringComparison.Ordinal);
        Assert.Contains("if (Launching.Refusal(Program.Raised, \"file.menu\", false) is { } reason)",
            File.ReadAllText(Path.Combine(App, "MainWindow.cs")), StringComparison.Ordinal);
    }
}

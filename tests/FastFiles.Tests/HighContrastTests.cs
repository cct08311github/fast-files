using System.Text.RegularExpressions;
using FastFiles.App;
using FastFiles.Core;
using Xunit;
using W = FastFiles.Core.WindowsColors;

namespace FastFiles.Tests;

public class HighContrastTests
{
    // The pairs of text and background that Windows names, and its highlight seen against a window.
    private static readonly (int On, int Behind)[] Readable =
    [
        (W.WindowText, W.Window), (W.WindowText, W.ButtonFace), (W.HighlightText, W.Highlight), (W.Highlight, W.Window), (W.Highlight, W.ButtonFace),
    ];

    private static Role[] Behind(bool marked) => marked ? [Role.SelectedRow] : [Role.Sheet, Role.Ground];

    [Fact]
    public void Everything_drawn_on_a_row_is_a_pair_that_Windows_keeps_readable_and_that_reads_in_both_themes()
    {
        foreach (var part in Enum.GetValues<RowPart>())
            foreach (var marked in (bool[])[false, true])
                // The boxes stand on the window, never on a marked row.
                foreach (var behind in Behind(marked && part != RowPart.BoxFrame))
                {
                    var role = RowColors.Of(part, marked);
                    Assert.True(Readable.Contains((W.Of(role), W.Of(behind))), $"{part}, marked {marked}: {role} on {behind}");
                    foreach (var p in (Palette[])[Tokens.Light, Tokens.Dark])
                        Assert.True(Contrast.Ratio(RowColors.Of(p, role), RowColors.Of(p, behind)) >= (part is RowPart.CursorFrame or RowPart.BoxFrame ? 3 : 4.5),
                            $"{part}, marked {marked}: {role} on {behind}");
                }
    }

    [Fact]
    public void The_window_draws_by_these_and_by_nothing_of_its_own()
    {
        var app = Source.App;
        var look = File.ReadAllText(Path.Combine(app, "Look.cs"));
        Assert.Contains("RowColors.Of(p, ", look, StringComparison.Ordinal);
        Assert.Contains("WindowsColors.Of(", look, StringComparison.Ordinal);
        Assert.Contains("RowColors.Of(RowPart.BoxFrame", look, StringComparison.Ordinal);
        Assert.Contains("RowColors.Of(", File.ReadAllText(Path.Combine(app, "FileList.cs")), StringComparison.Ordinal);
        Assert.Contains("RowColors.Of(", File.ReadAllText(Path.Combine(app, "KindMarks.cs")), StringComparison.Ordinal);
        // Only Look.cs may make a color; elsewhere the one fixed brush is the one that shows nothing.
        var makes = new Regex(@"\bColor\.|\bColors\.|\bnew\s+(\w+\.)*(Color\(|\w*ColorBrush\b|\w*GradientBrush\b)|\bBrushes\.(?!Transparent\b)|\bBrush\.Parse\b|""#[0-9A-Fa-f]{6}");
        var own = Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories)
            // What the build writes there is not the program's source.
            .Where(file => Path.GetRelativePath(app, file).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .Where(file => Path.GetFileName(file) != "Look.cs")
            .SelectMany(file => File.ReadLines(file).Where(line => makes.IsMatch(line)).Select(line => $"{Path.GetFileName(file)}: {line.Trim()}"));
        Assert.Empty(own);
    }
}

public class DropDownTests
{
    // A window that takes Escape before its controls do would close over an open list and throw away what was chosen.
    [Fact]
    public void A_window_that_takes_Escape_first_leaves_it_to_its_drop_down()
    {
        var windows = Directory.EnumerateFiles(Source.App, "*.cs", SearchOption.TopDirectoryOnly)
            .Select(file => (Name: Path.GetFileName(file), Text: File.ReadAllText(file)))
            .Where(file => file.Text.Contains("new ComboBox", StringComparison.Ordinal)
                && file.Text.Contains("RoutingStrategies.Tunnel", StringComparison.Ordinal)
                && file.Text.Contains("Key.Escape", StringComparison.Ordinal))
            .ToArray();
        Assert.Contains(windows, file => file.Name == "SyncPreviewWindow.cs");
        Assert.All(windows, file =>
        {
            var first = file.Text.IndexOf("Key.Escape", StringComparison.Ordinal);
            var line = file.Text[first..file.Text.IndexOf('\n', first)];
            Assert.True(line.Contains(".IsDropDownOpen", StringComparison.Ordinal), file.Name);
            // Nor does a handler that was added elsewhere close the window on Escape without asking.
            foreach (var handler in file.Text.Split("AddHandler(").SelectMany(part => part.Split("KeyDown +=")))
            {
                var escape = handler.IndexOf("Key.Escape", StringComparison.Ordinal);
                if (escape < 0 || !handler.Contains("Close(", StringComparison.Ordinal)) continue;
                var end = handler.IndexOf('\n', escape);
                Assert.True(handler[..(end < 0 ? handler.Length : end)].Contains(".IsDropDownOpen", StringComparison.Ordinal),
                    file.Name);
            }
        });
    }
}

public class DragTests
{
    // A drag that fails after its pane has gone on, or after the window has closed, has nothing to say there.
    [Fact]
    public void A_drag_that_failed_writes_only_to_the_view_it_started_from()
    {
        var window = new OutgoingDrag<MemoryStream>(() => Assert.Fail("Unexpected release error"));
        using var first = Assert.IsType<OutgoingDrag<MemoryStream>.Attempt>(window.Begin(3));
        Assert.True(first.CurrentAt(3, false, false));
        Assert.False(first.CurrentAt(4, false, false));
        Assert.False(first.CurrentAt(3, true, false));
        Assert.False(first.CurrentAt(3, false, true));
        window.Cancel();
        using var next = Assert.IsType<OutgoingDrag<MemoryStream>.Attempt>(window.Begin(3));
        Assert.False(first.CurrentAt(3, false, false));
        Assert.True(next.CurrentAt(3, false, false));

        var text = Source.Method(File.ReadAllText(Path.Combine(Source.App, "MainWindow.cs")), "private async void Moved(");
        var said = text.IndexOf("無法拖曳這些項目", StringComparison.Ordinal);
        Assert.True(said >= 0);
        var from = text.LastIndexOf("catch (Exception error)", said, StringComparison.Ordinal);
        Assert.True(from >= 0);
        var block = text[from..said];
        var begin = text.IndexOf("_outgoing.Begin(drag.Source.Visit)", StringComparison.Ordinal);
        var guard = text.IndexOf("try\n", StringComparison.Ordinal);
        var choose = text.IndexOf("drag.Chosen.Value", StringComparison.Ordinal);
        var describe = text.IndexOf("pane.Describe(choice)", StringComparison.Ordinal);
        Assert.True(0 <= begin && begin < guard && guard < choose && choose < describe && describe < from);
        Assert.Contains("Program.Reports?.Report(DiagnosticStage.Interface, error);", block);
        Assert.Contains("if (data.CurrentAt(pane.Visit, _hidden, _closed))", block);
        Assert.Contains("note?.Finish(", block);
        Assert.DoesNotContain("_active", block);
    }
}

/// <summary>The source of the program, for what no test can ask a window that is not there.</summary>
internal static class Source
{
    // A block-bodied method ends at the closing brace with the same indentation as its declaration.
    public static string Method(string source, string signature)
    {
        source = source.ReplaceLineEndings("\n");
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, signature);
        var indent = source[(source.LastIndexOf('\n', start) + 1)..start];
        Assert.True(string.IsNullOrWhiteSpace(indent), signature);
        var end = source.IndexOf("\n" + indent + "}", start, StringComparison.Ordinal);
        Assert.True(end > start, signature);
        return source[start..(end + indent.Length + 2)];
    }

    public static string App
    {
        get
        {
            var folder = new DirectoryInfo(AppContext.BaseDirectory);
            while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "src", "FastFiles.App"))) folder = folder.Parent;
            Assert.NotNull(folder);
            return Path.Combine(folder.FullName, "src", "FastFiles.App");
        }
    }
}

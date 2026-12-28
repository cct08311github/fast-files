using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class SearchRowsTests
{
    private static SearchRows<string> Rows() => new(r => r, r => r.StartsWith("file", StringComparison.Ordinal));

    [Fact]
    public void Later_results_go_behind_what_is_shown_and_the_picked_row_stays()
    {
        var rows = Rows();
        rows.Offer("a", ["cmd1", "cmd2"], 10);
        Assert.Equal(-1, rows.Selected);
        rows.Pick(1);
        var (replaced, added) = rows.Offer("a", ["file1", "cmd1", "cmd2"], 10);
        Assert.False(replaced);
        Assert.Equal(["file1"], added);
        Assert.Equal(["cmd1", "cmd2", "file1"], rows.Rows);
        Assert.Equal("cmd2", rows.Rows[rows.Selected]);
    }

    [Fact]
    public void A_file_is_chosen_beforehand_only_where_it_can_be_seen()
    {
        var rows = Rows();
        rows.Offer("a", ["cmd1"], 3);
        rows.Offer("a", ["file1"], 3);
        Assert.Equal(1, rows.Selected);
        rows.Offer("b", ["cmd1", "cmd2", "cmd3"], 3);
        rows.Offer("b", ["file1"], 3);
        Assert.Equal(-1, rows.Selected);
        rows.Offer("c", ["file2", "cmd1"], 3);
        Assert.Equal(0, rows.Selected);
        Assert.False(rows.Picked);
    }

    [Fact]
    public void Another_text_starts_anew_and_nothing_typed_chooses_nothing()
    {
        var rows = Rows();
        rows.Offer("a", ["file1"], 3);
        rows.Pick(0);
        Assert.True(rows.Offer("", ["file1", "cmd1"], 3).Replaced);
        Assert.Equal(-1, rows.Selected);
        Assert.False(rows.Picked);
        rows.Clear();
        rows.Pick(0);
        Assert.Equal(-1, rows.Selected);
    }

    private static bool Named(string row) => row == "cmd2";

    [Fact]
    public void What_was_chosen_in_a_list_that_was_closed_is_not_chosen_again()
    {
        var rows = Rows();
        rows.Offer("", ["cmd1", "cmd2"], 10);
        rows.Pick(0);
        Assert.Equal("cmd1", rows.Choose(true, "", () => [], _ => false));
        rows.Clear();
        rows.Offer("", ["cmd1", "cmd2"], 10);
        Assert.Null(rows.Choose(true, "", () => [], _ => false));
        // The same for files of another folder found by the same text.
        rows.Offer("a", ["fileA"], 10);
        rows.Clear();
        rows.Offer("a", ["fileB"], 10);
        Assert.Equal("fileB", rows.Choose(true, "a", () => [], _ => false));
        Assert.DoesNotContain("fileA", rows.Rows);
    }

    [Fact]
    public void A_tap_from_a_previous_list_cannot_pick_the_first_row_or_its_namesake()
    {
        var rows = Rows();
        const string earlier = "cmd2";
        rows.Offer("", [earlier], 10);
        rows.Clear();
        var now = new string(earlier.AsSpan());
        Assert.NotSame(earlier, now);
        rows.Offer("", ["cmd1", now], 10);
        Assert.False(rows.TryPick(earlier, earlier));
        Assert.False(rows.TryPick(earlier, now));
        Assert.False(rows.TryPick("gone", "gone"));
        Assert.False(rows.TryPick(null, now));
        Assert.False(rows.TryPick(now, null));
        Assert.False(rows.TryPick("cmd1", now));
        Assert.Null(rows.Choose(true, "", () => [], _ => false));
        Assert.True(rows.TryPick(now, now));
        Assert.Same(now, rows.Choose(true, "", () => [], _ => false));
        rows.Clear();
        Assert.False(rows.TryPick(now, now));
        Assert.False(rows.Picked);
    }

    [Fact]
    public void A_fresh_empty_box_cannot_repeat_a_named_command_or_a_search_result()
    {
        var rows = Rows();
        string? Enter(string text) => rows.Choose(true, text, () => [], r => r == text);
        rows.Offer("cmd2", ["cmd2"], 10);
        Assert.Equal("cmd2", Enter("cmd2"));
        rows.Clear();
        rows.Offer("", ["cmd1", "cmd2"], 10);
        Assert.Null(Enter(""));
        rows.Offer("maple", ["fileA"], 10);
        Assert.Equal("fileA", Enter("maple"));
        rows.Clear();
        rows.Offer("", ["cmd1", "cmd2"], 10);
        Assert.Null(Enter(""));
        rows.Offer("maple", ["fileB"], 10);
        Assert.Equal("fileB", Enter("maple"));
    }

    [Fact]
    public void While_the_list_is_not_seen_only_a_command_named_in_full_is_chosen()
    {
        var rows = Rows();
        rows.Offer("a", ["file1", "cmd1"], 10);
        Assert.Null(rows.Choose(false, "a", () => ["cmd1"], Named));
        Assert.Equal("cmd2", rows.Choose(false, "a", () => ["cmd1", "cmd2"], Named));
        // In the open list a command needs to be picked or named, and the rows must be those of the text.
        rows.Offer("b", ["cmd1"], 10);
        Assert.Null(rows.Choose(true, "b", () => [], _ => false));
        Assert.Null(rows.Choose(true, "bc", () => [], _ => true));
    }

    [Fact]
    public void Every_way_of_closing_the_box_forgets_its_rows()
    {
        var box = File.ReadAllText(Path.Combine(Source.App, "CommandBox.cs")).ReplaceLineEndings("\n");
        // The one place that closes the popup also forgets, and so does the popup when it closes by itself.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(box, @"IsOpen = false"));
        Assert.Contains("_popup.IsOpen = false;\n        Forget();", box, StringComparison.Ordinal);
        Assert.Contains("_popup.Closed += (_, _) => Forget();", box, StringComparison.Ordinal);
        Assert.Contains("Hide();\n        _ = Search();", box, StringComparison.Ordinal);
        Assert.Contains("_rows.Choose(_popup.IsOpen", box, StringComparison.Ordinal);
        // Nothing else opens or closes it, and forgetting is what empties the rows.
        Assert.Equal(["IsOpen = false", "IsOpen = true"], System.Text.RegularExpressions.Regex.Matches(box, @"IsOpen = [^=;]+")
            .Select(m => m.Value).Order(StringComparer.Ordinal));
        var start = box.IndexOf("private void Forget()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var forget = box[start..box.IndexOf("\n    }\n", start, StringComparison.Ordinal)];
        Assert.Contains("\n        _rows.Clear();", forget, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(box, @"_rows\.Clear\(\)"));
    }
}

using FastFiles.App;
using FastFiles.Core;
using Xunit;
using Input = FastFiles.Tests.FileComparisonTests.Input;
using static FastFiles.Core.FolderComparison;

namespace FastFiles.Tests;

public sealed class FolderDifferencesTests
{
    private const string A = @"C:\wood", B = @"D:\stone";

    private static FileEntry RowOf(string name, long size = 3) => new Input(name, size, 1).Entry;
    private static FileEntry Folder(string name) => RowOf(name) with { Attributes = FileAttributes.Directory };
    private static Listing List(string folder, params FileEntry[] entries) =>
        Listing.Create(entries, new(SortColumn.Unsorted, false), true, folder: folder);

    // Files named "new..." differ in content; "lock..." cannot be opened.
    private static FolderDifferences View(FileEntry[] left, FileEntry[] right, bool stacked = false)
    {
        var (a, b) = (List(A, left), List(B, right));
        uint id = 0;
        var result = Compare(a, b, default, null, (folder, name) =>
        {
            if (name.StartsWith("lock", StringComparison.Ordinal)) return null;
            var input = new Input(name, 3, ++id);
            if (folder == B && name.StartsWith("new", StringComparison.Ordinal)) input.DifferentAt = 2;
            return input;
        });
        Assert.Equal(State.Complete, result.Status);
        return new(a, b, result, stacked);
    }

    private static FolderDifferences Mixed() => View(
        [RowOf("same"), Folder("dir"), RowOf("lock"), RowOf("new"), RowOf("Case"), RowOf("kind"), RowOf("zeta"), RowOf("alpha")],
        [RowOf("same"), Folder("dir"), RowOf("lock"), RowOf("new"), RowOf("case"), Folder("kind"), RowOf("beta")]);

    private static string[] Lines(FolderDifferences view, bool showSame) => [.. view.Visible(showSame).Select(view.Line)];

    private static int Find(FolderDifferences view, string name) =>
        Assert.Single(view.Visible(true), row => view.Line(row).EndsWith("　" + name, StringComparison.Ordinal));

    [Fact]
    public void Differences_come_first_and_equal_files_are_shown_only_on_request()
    {
        var view = Mixed();
        string[] lines =
        [
            "只在左窗格　alpha", "只在右窗格　beta", "內容不同　new", "只在左窗格　zeta",
            "大小寫不同　Case／case", "類型不同　kind", "無法核對　lock", "資料夾　dir",
        ];
        Assert.Equal(lines, Lines(view, false));
        Assert.Equal([.. lines, "內容相同　same"], Lines(view, true));
        Assert.Equal(0, view.Selected);
    }

    [Theory]
    [InlineData("alpha", true, false)]
    [InlineData("beta", false, true)]
    [InlineData("new", true, true)]
    [InlineData("Case／case", false, false)]
    [InlineData("kind", false, false)]
    [InlineData("lock", false, false)]
    [InlineData("dir", false, false)]
    [InlineData("same", false, false)]
    public void Only_a_missing_or_different_file_can_be_checked(string name, bool right, bool left)
    {
        var view = Mixed();
        var row = Find(view, name);
        Assert.Equal(right, view.CanCopy(row, Direction.LeftToRight));
        Assert.Equal(left, view.CanCopy(row, Direction.RightToLeft));
        Assert.False(view.CanCopy(row, Direction.Unspecified));
        Assert.Equal(right || left, view.Toggle(row));
        Assert.Equal(right || left ? 1 : 0, view.Selected);
    }

    [Theory]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Offline)]
    public void Unsupported_and_ambiguous_rows_cannot_be_checked(FileAttributes attributes)
    {
        var view = View([RowOf("link") with { Attributes = attributes }, RowOf("twin"), RowOf("TWIN")], [Folder("only")]);
        Assert.Contains("不支援（只在左窗格）　link", Lines(view, false));
        Assert.Contains("名稱重複　twin", Lines(view, false));
        Assert.Contains("資料夾（只在右窗格）　only", Lines(view, false));
        Assert.All(view.Visible(true), row => Assert.False(view.Toggle(row)));
        Assert.Contains("只比對這一層，未比對資料夾內容", view.Detail(Find(view, "only")));
        Assert.DoesNotContain("只在", view.Detail(view.Visible(false).First(row => view.Line(row).StartsWith("名稱重複", StringComparison.Ordinal))));
    }

    [Fact]
    public void A_direction_is_frozen_only_when_every_checked_row_can_go_that_way()
    {
        var view = Mixed();
        var (alpha, beta, changed) = (Find(view, "alpha"), Find(view, "beta"), Find(view, "new"));
        Assert.Equal([], view.Freeze(Direction.LeftToRight)!);
        view.Toggle(changed);
        view.Toggle(alpha);
        Assert.Equal([alpha, changed], view.Freeze(Direction.LeftToRight)!);
        Assert.Null(view.Freeze(Direction.RightToLeft)!);
        Assert.Equal(2, view.SelectedFor(Direction.LeftToRight));
        Assert.Equal(1, view.SelectedFor(Direction.RightToLeft));
        Assert.StartsWith("已勾選　只在左窗格　", view.Line(alpha));
        view.Toggle(beta);
        Assert.Null(view.Freeze(Direction.LeftToRight)!);
        Assert.Null(view.Freeze(Direction.RightToLeft)!);
        view.Toggle(alpha);
        Assert.Equal([beta, changed], view.Freeze(Direction.RightToLeft)!);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false, "alpha")]
    [InlineData(false, true, "beta")]
    [InlineData(true, true, "new")]
    [InlineData(true, false, "new", "alpha")]
    [InlineData(false, false, "alpha", "beta")]
    public void Whether_all_checked_rows_can_go_one_way_agrees_with_freezing(bool right, bool left, params string[] names)
    {
        var view = Mixed();
        foreach (var name in names) view.Toggle(Find(view, name));
        foreach (var (direction, expected) in new[] { (Direction.LeftToRight, right), (Direction.RightToLeft, left) })
        {
            Assert.Equal(expected, view.CanCopyAll(direction));
            Assert.Equal(expected, view.Freeze(direction) is { Length: > 0 });
        }
    }

    // A pane lists the newest first, so the order of its listing says nothing about the order on screen.
    [Fact]
    public void Checked_rows_are_frozen_in_the_order_shown_not_the_order_listed()
    {
        var view = View([RowOf("zeta"), RowOf("new"), RowOf("alpha")], [RowOf("new")]);
        var (alpha, changed, zeta) = (Find(view, "alpha"), Find(view, "new"), Find(view, "zeta"));
        Assert.True(zeta < changed && changed < alpha);
        view.Toggle(zeta);
        view.Toggle(changed);
        view.Toggle(alpha);
        Assert.Equal([alpha, changed, zeta], view.Freeze(Direction.LeftToRight)!);
    }

    [Fact]
    public void All_missing_files_of_one_side_can_be_checked_at_once_and_cleared()
    {
        var view = Mixed();
        var (alpha, beta, changed, zeta) = (Find(view, "alpha"), Find(view, "beta"), Find(view, "new"), Find(view, "zeta"));
        Assert.Equal(0, view.Selected);
        view.Toggle(changed);
        view.Toggle(alpha);
        view.Check(Kind.LeftOnly);
        view.Check(Kind.LeftOnly);
        Assert.Equal([alpha, changed, zeta], view.Freeze(Direction.LeftToRight)!);
        view.Check(Kind.RightOnly);
        Assert.Equal(4, view.Selected);
        Assert.True(view.IsSelected(beta));
        view.Clear();
        Assert.Equal(0, view.Selected);
        view.Check(Kind.RightOnly);
        Assert.Equal([beta], view.Freeze(Direction.RightToLeft)!);
    }

    [Theory]
    [InlineData(Kind.DifferentMainStream)]
    [InlineData(Kind.SameFile)]
    [InlineData(Kind.EqualMainStream)]
    [InlineData(Kind.Directory)]
    [InlineData(Kind.Unverified)]
    public void No_other_kind_can_be_checked_at_once(Kind kind)
    {
        var view = Mixed();
        Assert.Throws<ArgumentOutOfRangeException>(() => view.Check(kind));
        Assert.Equal(0, view.Selected);
    }

    [Fact]
    public void Only_kinds_that_are_there_are_offered()
    {
        var view = View([RowOf("alpha")], []);
        Assert.True(view.Has(Kind.LeftOnly));
        Assert.False(view.Has(Kind.RightOnly));
    }

    [Fact]
    public void A_changed_file_shows_both_sides_and_the_first_differing_byte()
    {
        var view = View([RowOf("new")], [RowOf("new")], stacked: true);
        var text = view.Detail(Assert.Single(view.Visible(false)));
        Assert.StartsWith("內容不同\n名稱　new\n上窗格　3 位元組，修改於 ", text);
        Assert.Contains("\n下窗格　3 位元組，修改於 ", text);
        Assert.EndsWith("\n第一處差異在第 3 個位元組", text);
    }

    [Fact]
    public void The_summary_counts_each_kind_and_does_not_claim_equality()
    {
        Assert.Equal("只在左窗格 2，只在右窗格 1，內容不同 1，無法核對 1，大小寫不同 1，類型不同 1，兩側都有的資料夾 1，相同 1",
            Mixed().Summary);
        const string equal = "這一層的檔案主要內容都相同。\n不含附加資料與子資料夾內容。";
        Assert.Equal("兩側都有的資料夾 1，相同 1\n" + equal,
            View([RowOf("same"), Folder("dir")], [RowOf("same"), Folder("dir")]).Summary);
        Assert.Equal("沒有項目", View([], []).Summary);
        Assert.Equal("兩側都有的資料夾 1\n這一層沒有可比對的檔案。\n不含子資料夾內容。",
            View([Folder("dir")], [Folder("dir")]).Summary);
        foreach (var view in new[]
        {
            View([RowOf("same"), RowOf("lock")], [RowOf("same"), RowOf("lock")]),
            View([RowOf("same"), Folder("dir")], [RowOf("same")]),
            View([RowOf("same"), RowOf("new")], [RowOf("same"), RowOf("new")]),
        })
            Assert.DoesNotContain("都相同", view.Summary);
    }

    [Fact]
    public void Hidden_characters_and_disguised_programs_are_marked()
    {
        var view = View([RowOf("leaf\u202Etxt"), RowOf("note.pdf.exe")], []);
        var lines = Lines(view, false);
        Assert.Contains("只在左窗格　leaf□txt", lines);
        Assert.Contains("只在左窗格　note.pdf.exe（最後的副檔名屬於程式檔）", lines);
        var turned = view.Visible(false).Single(row => view.Line(row).Contains('□'));
        Assert.DoesNotContain('\u202E', view.Detail(turned));
        Assert.Contains("部分字元已替換顯示", view.Detail(turned));
        var program = view.Visible(false).Single(row => row != turned);
        Assert.Contains("名稱　note.pdf.exe（最後的副檔名屬於程式檔）", view.Detail(program));
    }

    [Fact]
    public void An_unfinished_comparison_has_no_view()
    {
        var list = List(A, RowOf("oak"));
        Assert.Throws<ArgumentException>(() => new FolderDifferences(list, list, Compare(list, list, default), false));
    }
}

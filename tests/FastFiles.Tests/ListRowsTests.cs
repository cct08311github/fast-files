using FastFiles.App;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class ListRowsTests
{
    [Fact]
    public void WithoutACursorMarkingStartsAtTheRowGoneTo()
    {
        var rows = new ListRows();
        rows.Show(Folder(["a.txt", "b.txt", "c.txt"]), null, "gone.txt", true, false, false, false, true, requireCurrent: true);
        Assert.True(rows.Current < 0);
        rows.MoveTo(2, mark: true);
        Assert.Equal(1, rows.Marks.Count);
        // There is no row for ".." here, so row 2 is the third name.
        Assert.Equal(["c.txt"], new[] { "a.txt", "b.txt", "c.txt" }.Where(rows.Marks.Contains));
    }

    private static readonly SortOrder ByName = new(SortColumn.Name, false);

    private static Listing Folder(params string[] names) =>
        Listing.Create([.. names.Select((n, i) => new FileEntry(n, 1, i + 1, FileAttributes.Normal))], ByName);

    private static readonly string[] Names = ["月結報告 v1.1.docx", "月結報告 v1.2.docx", "月結報告 v1.3.docx", "乙.txt", "丙.txt"];
    private static readonly string[] Dates = ["月結報告_20260101.docx", "月結報告_20260201.docx", "月結報告_20260301.docx", "乙.txt", "丙.txt"];

    private static ListRows Stacked(out Listing listing, string? cursor = null, string[]? names = null)
    {
        listing = Folder(names ?? Names);
        var rows = new ListRows();
        rows.Show(listing, null, cursor, true, true, false, false, true);
        Assert.NotNull(rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken)));
        CloseAll(rows);
        if (cursor is not null) GoTo(rows, cursor);
        return rows;
    }

    // By hand, as a user does.
    private static void CloseAll(ListRows rows)
    {
        for (var row = 0; row < rows.Rows; row++)
            if (rows.StackAt(row) is { Head: true, Open: true })
            {
                rows.MoveTo(row);
                Assert.True(rows.SetStack(false));
            }
    }

    // Another reading of the folder, with its names looked at again.
    private static Listing Read(ListRows rows, string[] names)
    {
        var listing = Folder(names);
        rows.Show(listing, null, null, false, true, false, false, true);
        Assert.NotNull(rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken)));
        return listing;
    }

    [Fact]
    public void Stacks_connected_only_by_dates_start_open()
    {
        var listing = Folder(Dates);
        var rows = new ListRows();
        rows.Show(listing, null, null, true, true, false, false, true);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.True(rows.HasStacks);
        Assert.Equal(Dates.Length, rows.Count);
        Assert.Equal(0, rows.FoldedAway);
    }

    [Theory]
    [InlineData("紀錄_8.sql", "紀錄_9.sql")]
    [InlineData("乾料_v1.docx", "幹料_v2.docx")]
    [InlineData("紀錄_v2_20260101.docx", "紀錄_v2_20260201.docx")]
    public void Uncertain_stacks_start_open_even_when_the_cursor_is_elsewhere(string a, string b)
    {
        var listing = Folder(a, b, "另一份.txt");
        var rows = new ListRows();
        rows.Show(listing, null, "另一份.txt", true, true, false, false, true);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.True(rows.StackAt(rows.RowOf(a)) is { Open: true });
        Assert.True(rows.StackAt(rows.RowOf(b)) is { Open: true });
        Assert.Equal(0, rows.FoldedAway);
    }

    [Fact]
    public void A_firm_stack_starts_closed_and_remembers_opening_until_the_folder_changes()
    {
        var listing = Folder(Names);
        var rows = new ListRows();
        rows.Show(listing, null, "乙.txt", true, true, false, false, true);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.Equal(2, rows.FoldedAway);
        Assert.Equal(Names.Length - 2, rows.Count);
        Assert.Equal(-1, rows.RowOf(Names[0]));
        GoTo(rows, Names[2]);
        Assert.True(rows.CurrentStack is { Head: true, Open: false, Files: 3 });
        Assert.True(rows.SetStack(true));
        GoTo(rows, "乙.txt");
        Read(rows, [.. Names, "月結報告 v1.4.docx"]);
        Assert.Equal(0, rows.FoldedAway);
        rows.Show(listing, null, "乙.txt", true, true, false, false, true);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.Equal(2, rows.FoldedAway);
    }

    [Fact]
    public void A_mark_alone_keeps_a_firm_stack_open_while_the_cursor_stays_elsewhere()
    {
        var listing = Folder(Names);
        var rows = new ListRows();
        rows.Show(listing, null, "乙.txt", true, true, false, false, true);
        rows.Marks.Add(rows[rows.RowOf(Names[0]) - rows.Parents]);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.Equal("乙.txt", rows.CurrentEntry!.Value.Name);
        Assert.Equal(0, rows.FoldedAway);
        Assert.Equal(Names[0], Assert.Single(rows.Choose().Items).Name);
        Assert.Equal(0, rows.Choose().Hidden);
    }

    [Fact]
    public void A_manually_closed_firm_stack_reopens_to_keep_its_previous_head_visible()
    {
        var rows = Stacked(out _);
        GoTo(rows, Names[2]);
        Assert.True(rows.SetStack(true));
        Assert.True(rows.SetStack(false));
        Read(rows, Names);
        Assert.Equal(2, rows.FoldedAway);
        Read(rows, [.. Names, "丁.txt"]);
        Assert.Equal(2, rows.FoldedAway);
        Read(rows, [.. Names, "月結報告 v1.4.docx"]);
        Assert.Equal(0, rows.FoldedAway);
        Assert.Equal(Names[2], rows.CurrentEntry!.Value.Name);
        Read(rows, Names);
        Assert.Equal(0, rows.FoldedAway);
    }

    [Fact]
    public void Going_to_a_search_result_opens_the_stack_that_would_hide_it()
    {
        var rows = Stacked(out var listing);
        Assert.Equal(-1, rows.RowOf(Names[0]));
        rows.Show(listing, null, Names[0], false, true, false, false, true);
        Assert.True(rows.CurrentStack is { Head: false, Open: true });
        Assert.Equal(Names[0], rows.CurrentEntry!.Value.Name);
        Assert.Equal(Names[0], Assert.Single(rows.Choose().Items).Name);
    }

    [Fact]
    public void A_stack_closed_by_hand_stays_closed_until_it_changes()
    {
        var rows = Stacked(out _, names: Dates);
        Read(rows, Dates);
        Assert.Equal(2, rows.FoldedAway);
        // A file that has nothing to do with it changes nothing.
        Read(rows, [.. Dates, "丁.txt"]);
        Assert.Equal(2, rows.FoldedAway);
        Read(rows, [.. Dates, "月結報告_20260401.docx"]);
        Assert.Equal(0, rows.FoldedAway);
        // It was changed, so it stays open when it is as before again.
        Read(rows, Dates);
        Assert.Equal(0, rows.FoldedAway);
        // Another folder: nothing is remembered.
        CloseAll(rows);
        var other = Folder(Dates);
        rows.Show(other, null, null, true, true, false, false, true);
        rows.Arrive(other, Versions.Find(other, TestContext.Current.CancellationToken));
        Assert.Equal(0, rows.FoldedAway);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("1.1")]
    public void Nothing_that_a_filter_matches_is_hidden_in_a_closed_stack(string text)
    {
        var rows = Stacked(out var listing);
        var found = new NameFilter(text).Apply(listing)!;
        rows.Show(listing, found, null, false, true, true, false, true);
        Assert.Equal(found.Length, rows.Count);
        foreach (var index in found) Assert.True(rows.RowOf(listing[index].Name) >= 0);
    }

    [Fact]
    public void A_closed_stack_stands_for_the_one_file_shown_to_every_command()
    {
        var rows = Stacked(out _);
        GoTo(rows, "月結報告 v1.3.docx");
        rows.ToggleCurrent();
        var head = rows.RowOf("月結報告 v1.3.docx");
        // Copying names, and a menu or a drag at the marked row.
        foreach (var choice in (Choice[])[rows.Choose(), rows.ChooseAt(head), rows.ChooseLater(head).Value])
        {
            Assert.Equal(["月結報告 v1.3.docx"], choice.Items.Select(e => e.Name));
            Assert.Equal(0, choice.Hidden);
            Assert.Null(choice.SaysLeftOut);
        }
        // All marked and closed again: still the one shown, and the others are told of.
        rows.MarkStack();
        rows.SetStack(false);
        head = rows.RowOf("月結報告 v1.3.docx");
        foreach (var choice in (Choice[])[rows.Choose(), rows.ChooseAt(head)])
        {
            Assert.Equal(["月結報告 v1.3.docx"], choice.Items.Select(e => e.Name));
            Assert.Contains("另有 2 個", choice.SaysLeftOut, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Copying_dragging_and_the_menu_all_say_what_they_leave_out()
    {
        var rows = Stacked(out _);
        GoTo(rows, "月結報告 v1.3.docx");
        rows.ToggleCurrent();
        rows.MarkStack();
        rows.SetStack(false);
        var head = rows.RowOf("月結報告 v1.3.docx");
        var pane = new PaneNotes(() => { });
        const string hidden = "另有 2 個已選取但沒有顯示，這次沒有包含。";
        var copy = pane.Begin(rows.Choose());
        Assert.Equal(hidden, pane.Text);
        copy.Copied();
        Assert.Equal("已複製 1 個名稱到剪貼簿。" + hidden, pane.Text);
        var drag = pane.Begin(rows.ChooseLater(head).Value);
        Assert.Equal(hidden, pane.Text);
        drag.Drag(0);
        Assert.Equal(hidden + "有 1 個項目的名稱不能交給其他程式，沒有放進拖曳。", pane.Text);
        var menu = pane.Begin(rows.ChooseAt(head));
        Assert.Equal(hidden, pane.Text);
        menu.Menu(1);
        menu.Finish(null);
        Assert.Equal(hidden, pane.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheMenuTargetsTheHitRowEvenWhenTheCursorIsElsewhere(bool hasParent)
    {
        var rows = new ListRows();
        rows.Show(Folder(["leaf"]), null, null, true, hasParent, false, false, true, requireCurrent: true);
        Assert.Null(rows.CurrentEntry);
        var hit = ListRows.RowAt(1, 20 + rows.Parents * 17, 300, 20, 17, 0, false, 3, 100, rows.Rows);
        Assert.Equal(rows.Parents, hit);
        Assert.Equal("leaf", Assert.Single(rows.ChooseAt(hit).Items).Name);
        rows.MoveTo(hit);
        Assert.NotNull(rows.CurrentEntry);
        Assert.Empty(rows.ChooseAt(hit - 1).Items); // ".." or outside the list.
        Assert.Empty(rows.ChooseAt(rows.Rows).Items);
    }

    private static string Method(string source, string signature) =>
        System.Text.RegularExpressions.Regex.Replace(Source.Method(source, signature), @"\s+", " ");

    [Fact]
    public void EachCommandReportsTheSelectionBeforeWaitingAndKeepsItsOwnNotice()
    {
        var window = File.ReadAllText(Path.Combine(Source.App, "MainWindow.cs"));
        var commands = File.ReadAllText(Path.Combine(Source.App, "MainWindow.Commands.cs"));
        var copy = Method(commands, "private async Task Copy(");
        var drag = Method(window, "private async void Moved(");
        var menu = Method(window, "private async Task ShowMenu(");
        foreach (var method in new[] { copy, drag, menu })
        {
            var begin = method.IndexOf("pane.Describe(choice)", StringComparison.Ordinal);
            Assert.True(begin >= 0 && begin < method.IndexOf("await ", StringComparison.Ordinal));
            Assert.Contains("note.Finish(", method, StringComparison.Ordinal);
            Assert.DoesNotContain("pane.Note =", method, StringComparison.Ordinal);
        }
        Assert.Contains("note.Copied();", copy, StringComparison.Ordinal);
        Assert.Contains("note.Drag(data.Items.Count);", drag, StringComparison.Ordinal);
        Assert.Contains("note.Menu(names.Length);", menu, StringComparison.Ordinal);
        Assert.Contains("note.Finish(result);", menu, StringComparison.Ordinal);
        Assert.Contains("if (pane.RefuseMenu()) return; using var note = pane.Describe(choice);", menu, StringComparison.Ordinal);
        Assert.Contains("using var note = pane.Describe(choice);", copy, StringComparison.Ordinal);
        Assert.Contains("finally { note?.Dispose(); }", drag, StringComparison.Ordinal);
        Assert.Contains("if (visit == pane.Visit && !_hidden && !_closed) note.Finish(result);", menu, StringComparison.Ordinal);

        var press = Method(window, "private void Pressed(");
        Assert.Contains("var row = pane.List.RowAt(at); if (right && pane.List.IsEntryRow(row) && pane.RefuseMenu()) " +
            "{ _press.Cancel(); e.Handled = true; return; }", press, StringComparison.Ordinal);
        Assert.DoesNotContain("pane.List.CurrentEntry", press, StringComparison.Ordinal);
        Assert.Contains("IsEntryRow(int row) => row >= Parents && row < Rows;",
            File.ReadAllText(Path.Combine(Source.App, "FileList.cs")), StringComparison.Ordinal);
        Assert.Contains("!pane.ReadFailed && row >= 0 && (right || button.IsLeftButtonPressed)", press, StringComparison.Ordinal);
        var run = Method(commands, "private void Do(");
        Assert.Contains("command.Id == \"file.menu\" && _active.List.CurrentEntry is not null) _active.RefuseMenu();", run, StringComparison.Ordinal);
        Assert.Equal("清單讀取失敗，請重新整理後再開啟右鍵選單。", PaneReading.CannotMenu);
    }

    [Fact]
    public void BothEnterAndDoubleClickExplainARefusedFileOpenButStillAllowFolderNavigation()
    {
        var commands = File.ReadAllText(Path.Combine(Source.App, "MainWindow.Commands.cs"));
        var bindings = Method(commands, "private void BuildCommands(");
        Assert.Contains("On(\"file.open\", () => _active.OpenCurrent(), () => _active.Opening is " +
            "OpenTarget.Parent or OpenTarget.Folder or OpenTarget.File);", bindings, StringComparison.Ordinal);
        Assert.Contains("On(\"go.into\", () => _active.OpenCurrent(), () => _active.Opening is " +
            "OpenTarget.Parent or OpenTarget.Folder);", bindings, StringComparison.Ordinal);
        Assert.Contains("command.Id == \"file.open\" && _active.Opening == OpenTarget.Refused) " +
            "_active.Note = PaneReading.CannotOpen;", Method(commands, "private void Do("), StringComparison.Ordinal);
        var pane = File.ReadAllText(Path.Combine(Source.App, "PaneView.cs"));
        Assert.Contains("Opening => _reading.Open(List.Listing, List.OnParent, List.CurrentEntry);", pane, StringComparison.Ordinal);
        var open = Method(pane, "public async void OpenCurrent()");
        Assert.Contains("var target = Opening; if (target == OpenTarget.Parent) { Up(); return; }", open, StringComparison.Ordinal);
        var folder = open.IndexOf("if (target == OpenTarget.Folder)", StringComparison.Ordinal);
        var refusal = open.IndexOf("if (target == OpenTarget.Refused) { Note = PaneReading.CannotOpen; return; }", StringComparison.Ordinal);
        var launch = open.IndexOf("await Helper.Open(", StringComparison.Ordinal);
        Assert.True(0 <= folder && folder < refusal && refusal < launch);
        Assert.Equal("清單讀取失敗，請重新整理後再開啟檔案。", PaneReading.CannotOpen);
    }

    private static void GoTo(ListRows rows, string name) => rows.MoveTo(rows.RowOf(name));

    [Fact]
    public void Stacks_that_arrive_move_neither_the_cursor_nor_a_mark_out_of_sight()
    {
        var listing = Folder(Names);
        var rows = new ListRows();
        rows.Show(listing, null, "月結報告 v1.1.docx", true, true, false, false, true);
        rows.Marks.Add(rows.CurrentEntry!.Value);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.Equal("月結報告 v1.1.docx", rows.CurrentEntry!.Value.Name);
        Assert.True(rows.CurrentStack is { Open: true });
        Assert.Single(rows.Choose().Items);
        Assert.Null(rows.Arrive(Folder("x"), new VersionGroups([], [])));
    }

    [Fact]
    public void Opening_and_closing_a_stack_is_a_move_and_marking_it_marks_every_file()
    {
        var rows = Stacked(out _);
        GoTo(rows, "月結報告 v1.3.docx");
        var (moves, closed) = (rows.Moves, rows.Rows);
        Assert.True(rows.SetStack(true));
        Assert.True(rows.Moves > moves);
        Assert.Equal(closed + 2, rows.Rows);
        Assert.False(rows.SetStack(true));
        GoTo(rows, "月結報告 v1.1.docx");
        Assert.True(rows.SetStack(false));
        // The cursor goes to the file that stands for the stack.
        Assert.Equal("月結報告 v1.3.docx", rows.CurrentEntry!.Value.Name);
        Assert.Equal(3, rows.MarkStack());
        Assert.Equal(3, rows.Choose().Items.Length);
        Assert.Equal(3, rows.Sum().Files);
    }

    [Fact]
    public void Marks_that_a_closed_stack_hides_are_known_and_counted_again_after_a_change()
    {
        var rows = Stacked(out _);
        GoTo(rows, "月結報告 v1.3.docx");
        var stack = rows.CurrentStack!.Stack;
        Assert.False(rows.HidesMarks(stack));
        rows.MarkStack();
        Assert.False(rows.HidesMarks(stack));
        rows.SetStack(false);
        Assert.True(rows.HidesMarks(stack));
        Assert.Equal(2, rows.Choose().Hidden);
        rows.Marks.Clear();
        Assert.False(rows.HidesMarks(stack));
    }

    [Fact]
    public void A_file_that_was_only_folded_into_its_stack_is_not_gone()
    {
        var rows = Stacked(out var listing);
        var old = Enumerable.Range(0, listing.Count).Single(i => listing[i].Name == "月結報告 v1.1.docx");
        // A view that shows the old version alone, then everything again with the cursor put elsewhere.
        rows.Show(listing, [old], null, false, true, true, false, true);
        rows.MoveTo(1);
        rows.Show(listing, null, "乙.txt", false, true, false, false, true);
        Assert.True(rows.RowOf("月結報告 v1.1.docx") < 0);
        Assert.False(rows.ShowFirst(true, out var lost));
        Assert.False(lost);
        // One that is really gone is another matter.
        GoTo(rows, "丙.txt");
        rows.Show(Folder(Names[..4]), null, null, false, true, false, false, true);
        Assert.True(rows.ShowFirst(true, out lost));
        Assert.True(lost);
    }

    [Theory]
    // After a filter is taken off, and after "only the marked".
    [InlineData(true)]
    [InlineData(false)]
    public void What_was_seen_and_marked_is_not_folded_away_by_a_change_of_view(bool filtering)
    {
        var rows = Stacked(out var listing);
        var found = Enumerable.Range(0, listing.Count).Where(i => listing[i].Name.Contains("v1", StringComparison.Ordinal)).ToArray();
        rows.Show(listing, found, null, false, true, filtering, false, true);
        foreach (var entry in rows.Shown.ToArray()) rows.Marks.Add(entry);
        rows.Show(listing, null, null, false, true, filtering, false, true);
        Assert.True(rows.HasStacks);
        Assert.Equal(3, rows.Choose().Items.Length);
        Assert.Equal(0, rows.Choose().Hidden);
    }

    [Theory]
    // The pointer on a file below the stack, on an old version that the stack would take, and no pointer.
    [InlineData("乙.txt")]
    [InlineData("月結報告 v1.1.docx")]
    [InlineData(null)]
    public void Stacks_that_arrive_leave_the_row_under_the_pointer_where_it_is(string? pointedAt)
    {
        // Versions with Latin names sort before the Chinese ones everywhere, so that folding them moves what follows.
        string[] names = [.. Names.Select(n => n.Replace("月結報告", "report", StringComparison.Ordinal))];
        pointedAt = pointedAt?.Replace("月結報告", "report", StringComparison.Ordinal);
        var listing = Folder(names);
        var rows = new ListRows();
        rows.Show(listing, null, "丙.txt", true, true, false, false, true);
        var pointed = pointedAt is null ? -1 : rows.RowOf(pointedAt);
        var cursor = rows.Current;
        // Only a row below the stack moves when it folds; the old version itself opens its stack.
        var below = pointedAt != names[0];
        if (below) Assert.True(rows.RowOf(pointedAt ?? "丙.txt") > rows.RowOf(names[2]));
        const double offset = 30, height = 17;
        var after = rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken), offset, height, pointed, true);
        var (was, now, name) = pointedAt is null ? (cursor, rows.Current, "丙.txt") : (pointed, rows.RowOf(pointedAt), pointedAt);
        Assert.True(now >= 0);
        Assert.Equal(was * height - offset, now * height - after!.Value);
        if (below) Assert.NotEqual(offset, after.Value);
        Assert.Equal("丙.txt", rows.CurrentEntry!.Value.Name);
        Assert.Equal(name, rows.RowOf(name) is var row and >= 0 ? rows[row - rows.Parents].Name : null);
    }

    // A group that counts how often it is walked.
    private sealed class Counted(params int[] places) : IReadOnlyList<int>
    {
        public int Walks;
        public int Count => places.Length;
        public int this[int index] => places[index];
        public IEnumerator<int> GetEnumerator()
        {
            Walks++;
            return ((IEnumerable<int>)places).GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void A_suggestion_is_looked_up_and_not_searched_for_at_every_step()
    {
        const int pairs = 500;
        var listing = Folder([.. Enumerable.Range(0, pairs * 2).Select(i => $"f{i:D4}")]);
        var groups = Enumerable.Range(0, pairs).Select(i => new Counted(i * 2, i * 2 + 1)).ToArray();
        var rows = new ListRows();
        rows.Show(listing, null, null, true, false, false, false, true);
        rows.Arrive(listing, new VersionGroups([], groups));
        for (var row = 0; row < rows.Rows; row++)
        {
            rows.MoveTo(row);
            Assert.Equal((listing[row ^ 1].Name, 1), rows.Suggested);
        }
        // Once to make the look-up, and once for each of the two files that ask.
        Assert.Equal(pairs * 3, groups.Sum(g => g.Walks));
    }

    [Fact]
    public void A_double_click_opens_only_the_name_that_both_clicks_hit()
    {
        var listing = Folder("a", "b");
        var rows = new ListRows();
        rows.Show(listing, null, null, true, false, false, false, true);
        Assert.False(rows.OpensByClick(1, 1));
        Assert.True(rows.OpensByClick(1, 2));
        Assert.False(rows.OpensByClick(1, 3));
        rows.OpensByClick(1, 1);
        // The folder was read again and another file came under the pointer.
        rows.Show(Folder("a", "aa", "b"), null, null, false, false, false, false, true);
        Assert.False(rows.OpensByClick(1, 2));
        rows.OpensByClick(1, 1);
        rows.Show(Folder("a", "aa", "b"), null, null, true, false, false, false, true);
        Assert.False(rows.OpensByClick(1, 2));
        Assert.False(rows.OpensByClick(9, 2));
    }

    [Fact]
    public void A_choice_taken_at_a_press_is_that_of_the_press()
    {
        var rows = new ListRows();
        rows.Show(Folder("a", "b", "c"), null, null, true, false, false, false, true);
        rows.MoveTo(0);
        rows.MoveTo(1, true);
        var pressed = rows.ChooseLater(0);
        rows.Marks.Clear();
        rows.Marks.Toggle(new FileEntry("c", 1, 1, FileAttributes.Normal));
        rows.Show(Folder("c"), null, null, false, false, false, false, true);
        Assert.Equal(["a", "b"], pressed.Value.Items.Select(e => e.Name));
        Assert.Equal(["c"], rows.Choose().Items.Select(e => e.Name));
    }

    [Theory]
    // Full view: below the head, scrolled by one row.
    [InlineData(5, 10, false, -1)]
    [InlineData(5, 20, false, 1)]
    [InlineData(5, 37, false, 2)]
    [InlineData(400, 30, false, -1)]
    [InlineData(5, 500, false, -1)]
    // Brief view: columns of three, scrolled by one column.
    [InlineData(5, 20, true, 3)]
    [InlineData(105, 54, true, 8)]
    [InlineData(5, 71, true, -1)]
    public void A_point_is_a_row_or_none(double x, double y, bool brief, int row) =>
        Assert.Equal(row, ListRows.RowAt(x, y, 300, 20, 17, brief ? 100 : 17, brief, 3, 100, 10));
}

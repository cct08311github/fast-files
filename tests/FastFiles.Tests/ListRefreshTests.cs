using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class ListRefreshTests
{
    private static FileEntry Leaf(bool folder, string name = "leaf") =>
        new(name, folder ? 0 : 2, 1, folder ? FileAttributes.Directory : FileAttributes.Normal);

    private static Listing Read(params FileEntry[] entries) =>
        Listing.Create(entries, new SortOrder(SortColumn.Name, false), true);

    private static ListRows Start(Listing listing)
    {
        var rows = new ListRows();
        rows.Show(listing, null, null, true, false, false, false, true);
        return rows;
    }

    [Fact]
    public async Task A_sample_and_a_real_folder_with_case_variants_cannot_leave_an_unreachable_cache_entry()
    {
        var memory = new FolderMemory(2);
        var real = Listing.Create([Leaf(false, "branch")], default, true, folder: "Grove");
        var sample = Read(Leaf(false, "seed"));
        memory.Keep("Grove", real);
        memory.Keep("grove", sample);
        Assert.Equal("branch", memory.Find("Grove")![0].Name);
        memory.Forget("Grove");
        Assert.Null(memory.Find("grove"));
        Assert.Null(memory.Find("Grove"));

        // Replace the two colliding entries, fill the cache and force a real eviction.
        var token = TestContext.Current.CancellationToken;
        await Task.Run(() =>
        {
            memory.Keep("Grove", real);
            memory.Keep("grove", sample);
            memory.Keep("Grove", Read(Leaf(false, "bud")));
            memory.Keep("meadow", Read(Leaf(false, "grass")));
            Assert.Equal("bud", memory.Find("grove")![0].Name);
            memory.Keep("orchard", Read(Leaf(false, "fruit")));
            Assert.Null(memory.Find("meadow"));
            Assert.Equal("bud", memory.Find("Grove")![0].Name);
            Assert.Equal("fruit", memory.Find("orchard")![0].Name);
        }, token).WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    [Fact]
    public void A_cached_reading_is_only_for_the_exact_folder_that_was_read()
    {
        var memory = new FolderMemory(2);
        var upper = Listing.Create([Leaf(false, "branch")], default, true, folder: "Drive/Reports");
        var lower = Listing.Create([Leaf(false, "root")], default, true, folder: "Drive/reports");
        memory.Keep("Drive/Reports", upper);
        Assert.Null(memory.Find("Drive/reports"));
        memory.Keep("Drive/reports", lower);
        Assert.Equal("branch", memory.Find("Drive/Reports")![0].Name);
        Assert.Equal("root", memory.Find("Drive/reports")![0].Name);
        memory.Forget("Drive/reports");
        Assert.Null(memory.Find("Drive/reports"));
        Assert.NotNull(memory.Find("Drive/Reports"));
        memory.Keep("Drive/reports", upper);
        Assert.Null(memory.Find("Drive/reports"));
    }

    [Fact]
    public void A_late_reading_from_the_top_must_still_notice_a_lost_mark()
    {
        var rows = Start(Read(Leaf(false), Leaf(false, "branch")).AsEarlier());
        rows.Marks.Add(Leaf(false));
        rows.Show(Read(Leaf(false, "branch")), null, null, false, false, false, true, true);
        Assert.Equal(0, rows.Marks.Count);
        Assert.True(rows.ShowFirst(true, out var lost));
        Assert.True(lost);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Choosing_the_current_row_is_a_user_action_even_at_the_root(bool toggle)
    {
        var rows = Start(Read(Leaf(false)).AsEarlier());
        var moves = rows.Moves;
        if (toggle) rows.ToggleCurrent();
        else rows.MoveTo(0);
        Assert.True(rows.Moves > moves);
        var fromTop = CursorGuard.StartsAtTop(rows.Moves == moves, null, true);
        rows.Show(Read(Leaf(false, "branch")), null, null, false, false, false, fromTop, true);
        Assert.True(rows.ShowFirst(true, out var lost));
        Assert.True(lost);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_marking_gesture_cannot_turn_into_a_double_click(bool control)
    {
        var rows = Start(Read(Leaf(false)));
        Assert.False(rows.OpensByClick(0, 1));
        if (control) rows.ToggleCurrent();
        else rows.MoveTo(0, mark: true);
        Assert.False(rows.OpensByClick(0, 2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_remembered_name_never_selects_another_kind_after_the_previous_tab_was_cleared(bool folder)
    {
        var tabs = new TabSet([new PaneTab("root", default) { Current = "leaf", CurrentIsFolder = folder }]);
        Assert.True(tabs.Duplicate());
        var tab = tabs.Current;
        Assert.Equal(folder, tab.CurrentIsFolder);
        var rows = Start(Read(Leaf(false, "branch")));
        rows.Show(Read(), null, null, true, true, false, false, true);
        rows.Show(Read(Leaf(!folder)).AsEarlier(), null, tab.Current, false, true, false, false, true, expectedFolder: tab.CurrentIsFolder);
        Assert.Equal(-1, rows.Current);
        Assert.Empty(rows.Choose().Items);
        rows.Show(Read(Leaf(!folder)), null, tab.Current, false, true, false, false, true, expectedFolder: tab.CurrentIsFolder);
        Assert.Equal(-1, rows.Current);
        Assert.Empty(rows.Choose().Items);
        rows.Show(Read(Leaf(folder)), null, tab.Current, false, true, false, false, true, expectedFolder: tab.CurrentIsFolder);
        Assert.Equal(Leaf(folder), Assert.Single(rows.Choose().Items));
    }

    [Fact]
    public void Marking_on_the_second_click_cannot_open_or_drag_the_neighbour_that_moves_in()
    {
        var listing = Read(Leaf(false), Leaf(false, "branch"));
        var rows = Start(listing);
        rows.Marks.All(rows.Shown);
        rows.Show(listing, null, null, false, false, true, false, true, selectedOnly: true);
        Assert.False(rows.OpensByClick(0, 1));
        Assert.False(rows.OpensByClick(0, 2, marking: true));
        rows.ToggleCurrent();
        rows.UpdateSelection();
        Assert.Equal("leaf", rows.CurrentEntry?.Name);
        var press = new PressTracker<int>();
        press.Down(new Press<int>(1, "root", rows.ChooseLater(0), false), 0, 0, 1, marking: true);
        Assert.Null(press.Move(8, 0, true, "root"));
    }

    [Fact]
    public void A_reversed_timestamp_cannot_leave_the_old_head_folded_over_the_new_one()
    {
        var old = Leaf(false, "report v1.txt");
        var head = Leaf(false, "report v2.txt") with { Modified = 2 };
        var first = Read(old, head);
        var after = Read(old with { Modified = 3 }, head);
        var groups = Versions.Find(first, TestContext.Current.CancellationToken);
        Assert.Equal(head, first[Assert.Single(groups.Stacks).Shown]);
        var carried = StackView.Carry(groups, first, after);
        Assert.Empty(carried.Stacks);
        var fresh = Versions.Find(after, TestContext.Current.CancellationToken);
        Assert.Equal(old.Name, after[Assert.Single(fresh.Stacks).Shown].Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_different_kind_in_the_same_place_requires_another_choice(bool folder)
    {
        var rows = Start(Read(Leaf(folder)));
        Assert.False(rows.OpensByClick(0, 1));
        rows.Show(Read(Leaf(!folder)), null, null, false, false, false, false, true);
        Assert.False(rows.OpensByClick(0, 2));
        Assert.True(rows.ShowFirst(true, out var lost));
        Assert.True(lost);
        rows.MoveTo(0);
        Assert.False(rows.ShowFirst(true, out _));
    }

    [Fact]
    public void An_incomplete_reading_keeps_the_mark_but_never_applies_it_to_a_namesake_of_another_kind()
    {
        var one = Leaf(false);
        var rows = Start(Read(one));
        rows.ToggleCurrent();
        rows.Show(Read(Leaf(true)).AsEarlier(), null, null, false, false, false, false, true);
        Assert.Equal(1, rows.Marks.Count);
        Assert.Empty(rows.Choose().Items);
        Assert.Equal(1, rows.Choose().Hidden);
        Assert.Equal(0, rows.Sum().Folders);
        rows.Show(Read(one), null, null, false, false, false, false, true);
        Assert.Equal(one, Assert.Single(rows.Choose().Items));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_mark_waits_for_a_unique_name_while_a_folder_is_still_being_read(bool folder)
    {
        var chosen = Leaf(false);
        var rows = Start(Read(chosen));
        rows.ToggleCurrent();
        var earlier = Read(chosen, Leaf(folder)).AsEarlier();
        rows.Show(earlier, null, null, false, false, false, false, true);
        var pending = rows.ChooseLater(0);
        Assert.Equal(1, rows.Marks.Count);
        Assert.Empty(rows.Choose().Items);
        Assert.Equal(1, rows.Choose().Hidden);
        Assert.Equal(0, rows.Sum().Files + rows.Sum().Folders);
        rows.Show(Read(chosen), null, null, false, false, false, false, true);
        Assert.Empty(pending.Value.Items);
        Assert.Equal(chosen, Assert.Single(rows.Choose().Items));
        Assert.Equal(0, rows.Choose().Hidden);
    }

    [Fact]
    public void Grouping_cannot_move_a_cursor_to_another_row_with_the_same_name()
    {
        var listing = Read(Leaf(true), Leaf(false), Leaf(false, "bark_v1.txt"), Leaf(false, "bark_v2.txt"));
        var rows = Start(listing);
        rows.MoveTo(Array.IndexOf(listing.Entries.ToArray(), Leaf(false)));
        Assert.Equal(Leaf(false), rows.CurrentEntry);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.True(rows.HasStacks);
        Assert.Equal(Leaf(false), rows.CurrentEntry);
        rows.SetBrief(true);
        Assert.Equal(Leaf(false), rows.CurrentEntry);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_ambiguous_name_cannot_expand_a_selection_or_reach_the_menu(bool folder)
    {
        var rows = Start(Read(Leaf(false)));
        rows.ToggleCurrent();
        rows.Show(Read(Leaf(folder), Leaf(false)), null, null, false, false, false, false, true);
        Assert.Equal(2, rows.Rows);
        Assert.Empty(rows.Choose().Items);
        // The mark went with the name that became ambiguous: it is not counted as one that is only out of sight.
        Assert.Equal(0, rows.Choose().Hidden);
        Assert.Empty(rows.ChooseAt(0).Items);
        Assert.Empty(rows.ChooseLater(1).Value.Items);
        Assert.False(rows.OpensByClick(1, 1));
        Assert.False(rows.OpensByClick(1, 2));
        rows.Marks.All(rows.Shown);
        Assert.Equal(0, rows.Sum().Files + rows.Sum().Folders);
        Assert.Empty(rows.Choose().Items);
    }

    [Fact]
    public void A_requested_name_that_is_missing_cannot_leave_the_previous_file_ready_to_open()
    {
        var rows = Start(Read(Leaf(false)));
        rows.Show(Read(Leaf(false)), null, "missing", false, false, false, false, true);
        Assert.True(rows.ShowFirst(true, out var lost));
        Assert.True(lost);
    }

    [Fact]
    public void A_tab_waiting_for_the_rest_of_the_folder_does_not_lose_a_late_target()
    {
        var rows = Start(Read());
        rows.Show(Read(Leaf(false, "branch")).AsEarlier(), null, "leaf", false, true, false, false, true);
        Assert.Equal(-1, rows.Current);
        Assert.Empty(rows.Choose().Items);
        rows.Show(Read(Leaf(false), Leaf(false, "branch")), null, "leaf", false, true, false, false, true);
        Assert.Equal(Leaf(false), rows.CurrentEntry);
        Assert.False(rows.ShowFirst(true, out _));
    }

    [Fact]
    public void A_tab_waiting_for_a_name_still_notices_when_its_kind_changed()
    {
        var rows = Start(Read(Leaf(true)).AsEarlier());
        rows.Show(Read(Leaf(false)), null, "leaf", false, false, false, false, true);
        Assert.True(rows.ShowFirst(true, out var lost));
        Assert.True(lost);
    }

    [Fact]
    public void A_drag_cannot_outlive_the_last_tab_or_shift_by_a_gap_between_tabs()
    {
        Assert.Equal(1, TabSet.DragTarget([40], 1, 20));
        Assert.Equal(1, TabSet.DragTarget([40, 40], 0, 40));
    }

    [Fact]
    public void A_missing_search_result_stays_unselected_until_the_user_chooses_a_row()
    {
        var listing = Read(Leaf(false), Leaf(false, "branch"));
        var rows = Start(listing);
        rows.Show(listing, [0], "leaf", false, true, false, false, true, requireCurrent: true);
        Assert.Null(rows.CurrentEntry);
        Assert.False(rows.OnParent);
        Assert.Empty(rows.Choose().Items);
        rows.SetBrief(true);
        rows.Show(Read(Leaf(false, "branch")), null, null, false, true, false, false, true);
        Assert.Empty(rows.Choose().Items);
        Assert.False(rows.OnParent);
        rows.MoveTo(1);
        Assert.Equal("branch", Assert.Single(rows.Choose().Items).Name);
        rows.Show(listing, null, "leaf", false, true, false, false, true, requireCurrent: true);
        Assert.Equal("leaf", Assert.Single(rows.Choose().Items).Name);
    }

    [Fact]
    public void A_pending_search_drops_the_old_cursor_even_in_the_same_folder()
    {
        var listing = Read(Leaf(false), Leaf(false, "branch"));
        var rows = Start(listing);
        rows.Show(listing, null, null, false, true, false, false, true, requireCurrent: true);
        Assert.False(rows.OnParent);
        Assert.Null(rows.CurrentEntry);
        Assert.Empty(rows.Choose().Items);
        rows.Arrive(listing, Versions.Find(listing, TestContext.Current.CancellationToken));
        Assert.Empty(rows.Choose().Items);
    }

    [Fact]
    public void An_index_from_another_reading_cannot_redirect_a_mark_or_a_search()
    {
        var before = Read(Leaf(false), Leaf(false, "branch"));
        var rows = Start(before);
        rows.Marks.Add(Leaf(false));
        var after = Read(Leaf(false), Leaf(false, "root"));
        rows.Show(after, null, "leaf", false, true, false, false, true, requireCurrent: true, index: new RowIndex(before));
        Assert.Equal(Leaf(false), rows.CurrentEntry);
        Assert.Equal(Leaf(false), Assert.Single(rows.Choose().Items));
        rows.Show(Read(Leaf(false), Leaf(false)), null, "leaf", false, true, false, false, true,
            requireCurrent: true, index: new RowIndex(after));
        Assert.Null(rows.CurrentEntry);
        Assert.Empty(rows.Choose().Items);
        Assert.Equal(0, rows.Marks.Count);
    }

    [Fact]
    public void A_duplicate_on_the_first_reading_cannot_be_hidden_in_a_stack_or_marked_by_pattern()
    {
        const string name = "report v2.txt";
        var listing = Read(Leaf(false, name), Leaf(false, name), Leaf(false, "report v1.txt"));
        var rows = Start(listing);
        var group = new VersionStack([new(1, 0, 1, []), new(0, 0, 1, [])], false) { Firm = true };
        rows.Arrive(listing, new VersionGroups([group], []));
        Assert.Equal(3, rows.Count);
        Assert.Equal(0, rows.FoldedAway);
        rows.Marks.Match(rows.Shown, new Pattern("v2"), true);
        Assert.Equal(0, rows.Marks.Count);
        rows.Marks.Invert(rows.Shown);
        Assert.Equal("report v1.txt", Assert.Single(rows.Choose().Items).Name);
        var pressed = rows.ChooseLater(1);
        rows.Show(Read(Leaf(false, name)), null, null, false, false, false, false, true);
        Assert.Empty(pressed.Value.Items);
        Assert.Equal(name, Assert.Single(rows.ChooseAt(0).Items).Name);
    }

    [Fact]
    public void A_failure_to_regroup_gives_back_every_file_carried_from_the_old_stack()
    {
        var first = Read(Leaf(false, "report v1.txt"), Leaf(false, "report v2.txt"));
        var rows = Start(first);
        rows.MoveTo(rows.RowOf("report v2.txt"));
        rows.Arrive(first, Versions.Find(first, TestContext.Current.CancellationToken));
        Assert.Equal(1, rows.FoldedAway);
        var next = first.SortBy(new SortOrder(SortColumn.Name, true));
        rows.Show(next, null, null, false, false, false, false, true, index: new RowIndex(next));
        Assert.Equal(1, rows.FoldedAway);
        rows.Arrive(next, new VersionGroups([], []));
        Assert.Equal(0, rows.FoldedAway);
        Assert.Equal(next.Count, rows.Count);
        Assert.Equal("report v2.txt", rows.CurrentEntry!.Value.Name);
    }

    [Fact]
    public void The_selected_view_tracks_removal_restore_and_rereading_without_losing_its_text_filter()
    {
        var listing = Read(Leaf(false), Leaf(false, "branch"), Leaf(false, "root"));
        var rows = Start(listing);
        rows.Marks.All(rows.Shown);
        rows.Show(listing, [0, 1], null, false, false, true, false, true, selectedOnly: true);
        rows.Marks.Remember();
        rows.ToggleCurrent();
        rows.UpdateSelection();
        Assert.Equal("leaf", Assert.Single(rows.Shown).Name);
        rows.Marks.Recall();
        rows.UpdateSelection();
        Assert.Equal(["branch", "leaf"], rows.Shown.Select(e => e.Name));
        rows.Show(Read(Leaf(true), Leaf(false, "branch")), null, null, false, false, false, false, true, selectedOnly: true);
        Assert.Equal("branch", Assert.Single(rows.Shown).Name);
        Assert.Equal("branch", Assert.Single(rows.Choose().Items).Name);
    }

    [Fact]
    public void Only_a_locked_tab_at_the_limit_can_prevent_a_swap()
    {
        var tabs = new TabSet(Enumerable.Range(0, TabSet.Most).Select(i => new PaneTab("drive", default)));
        Assert.True(tabs.CanLeave);
        tabs.Current.Locked = true;
        Assert.False(tabs.CanLeave);
        Assert.True(tabs.Close(1));
        Assert.True(tabs.CanLeave);
    }
}

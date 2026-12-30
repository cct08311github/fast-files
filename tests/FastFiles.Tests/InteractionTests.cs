using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class InteractionTests
{
    private static FileEntry Named(string name) => new(name, 1, 0, FileAttributes.Normal);

    private static PressTracker<int> Pressed(out FileEntry item, bool right = false, int clicks = 1)
    {
        item = Named("甲.txt");
        var tracker = new PressTracker<int>();
        tracker.Down(new Press<int>(0, "D:\\a", new Lazy<Choice>(new Choice([item], 0)), right), 10, 10, clicks);
        return tracker;
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDFFF)]
    public void Names_that_cannot_be_sent_exactly_never_leave_the_window(int unit)
    {
        var name = $"葉{(char)unit}.txt";
        const string real = "葉\uFFFD.txt";
        Assert.Equal([real], SafeNames.Reachable([name, real]));
        Assert.False(CopyText.IsSafe(name));
        Assert.True(CopyText.IsSafe(real));
    }

    [Fact]
    public void A_drag_takes_what_was_pressed_also_after_the_list_was_sorted()
    {
        var tracker = Pressed(out var item);
        // The list is sorted now: whatever is in that row is not asked for.
        var drag = tracker.Move(10, 30, true, "D:\\a");
        Assert.Equal([item], drag!.Chosen.Value.Items);
        Assert.Null(tracker.Move(10, 50, true, "D:\\a"));
    }

    [Fact]
    public void No_drag_after_the_folder_changed() => Assert.Null(Pressed(out _).Move(10, 30, true, "D:\\b"));

    [Fact]
    public void A_shake_is_no_drag_and_five_units_are_a_shake()
    {
        var tracker = Pressed(out _);
        Assert.Null(tracker.Move(15, 15, true, "D:\\a"));
        Assert.NotNull(tracker.Move(16, 10, true, "D:\\a"));
    }

    [Fact]
    public void No_drag_without_a_button_after_the_capture_was_lost()
    {
        var tracker = Pressed(out _);
        Assert.Null(tracker.Move(10, 12, false, "D:\\a"));
        Assert.Null(tracker.Move(10, 40, true, "D:\\a"));
        tracker = Pressed(out _);
        tracker.Cancel();
        Assert.Null(tracker.Move(10, 40, true, "D:\\a"));
    }

    [Fact]
    public void The_second_press_of_a_double_click_drags_nothing() => Assert.Null(Pressed(out _, clicks: 2).Move(10, 40, true, "D:\\a"));

    [Fact]
    public void The_menu_is_for_the_pressed_item_in_its_own_folder()
    {
        Assert.Equal("甲.txt", Pressed(out _, right: true).Release(true, "D:\\a")!.Chosen.Value.Items[0].Name);
        Assert.Null(Pressed(out _, right: true).Release(true, "D:\\b"));
        Assert.Null(Pressed(out _).Release(true, "D:\\a"));
        Assert.Null(Pressed(out _, right: true).Move(10, 40, true, "D:\\a"));
    }

    [Fact]
    public void A_tab_is_dragged_only_from_six_units_away()
    {
        var drag = new DragStart();
        Assert.False(drag.Move(100, 0, true));
        drag.Down(10, 5);
        Assert.False(drag.Move(11, 5, true));
        Assert.True(drag.Move(40, 5, true));
        // Back near the start it is still a drag.
        Assert.True(drag.Move(11, 5, true));
        Assert.False(drag.Move(40, 5, false));
    }

    [Fact]
    public void One_press_that_passes_two_windows_counts_once()
    {
        var enter = new HeldKey();
        var (first, held) = (new object(), new object());
        Assert.False(enter.Down(first));
        Assert.False(enter.Down(first));
        Assert.True(enter.Down(held));
        Assert.True(enter.Down(held));
        enter.Up();
        Assert.False(enter.Down(held));
    }

    [Fact]
    public void A_held_key_is_one_press_until_it_is_let_go()
    {
        var enter = new HeldKey();
        Assert.False(enter.Down(new object()));
        // A box closes here; the repeats that follow are still the same press.
        Assert.True(enter.Down(new object()));
        Assert.True(enter.Down(new object()));
        enter.Up();
        Assert.False(enter.Down(new object()));
    }

    [Fact]
    public void The_first_command_after_the_item_vanished_only_shows_the_cursor()
    {
        var guard = new CursorGuard();
        Assert.False(guard.ShowFirst(true, out _));
        Assert.True(guard.ShowFirst(false, out var lost));
        Assert.False(lost);
        guard.Reread(itemGone: true, 0, 0);
        Assert.True(guard.ShowFirst(true, out lost));
        Assert.True(lost);
        Assert.False(guard.ShowFirst(true, out _));
        guard.Reread(false, marksBefore: 2, marksAfter: 0);
        Assert.True(guard.ShowFirst(true, out _));
        guard.Reread(false, 2, 1);
        Assert.False(guard.ShowFirst(true, out _));
        guard.Reread(true, 0, 0);
        guard.Chosen();
        Assert.False(guard.ShowFirst(true, out _));
    }

    [Fact]
    public void A_new_folder_that_was_not_touched_starts_at_the_top()
    {
        Assert.True(CursorGuard.StartsAtTop(untouched: true, wanted: null, newFolder: true));
        Assert.False(CursorGuard.StartsAtTop(false, null, true));
        Assert.False(CursorGuard.StartsAtTop(true, "a", true));
        Assert.False(CursorGuard.StartsAtTop(true, null, false));
        // A folder without "[..]" must not keep the row, or the list ends up in its middle.
        Assert.Equal(0, CursorGuard.Row(oldRow: 7, rows: 100, parents: 0, top: true, filtering: false, filtered: false));
        Assert.Equal(7, CursorGuard.Row(7, 100, 0, false, false, false));
        Assert.Equal(1, CursorGuard.Row(7, 100, 1, false, filtering: true, filtered: true));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    public void Text_and_marks_stand_on_whole_pixels(double scale)
    {
        var row = DevicePixels.Snap(17, scale);
        for (var i = 0; i < 40; i++)
        {
            var top = DevicePixels.Snap(20 + i * row - 3.3, scale);
            foreach (var height in (double[])[13.3, 14, 16.61, 17.29])
            {
                var y = DevicePixels.Centre(top, row, height, scale) * scale;
                Assert.Equal(Math.Round(y), y, 6);
                // And in the middle: no farther from it than the half pixel that rounding takes.
                Assert.InRange(Math.Abs(y - (top + (row - height) / 2) * scale), 0, 0.5 + 1e-6);
            }
        }
    }

    [Fact]
    public void A_redirected_folder_that_cannot_be_read_from_the_registry_is_asked_from_Windows()
    {
        var home = OperatingSystem.IsWindows() ? @"C:\Users\x" : "/home/x";
        var moved = OperatingSystem.IsWindows() ? @"D:\data\local" : "/data/local";
        var asked = 0;
        string Ask() { asked++; return moved; }
        Assert.Equal(home + Path.DirectorySeparatorChar + "L", LocalFolder.FromRegistry("%USERPROFILE%" + Path.DirectorySeparatorChar + "L", home, Ask));
        Assert.Equal(moved, LocalFolder.FromRegistry(moved, home, Ask));
        Assert.Equal(0, asked);
        Assert.Equal(moved, LocalFolder.FromRegistry("%HOMESHARE%\\x", home, Ask));
        Assert.Equal(1, asked);
        Assert.Null(LocalFolder.FromRegistry("%OTHER%", home, () => @"\\server\share"));
        Assert.Null(LocalFolder.FromRegistry("%OTHER%", home, () => ""));
        Assert.Null(LocalFolder.FromRegistry("relative", home, Ask));
    }

    [Fact]
    public void An_unreadable_settings_file_is_kept()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "settings.txt");
        // Larger than the program ever writes: it is there, and what it says cannot be told.
        var theirs = "background=off\n" + new string('x', Settings.MostBytes);
        File.WriteAllText(path, theirs);
        var file = new SettingsFile(path);
        _ = file.Load();
        Assert.True(file.Unreadable);
        Assert.False(file.Save(new Settings()));
        Assert.Equal(theirs, File.ReadAllText(path));
    }

    [Fact]
    public void Forgetting_says_when_a_file_is_left()
    {
        using var folder = new TempFolder();
        var path = Path.Combine(folder.Path, "state.txt");
        File.WriteAllText(path, "x");
        Assert.True(new StateStore(path).Forget());
        // Something in the way of the second file that cannot be removed like a file.
        Directory.CreateDirectory(path + ".bak");
        Assert.False(new StateStore(path).Forget());
    }

    [Fact]
    public void Names_that_turn_the_text_are_not_copied()
    {
        foreach (var c in "\u200E\u200F\u061C\u202A\u202E\u2066\u2069\n\u2028")
            Assert.False(CopyText.IsSafe($"a{c}b.txt"));
        Assert.True(CopyText.IsSafe("報告\u200D👨 v1.2.txt"));
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("ff-interaction-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}

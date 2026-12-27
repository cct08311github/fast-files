using System.Text;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class SavedWorkspacesTests
{
    private static readonly SavedTab Oak = new(@"C:\Canopy\oak", SortColumn.Extension, true, true);
    private static readonly SavedTab Pine = new(@"D:\林地\pine,=01", SortColumn.Modified, false, false);
    private static readonly Session Sample = new()
    {
        Left = new([Oak, Pine], 1, true),
        Right = new([Pine]),
        ActivePane = 1, Stacked = true,
        Window = new(27, 61, 975, 644, true), Theme = "dark",
    };

    [Fact]
    public async Task An_explicit_save_that_could_not_reach_disk_is_never_confirmed()
    {
        var directory = Directory.CreateTempSubdirectory("fastfiles-busy-");
        try
        {
            var path = Path.Combine(directory.FullName, "state.txt");
            Directory.CreateDirectory(path);
            var store = new StateStore(path);
            store.Load(out var state);
            Assert.Equal(StateRead.Busy, state);
            var text = (Sample with { Workspaces = SavedWorkspaces.Empty.Add("森林", Sample)! }).Write();
            Assert.False(await store.SaveAndCheck(text));
            Directory.Delete(path);
            Assert.True(await store.SaveAndCheck(text));
            Assert.Equal(text, File.ReadAllText(path));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task Forget_removes_named_views_backups_and_pending_writes_but_not_other_files()
    {
        var directory = Directory.CreateTempSubdirectory("fastfiles-workspace-");
        try
        {
            var path = Path.Combine(directory.FullName, "state.txt");
            var other = Path.Combine(directory.FullName, "state.txt.backup.notes");
            var store = new StateStore(path);
            var views = SavedWorkspaces.Empty.Add("冬青", Sample);
            Assert.NotNull(views);
            var text = new Session { Workspaces = views }.Write();
            File.WriteAllText(other, "notes");
            File.WriteAllText(path, text + "broken\n");
            store.Load(out var damaged);
            Assert.Equal(StateRead.Damaged, damaged);
            Assert.True(await store.SaveAndCheck(text));
            Assert.Equal(text + "broken\n", File.ReadAllText(path + ".bak"));
            var read = new StateStore(path).Load(out var state);
            Assert.Equal(StateRead.Read, state);
            Assert.Equal("冬青", Assert.Single(read.Workspaces.Items).Name);
            var pending = store.Save((Sample with { Workspaces = views }).Write());
            Assert.True(store.Forget());
            await pending;
            Assert.False(await store.SaveAndCheck(text));
            store.SaveNow(text);
            Assert.Equal(other, Assert.Single(Directory.GetFiles(directory.FullName)));
            Assert.Equal("notes", File.ReadAllText(other));
            var empty = new StateStore(path).Load(out var missing);
            Assert.Equal(StateRead.Missing, missing);
            Assert.Empty(empty.Workspaces.Items);
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_fresh_tab_visit_clears_old_marks_and_both_selection_memories_even_on_the_same_listing(bool cached)
    {
        var rows = new ListRows();
        var old = Listing.Create([new FileEntry("oak.bin", 4, 1, FileAttributes.Normal)], new(SortColumn.Name, false));
        rows.Show(old, null, "oak.bin", true, true, false, false, true);
        rows.ToggleCurrent();
        rows.Marks.Remember();
        rows.Marks.Clear();
        rows.Marks.Add(old[0]);
        Assert.True(rows.Marks.CanRecall && rows.Marks.CanRestore);
        Assert.Single(rows.Choose().Items);
        // ShowTab starts a new visit with a blank list before the first cached or freshly read page.
        rows.Show(Listing.Empty, null, null, true, true, false, false, true);
        var next = cached ? old : Listing.Create([new FileEntry("oak.bin", 22, 9, FileAttributes.Normal)], new(SortColumn.Name, false));
        rows.Show(next, null, null, false, true, false, true, true);
        Assert.False(rows.Marks.CanRecall);
        Assert.False(rows.Marks.CanRestore);
        Assert.Equal(0, rows.Marks.Count);
        Assert.True(rows.OnParent);
        Assert.Empty(rows.Choose().Items);
    }

    [Fact]
    public void Both_panes_survive_without_changing_the_current_session_or_saving_its_other_settings()
    {
        var blank = new Session().Write();
        Assert.DoesNotContain("workspace=", blank);
        SavedTab[] mutable = [Oak, Pine];
        var items = SavedWorkspaces.Empty.Add("樹木,=03", Sample with { Left = new(mutable, 1, true) });
        Assert.NotNull(items);
        mutable[1] = Oak;
        var text = new Session { Workspaces = items }.Write();
        Assert.StartsWith(blank, text);
        Assert.DoesNotContain("window=", text);
        Assert.DoesNotContain("theme=dark", text);
        var session = Session.Parse(text, out var understood);
        Assert.True(understood);
        Assert.Equal(text, session.Write());
        Assert.Empty(session.Left.Tabs);
        Assert.Empty(session.Right.Tabs);
        var view = Assert.Single(session.Workspaces.Items);
        Assert.Equal("樹木,=03", view.Name);
        Assert.Equal([Oak, Pine], view.Left.Tabs);
        Assert.Equal((1, true), (view.Left.Active, view.Left.Brief));
        Assert.Equal(Pine, Assert.Single(view.Right.Tabs));
        Assert.Equal((1, true), (view.ActivePane, view.Stacked));
        Assert.DoesNotContain("Canopy", view.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" a")]
    [InlineData("a ")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a\u202eb")]
    [InlineData("a\u200db")]
    [InlineData("a\u2028b")]
    [InlineData("a/leaf")]
    [InlineData("a\\leaf")]
    public void Unsafe_labels_are_never_written(string name) => Assert.Null(SavedWorkspaces.Empty.Add(name, Sample));

    [Fact]
    public void No_overwriting_or_removing_an_unrelated_entry()
    {
        var name = new string('a', 64);
        var first = SavedWorkspaces.Empty.Add(name, Sample)!;
        Assert.Null(first.Add(name.ToUpperInvariant(), Sample));
        Assert.Null(first.Add(name + "b", Sample));
        Assert.Null(first.Add("a\ud800", Sample));
        var second = first.Add("grove", Sample)!;
        var handle = Assert.Single(first.Items);
        Assert.Null(second.Remove(handle with { }));
        var result = second.Remove(handle)!;
        Assert.Equal("grove", Assert.Single(result.Items).Name);
        Assert.Null(result.Remove(handle));
        Assert.Same(SavedWorkspaces.Empty, result.Remove(result.Items[0]));
        Assert.Equal(2, second.Items.Length);
    }

    [Theory]
    [InlineData("left")]
    [InlineData("right")]
    [InlineData("missing tab")]
    [InlineData("missing folder")]
    [InlineData("hidden")]
    [InlineData("path")]
    [InlineData("sort")]
    [InlineData("negative")]
    [InlineData("out of range")]
    [InlineData("active")]
    [InlineData("count")]
    [InlineData("bytes")]
    public void A_bad_or_oversize_view_is_refused_as_a_whole(string error)
    {
        var path = @"C:\" + string.Join('\\', Enumerable.Repeat(new string('蘭', 200), 4));
        Assert.True(Session.CanRemember(path));
        var view = error switch
        {
            "left" => Sample with { Left = SavedPane.None },
            "right" => Sample with { Right = SavedPane.None },
            "missing tab" => Sample with { Right = new([null!]) },
            "missing folder" => Sample with { Right = new([Oak with { Folder = null! }]) },
            "hidden" => Sample with { Right = new([Oak with { Folder = "C:\\a\u202eb" }]) },
            "path" => Sample with { Right = new([Oak with { Folder = @"C:\..\oak" }]) },
            "sort" => Sample with { Left = new([Oak with { Column = (SortColumn)42 }]) },
            "negative" => Sample with { Left = Sample.Left with { Active = -1 } },
            "out of range" => Sample with { Left = Sample.Left with { Active = 2 } },
            "active" => Sample with { ActivePane = 2 },
            "count" => Sample with { Left = new(Enumerable.Repeat(Oak, TabSet.Most + 1).ToArray()) },
            "bytes" => Sample with { Right = new(Enumerable.Repeat(Oak with { Folder = path }, TabSet.Most).ToArray()) },
            _ => throw new ArgumentOutOfRangeException(nameof(error)),
        };
        Assert.Null(SavedWorkspaces.Empty.Add("test", view));
    }

    [Fact]
    public void A_full_list_leaves_the_current_tab_allowances_unchanged()
    {
        var list = SavedWorkspaces.Empty;
        for (var i = 0; i < SavedWorkspaces.Maximum; i++)
            list = Assert.IsType<SavedWorkspaces>(list.Add($"森{i}", Sample));
        Assert.Null(list.Add("Extra", Sample));
        var path = @"C:\" + string.Join('\\', Enumerable.Repeat(new string('花', 200), 4));
        var pane = new SavedPane(Enumerable.Repeat(Oak with { Folder = path }, TabSet.Most).ToArray(), TabSet.Most - 1);
        var current = Sample with { Left = pane, Right = pane };
        var text = (current with { Workspaces = list }).Write();
        Assert.StartsWith(current.Write(), text);
        Assert.True(Encoding.UTF8.GetByteCount(text) < Session.MostBytes);
        var parsed = Session.Parse(text, out bool valid);
        Assert.True(valid);
        Assert.Equal(SavedWorkspaces.Maximum, parsed.Workspaces.Items.Length);
        Assert.Equal(text, parsed.Write());
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("partial")]
    [InlineData("extra")]
    [InlineData("nested")]
    [InlineData("bad direction")]
    [InlineData("bad lock")]
    [InlineData("active")]
    [InlineData("line break")]
    public void Damage_marks_the_state_for_backup_without_opening_any_workspace(string damage)
    {
        var text = SavedWorkspaces.Empty.Add("Grove", Sample)!.Lines;
        var other = SavedWorkspaces.Empty.Add("Hill", Sample)!.Lines;
        var bad = damage switch
        {
            "duplicate" => text,
            "partial" => other[..^3] + "\n",
            "extra" => other.Replace("Hill", "Hill\t\t"),
            "nested" => other.TrimEnd('\n') + text.Replace('\n', '\t') + "\n",
            "bad direction" => other.Replace("desc,", "side,"),
            "bad lock" => other.Replace("locked,", "odd,"),
            "active" => other.Replace("left.active=1", "left.active=4"),
            "line break" => other.Replace("Hill", "Hi\rll"),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
        var loaded = Session.Parse(new Session().Write() + text + bad, out bool valid);
        Assert.False(valid);
        Assert.Equal("Grove", Assert.Single(loaded.Workspaces.Items).Name);
        Assert.Empty(loaded.Left.Tabs);
        Assert.Empty(loaded.Right.Tabs);
    }
}

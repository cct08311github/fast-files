using System.Reflection;
using System.Text.Json;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class CommandTests
{
    [Theory]
    [InlineData("NumPad0")]
    [InlineData("NumPad9")]
    [InlineData("Decimal")]
    [InlineData("Separator")]
    public void Numeric_input_stays_with_the_filter_even_when_shift_is_down(string name)
    {
        var map = new Keymap(new Dictionary<string, string[]> { ["tab.new"] = [name, "Shift+" + name, "Ctrl+" + name] });
        Assert.True(new KeyChord(KeyMods.None, name).Types);
        Assert.True(new KeyChord(KeyMods.Shift, name).Types);
        Assert.Equal([new KeyChord(KeyMods.Ctrl, name)], map.KeysOf("tab.new"));
    }

    [Fact]
    public void An_invalid_key_entry_cannot_stop_the_other_commands_from_loading()
    {
        Assert.Null(KeyChord.Parse(null!));
        var map = new Keymap(new Dictionary<string, string[]> { ["tab.new"] = [null!, "", "  ", "Ctrl+Y"], ["file.copy"] = null! });
        Assert.Equal([new KeyChord(KeyMods.Ctrl, "Y")], map.KeysOf("tab.new"));
        Assert.Empty(map.KeysOf("file.copy"));
        Assert.NotEmpty(map.KeysOf("go.refresh"));
    }

    /// <summary>The names are read from the screen system's own library, so that the test project needs no package.</summary>
    [Fact]
    public void EveryDefaultKeyIsAKeyOfTheScreenSystem()
    {
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        // The build says where the packages are, and the lock file of the program which version it uses.
        packages = typeof(Source).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "NuGetPackageRoot")?.Value is { Length: > 0 } root ? root : packages;
        using var locked = JsonDocument.Parse(File.ReadAllText(Path.Combine(Source.App, "packages.lock.json")));
        var version = locked.RootElement.GetProperty("dependencies").GetProperty("net10.0").GetProperty("Avalonia")
            .GetProperty("resolved").GetString()!;
        using var file = File.OpenRead(Path.Combine(packages, "avalonia", version, "lib", "net10.0", "Avalonia.Base.dll"));
        using var image = new PEReader(file);
        var data = image.GetMetadataReader();
        var keys = data.TypeDefinitions.Select(data.GetTypeDefinition)
            .Single(t => data.GetString(t.Name) == "Key" && data.GetString(t.Namespace) == "Avalonia.Input")
            .GetFields().Select(f => data.GetString(data.GetFieldDefinition(f).Name)).ToHashSet();
        Assert.Contains("Return", keys);
        foreach (var command in Commands.All)
            foreach (var key in command.Keys)
                Assert.Contains(KeyChord.Parse(key)!.Value.Key, keys);
    }

    [Theory]
    [InlineData("Ctrl+A", true)]
    [InlineData("Back", true)]
    [InlineData("Delete", true)]
    [InlineData("Space", true)]
    [InlineData("Ctrl+Add", false)]
    [InlineData("F8", false)]
    [InlineData("Alt+Up", false)]
    [InlineData("Ctrl+PageUp", false)]
    public void OnlyKeysThatEditTextGiveWayToIt(string key, bool gives) => Assert.Equal(gives, KeyChord.Parse(key)!.Value.GivesWayToText);

    [Theory]
    [InlineData("Apps")]
    [InlineData("Shift+F10")]
    public void Menu_keys_belong_to_the_list_even_while_filtering_unless_unassigned(string key)
    {
        var chord = KeyChord.Parse(key)!.Value;
        Assert.False(chord.GivesWayToText);
        Assert.Equal("file.menu", new Keymap().Find(chord)?.Id);
        var unbound = new Keymap(new Dictionary<string, string[]> { ["file.menu"] = [] });
        Assert.Null(unbound.Find(chord));
    }

    [Fact]
    public void EveryDefaultKeyIsUnderstoodAndNoneIsTakenTwice()
    {
        foreach (var command in Commands.All)
        {
            Assert.Contains(command.Group, Commands.Groups);
            foreach (var key in command.Keys)
            {
                var chord = KeyChord.Parse(key);
                Assert.NotNull(chord);
                Assert.False(chord.Value.Types, key);
            }
        }
        Assert.Empty(new Keymap().Conflicts);
        Assert.Equal(Commands.All.Length, Commands.All.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public void EveryNumberPadKeyHasAnotherKey()
    {
        var map = new Keymap();
        foreach (var command in Commands.All)
        {
            var keys = map.KeysOf(command.Id);
            if (keys.Any(k => k.IsNumberPad)) Assert.Contains(keys, k => !k.IsNumberPad);
        }
    }

    [Fact]
    public void ChangedKeysReplaceAndConflictsAreReported()
    {
        var map = new Keymap(new Dictionary<string, string[]> { ["go.refresh"] = ["F5"], ["tab.new"] = ["a", "Shift+B", "nonsense+X", "Ctrl+Y"] });
        Assert.Null(map.Find(new KeyChord(KeyMods.Ctrl, "R")));
        // F5 already belongs to copying, which comes first.
        Assert.Equal((new KeyChord(KeyMods.None, "F5"), "file.copy", "go.refresh"), Assert.Single(map.Conflicts));
        // Keys that type are never commands.
        Assert.Equal([new KeyChord(KeyMods.Ctrl, "Y")], map.KeysOf("tab.new"));
    }

    [Theory]
    [InlineData("Ctrl+")]
    [InlineData("Ctrl")]
    [InlineData("Ctrl+Ctrl+A")]
    [InlineData("Win+A")]
    public void DamagedKeysAreRefused(string text) => Assert.Null(KeyChord.Parse(text));

    [Fact]
    public void TypingKeysAreKnown()
    {
        Assert.True(new KeyChord(KeyMods.Shift, "A").Types);
        Assert.True(new KeyChord(KeyMods.None, "D1").Types);
        Assert.False(new KeyChord(KeyMods.None, "Add").Types);
        Assert.False(new KeyChord(KeyMods.None, "F1").Types);
    }
}

public sealed class DevicePixelTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void RowsAndLinesFallOnWholePixels(double scale)
    {
        foreach (var height in (double[])[17, 24])
        {
            var row = DevicePixels.Snap(height, scale) * scale;
            Assert.Equal(Math.Round(row), row, 9);
            Assert.InRange(Math.Abs(row - height * scale), 0, 0.5 + 1e-9);
        }
        var line = DevicePixels.Line(scale) * scale;
        Assert.Equal(Math.Round(line), line, 9);
        Assert.Equal(Math.Max(1, Math.Floor(scale)), line, 9);
    }
}

public sealed class RememberSettingTests
{
    [Fact]
    public void RememberingIsOnUnlessSaidOtherwise()
    {
        Assert.True(Settings.Parse("background=on").Remember);
        Assert.False(Settings.Parse(new Settings(Remember: false).Write()).Remember);
    }
}

public sealed class MarkTests
{
    private static FileEntry File_(string name, long size = 1) => new(name, size, 0, FileAttributes.Normal);
    private static FileEntry Folder(string name) => new(name, 0, 0, FileAttributes.Directory);

    private static readonly FileEntry[] Entries =
        [Folder("子資料夾"), File_("報告.pdf"), File_("報告.DOCX"), File_("合約.Pdf"), File_("note")];

    private static string[] Marked(MarkSet s) => [.. Entries.Where(e => s.Contains(e.Name)).Select(e => e.Name)];

    private static Listing Read(bool complete, string? problem, params FileEntry[] entries) =>
        Listing.Create(entries, default, complete, problem);

    [Fact]
    public void PatternsChooseFilesOnly()
    {
        var s = new MarkSet();
        s.Match(Entries, new Pattern("*.pdf; *.doc?"), true);
        Assert.Equal(["報告.pdf", "報告.DOCX", "合約.Pdf"], Marked(s));
        s.Match(Entries, new Pattern("合約"), false);
        Assert.Equal(["報告.pdf", "報告.DOCX"], Marked(s));
        Assert.True(new Pattern("*.*").Matches("note"));
        Assert.True(new Pattern(" ; ").IsEmpty);
    }

    [Fact]
    public void HiddenMarksAreNeverChosenAndTheCursorDoesNotStandIn()
    {
        var s = new MarkSet();
        s.Add(Entries[1]);
        s.Add(Entries[2]);
        var shown = new[] { Entries[2], Entries[4] };
        var choice = s.Choose(shown, Entries[4]);
        Assert.Equal(["報告.DOCX"], choice.Items.Select(e => e.Name));
        Assert.Equal(1, choice.Hidden);
        var none = s.Choose([Entries[4]], Entries[4]);
        Assert.Empty(none.Items);
        Assert.Equal(2, none.Hidden);
        // Without marks the cursor is meant.
        Assert.Equal(["note"], new MarkSet().Choose(shown, Entries[4]).Items.Select(e => e.Name));
    }

    [Fact]
    public void AMenuOnAnUnmarkedRowIsAboutThatRowOnly()
    {
        var s = new MarkSet();
        s.Add(Entries[1]);
        Assert.Equal(["note"], s.ChooseAt(Entries, Entries[4]).Items.Select(e => e.Name));
        Assert.Equal(["報告.pdf"], s.ChooseAt(Entries, Entries[1]).Items.Select(e => e.Name));
        Assert.Equal(1, s.Count);
    }

    [Fact]
    public void OnlyAFullReadingDropsWhatIsGoneOrHasChangedItsKind()
    {
        var s = new MarkSet();
        s.All(Entries);
        s.Remember();
        FileEntry[] now = [Entries[0], File_("報告.pdf", 999), Folder("note")];
        s.Reconcile(Read(false, null, now));
        s.Reconcile(Read(true, "讀取失敗", now));
        Assert.Equal(5, s.Count);
        s.Reconcile(Read(true, null, now));
        // A changed size keeps the mark; a file that became a folder and names that are gone lose it.
        Assert.Equal(2, s.Count);
        Assert.False(s.Contains("note"));
        s.Clear();
        s.Recall();
        Assert.Equal(2, s.Count);
    }

    [Fact]
    public void EveryClearingCanBeRestoredAndTheRememberedSlotIsItsOwn()
    {
        var s = new MarkSet();
        s.SameEnding(Entries, Entries[1]);
        s.Remember();
        s.Invert(Entries);
        Assert.Equal(["報告.DOCX", "note"], Marked(s));
        s.Clear();
        s.Clear();
        s.Restore();
        Assert.Equal(["報告.DOCX", "note"], Marked(s));
        s.Recall();
        Assert.Equal(["報告.pdf", "合約.Pdf"], Marked(s));
        s.Restore();
        Assert.Equal(["報告.DOCX", "note"], Marked(s));
        s.All(Entries);
        Assert.Equal(Entries.Length, s.Count);
        s.Forget();
        s.Restore();
        s.Recall();
        Assert.Equal(0, s.Count);
    }

    [Theory]
    [InlineData("一般名稱.txt", true)]
    [InlineData("turned\u202Efdp.exe", false)]
    [InlineData("two\nlines", false)]
    [InlineData("two\u2028lines", false)]
    [InlineData("bell\u0007", false)]
    public void NamesThatCouldActWhenPastedAreRefused(string name, bool safe) => Assert.Equal(safe, CopyText.IsSafe(name));
}

public sealed class StateStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastfiles-store-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string State_ => Path.Combine(_folder, "state.txt");

    private static string State(bool stacked) => new Session { Stacked = stacked }.Write();

    [Fact]
    public async Task AFileThatIsNotUnderstoodIsKeptOnceBeforeItIsReplaced()
    {
        File.WriteAllText(State_, "something of another version");
        var store = new StateStore(State_);
        store.Load(out var result);
        Assert.Equal(StateRead.Damaged, result);
        await store.Save(State(true));
        await store.Save(State(false));
        Assert.Equal("something of another version", File.ReadAllText(State_ + ".bak"));
        Assert.Equal(State(false), File.ReadAllText(State_));
    }

    [Fact]
    public async Task AMissingFileMakesNoCopy()
    {
        var store = new StateStore(State_);
        store.Load(out var result);
        Assert.Equal(StateRead.Missing, result);
        await store.Save(State(true));
        Assert.False(File.Exists(State_ + ".bak"));
    }

    [Fact]
    public async Task NothingIsWrittenWhileTheFileCannotBeRead()
    {
        // A folder in the place of the file cannot be read, like a file that another program holds.
        Directory.CreateDirectory(State_);
        var store = new StateStore(State_);
        store.Load(out var result);
        Assert.Equal(StateRead.Busy, result);
        await store.Save(State(true));
        Assert.True(Directory.Exists(State_));
        Directory.Delete(State_);
        File.WriteAllText(State_, State(false));
        // Now it can be read: the next write keeps it and goes ahead.
        await store.Save(State(true));
        Assert.Equal(State(true), File.ReadAllText(State_));
        Assert.Equal(State(false), File.ReadAllText(State_ + ".bak"));
    }

    [Fact]
    public void AnOlderStateNeverLandsOnANewerOne()
    {
        var store = new StateStore(State_);
        store.SaveNow(State(true));
        // A write that was asked for before the last one and only runs now.
        store.Write(State(false), 0);
        Assert.Equal(State(true), File.ReadAllText(State_));
    }

    [Fact]
    public void ForgettingRemovesEverythingOfOursAndNothingElse()
    {
        var mine = State_ + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var young = State_ + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var other = Path.Combine(_folder, "state.txt.notes.tmp");
        foreach (var path in (string[])[State_, State_ + ".bak", mine, young, other]) File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(mine, DateTime.UtcNow.AddDays(-2));
        Directory.CreateDirectory(State_ + "." + new string('a', 32) + ".tmp");
        var store = new StateStore(State_);
        store.Clean(TimeSpan.FromDays(1));
        Assert.False(File.Exists(mine));
        Assert.True(File.Exists(young));
        store.Forget();
        store.SaveNow(State(true));
        Assert.Equal(["state.txt." + new string('a', 32) + ".tmp", "state.txt.notes.tmp"],
            Directory.GetFileSystemEntries(_folder).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal));
    }
}

public sealed class TabTests
{
    private static TabSet Set(params string[] folders) => new(folders.Select(f => new PaneTab(f, default)));

    [Fact]
    public void DuplicateCloseMoveAndStep()
    {
        var tabs = Set("a", "b");
        tabs.Current.Locked = true;
        Assert.True(tabs.Duplicate());
        Assert.False(tabs.Current.Locked);
        Assert.Equal(["a", "a", "b"], tabs.Tabs.Select(t => t.Folder));
        Assert.False(tabs.Close(0));
        Assert.True(tabs.Close(1));
        Assert.Equal("b", tabs.Current.Folder);
        Assert.Equal(0, tabs.Around(1));
        tabs.Select(tabs.Around(1));
        tabs.Select(tabs.Around(-1));
        Assert.Equal("b", tabs.Current.Folder);
        tabs.Move(1, 0);
        Assert.Equal((0, "b"), (tabs.Active, tabs.Current.Folder));
        Assert.False(Set("x").Close(0));
    }

    [Fact]
    public void ALockedTabKeepsItsFolderAndHistoryWhenGoingBack()
    {
        var tabs = Set("now");
        tabs.Current.History.Visit("before");
        tabs.Current.Locked = true;
        Assert.Equal("before", tabs.Travel(true, "now"));
        Assert.Equal(2, tabs.Tabs.Count);
        Assert.True(tabs.Current.History.CanGoForward);
        Assert.True(tabs.Tabs[0].History.CanGoBack);
        Assert.Equal(["before"], tabs.Tabs[0].History.Earlier);
        Assert.False(tabs.Tabs[0].History.CanGoForward);
        // Nothing to go to makes no new tab.
        tabs.Select(0);
        Assert.Null(tabs.Travel(false, "now"));
        Assert.Equal(2, tabs.Tabs.Count);
    }

    [Fact]
    public void ADraggedTabDoesNotSwapBackAndForth()
    {
        double[] widths = [40, 200];
        // Just over the wide neighbour: after a swap the narrow tab would not be under the pointer, so it waits.
        Assert.Equal(0, TabSet.DragTarget(widths, 0, 60));
        Assert.Equal(1, TabSet.DragTarget(widths, 0, 220));
        // And once there, the same place does not move it back.
        Assert.Equal(1, TabSet.DragTarget([200, 40], 1, 220));
        Assert.Equal(0, TabSet.DragTarget([200, 40], 1, 20));
    }

    [Fact]
    public void ThereIsALimit()
    {
        var tabs = new TabSet(Enumerable.Range(0, 5000).Select(i => new PaneTab($"{i}", default)), 4999);
        Assert.Equal((TabSet.Most, TabSet.Most - 1), (tabs.Tabs.Count, tabs.Active));
        Assert.False(tabs.Duplicate());
    }

    [Fact]
    public void BackAndForward()
    {
        var history = new History();
        history.Visit("a");
        history.Visit("b");
        Assert.Equal("b", history.Back("c"));
        Assert.Equal("c", history.Forward("b"));
        Assert.Equal("b", history.Back("c"));
        history.Visit("b");
        Assert.False(history.CanGoForward);
    }

    [Theory]
    [InlineData(@"C:\", "C:")]
    [InlineData(@"C:\工作\合約", "合約")]
    [InlineData(@"\\server\share", @"\\server\share")]
    [InlineData(@"\\server\share\部門", "部門")]
    [InlineData("/", "/")]
    public void TitlesAreTheLastPart(string folder, string title) => Assert.Equal(title, PaneTab.Title(folder));
}

public sealed class SessionTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastfiles-session-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static readonly Session Sample = new()
    {
        Window = new WindowPlace(10, -5, 1200, 800, true), Widths = [40, 80, 120, 30], Comfortable = true, Stacked = true, Theme = "dark", ActivePane = 1,
        Left = new SavedPane([new(@"C:\工作,甲", SortColumn.Modified, true, true), new(@"\\server\share\部門", SortColumn.Unsorted, false, false)], 1, true),
        Right = new SavedPane([new(@"D:\", SortColumn.Extension, false, false)]),
    };

    [Fact]
    public void An_unpaired_surrogate_is_never_saved_as_another_folder()
    {
        const string invalid = "C:\\卷\uD800", valid = "C:\\卷\uFFFD";
        Assert.False(Session.CanRemember(invalid));
        Assert.True(Session.CanRemember(valid));
        var session = new Session { Left = new SavedPane([new(invalid, SortColumn.Name, false, false), new(valid, SortColumn.Name, false, false)]) };
        var text = session.Write();
        Assert.DoesNotContain(invalid, text, StringComparison.Ordinal);
        Assert.Equal(valid, Assert.Single(Session.Parse(text).Left.Tabs).Folder);
        var file = Path.Combine(_folder, "state.txt");
        Assert.True(Settings.TryWrite(file, text));
        Assert.False(Settings.TryWrite(file, invalid));
        Assert.Equal(text, File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_invalid_byte_cannot_restore_a_different_tab(bool bom)
    {
        var file = Path.Combine(_folder, "state.txt");
        var prefix = "fastfiles-state=1\nleft.tab=name,asc,free,C:\\map"u8;
        byte[] bytes = [.. (bom ? System.Text.Encoding.UTF8.GetPreamble() : []), .. prefix, 0xFF, 0x0A];
        File.WriteAllBytes(file, bytes);
        var store = new StateStore(file);
        Assert.Empty(store.Load(out var result).Left.Tabs);
        Assert.Equal(StateRead.Damaged, result);
        store.SaveNow(Sample.Write());
        Assert.Equal(bytes, File.ReadAllBytes(file + ".bak"));
    }

    [Fact]
    public void A_valid_UTF8_preamble_is_recognised()
    {
        var file = Path.Combine(_folder, "state.txt");
        File.WriteAllText(file, Sample.Write(), System.Text.Encoding.UTF8);
        var session = new StateStore(file).Load(out var result);
        Assert.Equal(StateRead.Read, result);
        Assert.Equal(Sample.Write(), session.Write());
    }

    [Fact]
    public void WhatIsWrittenIsReadBack()
    {
        var file = Path.Combine(_folder, "state.txt");
        Assert.True(Settings.TryWrite(file, Sample.Write()));
        var read = new StateStore(file).Load(out var result);
        Assert.Equal(StateRead.Read, result);
        Assert.Equal(Sample.Write(), read.Write());
        Assert.Equal(Sample.Left.Tabs, read.Left.Tabs);
        Assert.Equal((1, true), (read.Left.Active, read.Left.Brief));
    }

    [Theory]
    [InlineData(@"\\?\C:\x")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData("//?/C:/x")]
    [InlineData(@"\??\C:\x")]
    [InlineData(@"\\server@80\share")]
    [InlineData(@"\\server@SSL\DavWWWRoot")]
    [InlineData("http://example/x")]
    [InlineData(@"C:relative")]
    [InlineData("relative")]
    [InlineData(@"C:\a\..\b")]
    [InlineData(@"C:\a.\b")]
    [InlineData(@"C:\a \b")]
    [InlineData("C:\\a\u0001b")]
    [InlineData(@"\\server")]
    [InlineData("")]
    public void HostilePathsAreNotKept(string path)
    {
        Assert.False(Session.CanRemember(path));
        Assert.Empty(Session.Parse($"fastfiles-state=1\nleft.tab=name,asc,free,{path}\n").Left.Tabs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("fastfiles-state=2\nleft.tab=name,asc,free,C:\\a")]
    [InlineData("fastfiles-state=1\nwindow=a,b,c,d,e\nwidths=1,1,1,1\nleft.tab=name\nleft.tab=bad,asc,free,C:\\a\nactive=7\n\0\0=\0\nleft.active=1e99")]
    public void DamagedContentGivesTheUsualChoice(string text)
    {
        Assert.Equal(new Session().Write(), Session.Parse(text, out var understood).Write());
        Assert.False(understood);
    }

    [Fact]
    public void ThousandsOfTabsAndOversizedFilesAreCut()
    {
        var many = "fastfiles-state=1\n" + string.Concat(Enumerable.Repeat("left.tab=name,asc,free,C:\\a\n", 3000));
        Assert.Equal(TabSet.Most, Session.Parse(many).Left.Tabs.Count);
        var file = Path.Combine(_folder, "large");
        File.WriteAllText(file, many + new string('x', Session.MostBytes));
        Assert.Empty(new StateStore(file).Load(out var result).Left.Tabs);
        Assert.Equal(StateRead.Damaged, result);
        // Long paths in many tabs never make a file that is too large to be read again.
        var long_ = new SavedPane([.. Enumerable.Repeat(new SavedTab(@"C:\" + new string('長', 1000), SortColumn.Name, false, false), 50)], 49);
        var written = new Session { Left = long_, Right = long_ }.Write();
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(written) <= Session.MostBytes);
        Assert.NotEmpty(Session.Parse(written).Right.Tabs);
    }

    [Fact]
    public void TheWindowComesBackOnlyOntoAScreen()
    {
        (int, int, int, int, double)[] screens = [(0, 0, 1920, 1040, 1.0)];
        Assert.NotNull(new WindowPlace(100, 100, 800, 600, false).Fit(screens));
        Assert.Null(new WindowPlace(3000, 100, 800, 600, false).Fit(screens));
        Assert.Null(new WindowPlace(100, -200, 800, 600, false).Fit(screens));
        Assert.Equal(1040, new WindowPlace(0, 0, 4000, 3000, false).Fit(screens)!.Value.Height);
    }

    [Fact]
    public void UnsortedKeepsTheOrderWithFoldersFirst()
    {
        var listing = Listing.Create([new("b", 0, 0, default), new("z", 0, 0, FileAttributes.Directory), new("a", 0, 0, default)],
            new SortOrder(SortColumn.Unsorted, false), true);
        Assert.Equal(["z", "b", "a"], listing.Entries.ToArray().Select(e => e.Name));
    }
}

using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>What each command of <see cref="Commands"/> does, and the menus and bars that offer them.</summary>
internal sealed partial class MainWindow
{
    private readonly Keymap _keymap = new();
    private readonly Dictionary<(KeyModifiers, Key), CommandInfo> _keys = [];
    private readonly Dictionary<string, (Action Run, Func<bool>? Can)> _actions = [];
    private string _custom = "*.docx;*.xlsx;*.pdf", _pattern = "*.*";

    private void BuildCommands()
    {
        foreach (var command in Commands.All)
            foreach (var chord in _keymap.KeysOf(command.Id))
                if (Enum.TryParse<Key>(chord.Key, out var key))
                {
                    if (Launching.IsFileAction(command.Id)) FileKeys.TryAdd(key, new HeldKey());
                    _keys[((chord.Mods.HasFlag(KeyMods.Ctrl) ? KeyModifiers.Control : 0) | (chord.Mods.HasFlag(KeyMods.Alt) ? KeyModifiers.Alt : 0)
                        | (chord.Mods.HasFlag(KeyMods.Shift) ? KeyModifiers.Shift : 0), key)] = command;
                }

        void On(string id, Action run, Func<bool>? can = null) => _actions.Add(id, (run, can));
        FileList List() => _active.List;
        // A closed stack stands for the one file it shows; the others are never touched without being said.
        string? Toggle()
        {
            var (stack, entry) = (List().CurrentStack, List().CurrentEntry);
            List().ToggleCurrent();
            return stack is { Head: true, Open: false } && entry is { } head && List().Marks.Contains(head)
                ? $"這次只選取「{SafeNames.Shown(head.Name)}」，這一疊另外 {stack.Files - 1:N0} 個的選取狀態不變。要一起選，用「選取這一疊的全部版本」。" : null;
        }
        void Mark(Action<MarkSet> change)
        {
            change(List().Marks);
            List().Changed();
            SayFolded();
        }

        bool Any() => List().Count > 0;
        bool OnEntry() => List().CurrentEntry is not null;
        bool OnSomething() => OnEntry() || List().Marks.Count > 0;

        void Special(Environment.SpecialFolder folder, string below = "") => _ = GoWhenFound(() =>
            Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify) is { Length: > 0 } found ? Path.Combine(found, below) : "");

        On("file.open", () => _active.OpenCurrent(), () => List().OnParent
            || List().CurrentEntry is { } entry && (entry.IsFolder || !_active.ReadFailed));
        On("file.view", () => Run(ViewFile()), PreviewAllowed);
        On("file.compare", () => Run(CompareFiles()), ComparisonAllowed);
        On("view.quick", ToggleQuick, PreviewAllowed);
        On("file.menu", () => _ = ShowMenu(_active, List().ChooseAt(List().Current), List().CurrentPoint),
            () => OnEntry() && !_active.ReadFailed);
        foreach (var action in Commands.All.Where(command => Launching.IsFileAction(command.Id)))
            On(action.Id, () => Run(FileAction(action.Id)), () => CanUseFiles(action.Id));
        On("app.quit", Quit);
        On("select.toggle", () =>
        {
            var before = List().Rows;
            var said = Toggle();
            // In the selected view removing this row already advanced to the next one.
            if (List().Rows == before) List().MoveTo(List().Current + 1);
            if (said is not null) _active.Note = said;
        }, Any);
        On("select.space", () => { if (Toggle() is { } said) _active.Note = said; }, OnEntry);
        On("view.stack", () => List().SetStack(List().CurrentStack?.Open != true), () => List().CurrentStack is not null);
        On("select.stack", () =>
        {
            var count = List().MarkStack();
            _active.Note = $"已展開並選取這一疊的全部 {count:N0} 個檔案，名稱都列在下面。";
        }, () => List().CurrentStack is not null);
        On("select.pattern", () => _ = AskPattern(true), Any);
        On("select.unpattern", () => _ = AskPattern(false), Any);
        On("select.all", () => Mark(m => m.All(List().Shown)), Any);
        On("select.none", () => Mark(m => m.Clear()), () => List().Marks.Count > 0);
        On("select.invert", () => Mark(m => m.Invert(List().Shown)), Any);
        On("select.ext", () => Mark(m => m.SameEnding(List().Shown, List().CurrentEntry!.Value)), () => List().CurrentEntry is { IsFolder: false });
        On("select.restore", () => Mark(m => m.Restore()), () => List().Marks.CanRestore);
        On("select.save", () => { List().Marks.Remember(); _active.Note = $"已記住 {List().Marks.Count:N0} 個選取，「取回記住的選取」可取回。"; }, () => List().Marks.Count > 0);
        On("select.recall", () => Mark(m => m.Recall()), () => List().Marks.CanRecall);
        On("copy.names", () => _ = Copy((_, e) => e.Name, namesOnly: true), OnSomething);
        On("copy.paths", () => _ = Copy((folder, e) => Path.Combine(folder, e.Name)), OnSomething);
        On("copy.details", () => _ = Copy((folder, e) => string.Create(CultureInfo.InvariantCulture,
            $"{Path.Combine(folder, e.Name)}\t{(e.IsFolder ? "<DIR>" : e.Size.ToString(CultureInfo.InvariantCulture))}\t{FileList.ShowTime(e.Modified)}\t{FileList.ShowAttributes(e.Attributes)}"),
            e => e.Name), OnSomething);
        On("go.up", () => _active.Up(), () => _active.ParentFolder is not null);
        On("go.into", () => _active.OpenCurrent(), () => List().OnParent || List().CurrentEntry is { IsFolder: true });
        On("go.root", () => _ = _active.Go(Path.GetPathRoot(_active.Folder)!), () => Path.GetPathRoot(_active.Folder) is { Length: > 0 } root && root != _active.Folder);
        On("go.history", () => ShowHistory(_active));
        On("go.back", () => _active.Back(), () => _active.Tabs.Current.History.CanGoBack);
        On("go.forward", () => _active.Forward(), () => _active.Tabs.Current.History.CanGoForward);
        On("go.refresh", () => _ = _active.Refresh());
        On("go.find", () => _command.Open());
        On("go.search", OpenFind, FindAllowed);
        On("go.duplicates", OpenDuplicates, FindAllowed);
        On("go.desktop", () => Special(Environment.SpecialFolder.DesktopDirectory));
        On("go.documents", () => Special(Environment.SpecialFolder.MyDocuments));
        On("go.downloads", () => Special(Environment.SpecialFolder.UserProfile, "Downloads"));
        On("go.home", () => Special(Environment.SpecialFolder.UserProfile));
        On("drive.left", () => ShowDriveMenu(_left));
        On("drive.right", () => ShowDriveMenu(_right));
        On("tab.new", () => _active.NewTab());
        On("tab.close", () => _active.CloseTab(_active.Tabs.Active), () => _active.Tabs.Tabs.Count > 1);
        On("tab.next", () => _active.StepTab(1), () => _active.Tabs.Tabs.Count > 1);
        On("tab.previous", () => _active.StepTab(-1), () => _active.Tabs.Tabs.Count > 1);
        On("tab.lock", () => _active.ToggleLock());
        On("view.brief", () => { List().Brief = true; TabsChanged(); });
        On("view.full", () => { List().Brief = false; TabsChanged(); });
        // The same key again turns the order around, as a second click on the column does.
        On("sort.name", () => _active.SortBy(SortColumn.Name));
        On("sort.ext", () => _active.SortBy(SortColumn.Extension));
        On("sort.date", () => _active.SortBy(SortColumn.Modified));
        On("sort.size", () => _active.SortBy(SortColumn.Size));
        On("sort.none", () => _active.SetOrder(new SortOrder(SortColumn.Unsorted, false)));
        On("sort.reverse", () => _active.SetOrder(_active.Order with { Descending = !_active.Order.Descending }), () => _active.Order.Column != SortColumn.Unsorted);
        On("show.all", () => _active.SetShown(ShowOnly.All));
        On("show.programs", () => _active.SetShown(ShowOnly.Programs));
        On("show.custom", () => _ = AskCustom());
        On("show.selected", () => _active.SetShown(ShowOnly.Selected), () => List().Marks.Count > 0);
        On("view.columns", _style.ResetWidths);
        On("view.rows", () => _style.SetRows(!_style.Comfortable));
        On("view.attributes", () => { _style.SetAttributes(!_style.Attributes); TabsChanged(); });
        On("view.bar", () => { _keyBar.IsVisible = !_keyBar.IsVisible; TabsChanged(); });
        On("view.stacked", () => { Arrange(!_stacked); TabsChanged(); });
        On("view.theme", NextTheme);
        On("pane.switch", () => FocusPane(Other));
        On("pane.swap", () =>
        {
            var (left, right) = (_left.Folder, _right.Folder);
            if (left.Length == 0 || right.Length == 0 || left == right) return;
            if (!_left.Tabs.CanLeave || !_right.Tabs.CanLeave)
            {
                _active.Note = $"頁籤已鎖定，而且已有 {TabSet.Most} 個頁籤，無法互換。";
                return;
            }
            _ = _left.Go(right);
            _ = _right.Go(left);
        });
        On("pane.same", () => _ = Other.Go(_active.Folder, List().CurrentEntry?.Name, expectedFolder: List().CurrentEntry?.IsFolder));
        On("workspace.manage", () => Run(ManageWorkspaces()), CanManageWorkspaces);
        On("tools.settings", () => Run(OpenSettings()), () => _instance is not null);
        On("tools.journal", () => Run(OpenJournal()), JournalAllowed);
        On("tools.measure", () => _ = MeasureActive(), () => !_measuring && !_options.Measuring);
    }

    // The browser only reads the current Windows profile. Never fall back to it from an isolated test window.
    private bool JournalAllowed() => Launching.CanReadJournal(!_closed && !_hidden, _measuring || _options.Measuring,
        _options.DataFolder is null, OwnedWindows.OfType<JournalWindow>().Any(), OperatingSystem.IsWindows());

    private async Task OpenJournal()
    {
        if (!JournalAllowed() || Program.Raised) return;
        await new JournalWindow().ShowDialog(this);
        if (!_hidden && !_closed) _active.Filter.Focus();
    }

    private static KeyChord ChordOf(KeyEventArgs e) => new(
        (e.KeyModifiers.HasFlag(KeyModifiers.Control) ? KeyMods.Ctrl : 0) | (e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? KeyMods.Alt : 0)
        | (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? KeyMods.Shift : 0), e.Key.ToString());

    private CommandInfo? CommandFor(KeyEventArgs e) => _keys.GetValueOrDefault((e.KeyModifiers, e.Key));

    private bool Can(CommandInfo command) => command.NotYet || _actions[command.Id].Can?.Invoke() != false;

    /// <summary>The one way a command is run, from a key, a menu, a bar or Ctrl K.</summary>
    private void Do(CommandInfo command)
    {
        if (_fileStop is not null && command.Id != "app.quit") return;
        if (command.Id is "file.clipcopy" or "file.cut") _paneClipboard.Forget();
        if (command.NotYet) _active.Note = $"「{command.Name}」還在開發，未執行。";
        else if (UsesCursor(command.Id) && !_active.List.MayAct(out var gone))
        {
            if (gone) _active.Note = _active.List.Current < 0 ? "原來的項目已經不在了，請重新選擇。"
                : "游標所在或已選取的項目已經不在了。游標現在指著這一項，再做一次才會執行。";
        }
        else if ((Refusal(command.Id) ?? Launching.NoSettings(command.Id, _instance is not null)) is { } reason) _active.Note = reason;
        else if (Can(command)) _actions[command.Id].Run();
        else if (command.Id == "file.open" && _active.ReadFailed && _active.List.CurrentEntry is { IsFolder: false })
            _active.Note = PaneReading.CannotOpen;
        else if (command.Id == "file.menu" && _active.List.CurrentEntry is not null) _active.RefuseMenu();
        else if (Launching.IsFileAction(command.Id)) _active.Note = "目前無法執行這項操作，請等候資料夾讀取完成。";
    }

    private string? Refusal(string id) => Launching.Refusal(Program.Raised, id, _active.List.CurrentEntry is { IsFolder: false });

    public void Do(string id)
    {
        var command = Array.Find(Commands.All, c => c.Id == id)!;
        // Back to the list first, so that a command that asks for the keyboard can take it away again.
        _active.Filter.Focus();
        Do(command);
    }

    /// <summary>For Ctrl K: the commands whose name contains every word.</summary>
    /// <summary>
    /// The commands that match and work now, by group: what is not built yet, or has nothing to act on, is left out.
    /// One that this window refuses, being raised, is kept and says why.
    /// </summary>
    public IEnumerable<CommandLine> CommandsMatching(string text)
    {
        var filter = new NameFilter(text);
        foreach (var group in Commands.Groups)
            foreach (var command in Commands.All)
                if (command.Group == group && command.Id is not "go.find" && !command.NotYet && Can(command)
                    && filter.Matches($"{command.Group} {command.Name}"))
                    yield return new CommandLine(command.Id, command.Name, command.Group, _keymap.Label(command.Id), Refusal(command.Id));
    }

    /// <summary>
    /// The bar at the bottom. A command that is not built yet is left out, so that nothing there does nothing; it
    /// appears in its place when it works.
    /// </summary>
    private ButtonBar BuildKeyBar() => new([.. ((string[])["file.rename", "file.view", "file.edit", "file.copy", "file.move", "file.newfolder", "file.delete",
            "file.open", "select.toggle", "select.pattern", "go.back", "go.history", "tab.new", "pane.same", "pane.swap", "go.find"])
        .Select(id => Array.Find(Commands.All, c => c.Id == id)!).Where(c => !c.NotYet)
        .Select(c => (_keymap.Label(c.Id), c.Id switch
        {
            // Short words on the bar; the whole names are in the list of commands.
            "select.toggle" => "選取", "select.pattern" => "依條件選", "go.history" => "去過的", "pane.same" => "另窗同址",
            "pane.swap" => "互換", "go.find" => "指令", _ => c.Name,
        }, (Action)(() => Do(c.Id))))]);

    /// <summary>
    /// The drives and the usual places. A drive's letter chooses it. Free space is asked only for disks in this
    /// computer, never for servers.
    /// </summary>
    private void ShowDriveMenu(PaneView pane)
    {
        FocusPane(pane);
        var flyout = new MenuFlyout();
        var shown = _drives;
        void Go(string folder)
        {
            _ = pane.Go(folder);
            pane.Filter.Focus();
        }
        MenuItem Add(string key, string text, Action act)
        {
            var item = new MenuItem { Header = text, Tag = key };
            item.Click += (_, _) => act();
            flyout.Items.Add(item);
            return item;
        }
        void Fill()
        {
            flyout.Items.Clear();
            foreach (var drive in shown)
            {
                var label = drive.Network ? $"{drive.Name[..2]}　網路磁碟" : $"{drive.Name[..2]}　磁碟";
                var item = Add(drive.Name, label, () => Go(drive.Name));
                if (drive.Fixed) _ = AddSpace(item, label, drive.Name);
            }
            if (shown.Count > 0) flyout.Items.Add(new Separator());
            foreach (var id in (string[])["go.desktop", "go.documents", "go.downloads", "go.home"])
                Add(id, Array.Find(Commands.All, c => c.Id == id)!.Name, () => Do(id));
        }
        void Letter(object? sender, KeyEventArgs e)
        {
            if (e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift) || e.Key is < Key.A or > Key.Z) return;
            var letter = (char)('A' + (e.Key - Key.A));
            if (shown.Find(d => char.ToUpperInvariant(d.Name[0]) == letter) is not { } drive) return;
            e.Handled = true;
            flyout.Hide();
            Go(drive.Name);
        }
        async Task Renew()
        {
            await RefreshDrives();
            if (!flyout.IsOpen || _drives.SequenceEqual(shown)) return;
            var held = flyout.Items.OfType<MenuItem>().FirstOrDefault(i => i.IsFocused || i.IsSelected)?.Tag;
            shown = _drives;
            Fill();
            // The same place again, or else the first, so that the keys still work.
            Dispatcher.UIThread.Post(() => (flyout.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Tag, held))
                ?? flyout.Items.OfType<MenuItem>().First()).Focus(), DispatcherPriority.Background);
        }
        TopLevel? root = null;
        flyout.Opened += (_, _) =>
        {
            var first = flyout.Items.OfType<MenuItem>().First();
            first.Focus();
            root = TopLevel.GetTopLevel(first);
            root?.AddHandler(KeyDownEvent, Letter, RoutingStrategies.Tunnel);
        };
        flyout.Closed += (_, _) =>
        {
            root?.RemoveHandler(KeyDownEvent, Letter);
            Dispatcher.UIThread.Post(() => _active.Filter.Focus(), DispatcherPriority.Background);
        };
        Fill();
        flyout.ShowAt(pane.DriveButton);
        // Drives come and go: shown at once as last seen, and asked again behind the menu.
        _ = Renew();

        static async Task AddSpace(MenuItem item, string label, string drive) => item.Header = $"{label}　{await Drives.SpaceOf(drive)}";
    }

    /// <summary>The folders that this tab came from, the latest first.</summary>
    private void ShowHistory(PaneView pane)
    {
        var folders = pane.Tabs.Current.History.Earlier.Distinct().Where(f => f != pane.Folder).Take(20).ToArray();
        if (folders.Length == 0)
        {
            pane.Note = "這個頁籤還沒有去過別的資料夾。";
            return;
        }
        var flyout = new MenuFlyout();
        foreach (var folder in folders)
        {
            var name = SafeNames.Shown(folder);
            // A path keeps its end, where the folder's own name is. A text block, so that "_" is not read as a key.
            var item = new MenuItem { Header = new TextBlock { Text = name.Length <= 80 ? name : SafeNames.Shortened(name, 24, 55) } };
            item.Click += (_, _) =>
            {
                _ = pane.Go(folder);
                pane.Filter.Focus();
            };
            flyout.Items.Add(item);
        }
        flyout.Opened += (_, _) => flyout.Items.OfType<MenuItem>().First().Focus();
        flyout.Closed += (_, _) => Dispatcher.UIThread.Post(() => _active.Filter.Focus(), DispatcherPriority.Background);
        flyout.ShowAt(pane.DriveButton);
    }

    private void ShowTabMenu(PaneView pane)
    {
        var flyout = new MenuFlyout { Placement = PlacementMode.Pointer };
        foreach (var id in (string[])["tab.new", "tab.lock", "tab.close"])
        {
            var item = new MenuItem { Header = Array.Find(Commands.All, c => c.Id == id)!.Name };
            item.Click += (_, _) => Do(id);
            flyout.Items.Add(item);
        }
        flyout.ShowAt(pane, true);
    }

    private async Task<string?> Ask(string title, string hint, string value)
    {
        var pane = _active;
        var answer = await new PromptWindow(title, hint, value) { Background = Background, Foreground = Foreground }.ShowDialog<string?>(this);
        if (!_hidden && !_closed) pane.Filter.Focus();
        // The folder may have been left or hidden in the meantime.
        return pane == _active ? answer : null;
    }

    private void SayFolded()
    {
        if (_active.List.FoldedAway is var folded and > 0)
            _active.Note = $"收合的版本疊只算顯示的那一個檔案；另外 {folded:N0} 個沒有動到。";
    }

    private async Task AskPattern(bool mark)
    {
        var list = _active.List;
        var text = await Ask(mark ? "依條件選取" : "依條件取消選取", "例如 *.pdf;*.docx，或名稱裡的幾個字。只選檔案。", _pattern);
        if (text is null || new Pattern(text) is not { IsEmpty: false } pattern) return;
        _pattern = text;
        list.Marks.Match(list.Shown, pattern, mark);
        list.Changed();
        SayFolded();
    }

    private async Task AskCustom()
    {
        var text = await Ask("自訂篩選", "只顯示符合的檔案（資料夾照常顯示），例如 *.pdf;*.docx", _custom);
        if (text is null || new Pattern(text) is not { IsEmpty: false } pattern) return;
        _custom = text;
        _active.SetShown(ShowOnly.Custom, pattern);
    }

    /// <summary>
    /// The real names, also when hidden characters were shown as boxes, so that they can be pasted and found. A name
    /// with a line break or another control character could act as a command where it is pasted, so then nothing is
    /// copied. of picks what must be safe when a line has tabs of its own.
    /// </summary>
    private async Task Copy(Func<string, FileEntry, string> line, Func<FileEntry, string>? of = null, bool namesOnly = false)
    {
        var pane = _active;
        var (folder, visit) = (pane.Folder, pane.Visit);
        _paneClipboard.Forget();
        var choice = pane.List.Choose();
        var note = pane.Describe(choice);
        if (choice.Items.Length == 0) return;
        var unsafeNames = choice.Items.Count(e => !CopyText.IsSafe(of is null ? line(folder, e) : of(e)) || !namesOnly && !CopyText.IsSafe(folder));
        if (unsafeNames > 0)
        {
            note.Finish($"有 {unsafeNames:N0} 個名稱含有無法原樣傳送的字元、換行、控制字元或方向符號，為避免貼錯內容，沒有複製。");
            return;
        }
        try
        {
            await _clipboard.Set(string.Join(Environment.NewLine, choice.Items.Select(e => line(folder, e))));
            if (_hidden || _closed || pane.Visit != visit) return;
            note.Copied();
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or TimeoutException)
        {
            Program.Reports?.Report(DiagnosticStage.Clipboard, e);
            if (!_hidden && !_closed && pane.Visit == visit) note.Finish("剪貼簿正被其他程式使用，請再試一次。");
        }
    }

    private void NextTheme()
    {
        _theme = _theme switch { "system" => "light", "light" => "dark", _ => "system" };
        ApplyTheme();
        TabsChanged();
        _active.Note = _theme switch { "light" => "固定淺色。", "dark" => "固定深色。", _ => "跟隨系統的淺色或深色。" };
    }

    private void ApplyTheme()
    {
        if (Application.Current is { } app)
            app.RequestedThemeVariant = _theme switch { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };
    }
}

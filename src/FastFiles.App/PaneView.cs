using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Which entries a list shows.</summary>
internal enum ShowOnly { All, Programs, Custom, Selected }

/// <summary>One half of the window: tabs, drive and path, the list of the current tab's folder, and a box that filters it.</summary>
internal sealed partial class PaneView : Border
{
    private static readonly FolderMemory Memory = new();

    private readonly TextBlock _path = new() { FontSize = Tokens.Text, TextTrimming = TextTrimming.PrefixCharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(Tokens.Narrow, 0) };
    private readonly TextBlock _space = new() { FontSize = Tokens.Small, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(Tokens.Gap, 0) };
    private readonly TextBlock _state = new() { FontSize = Tokens.Small, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(Tokens.Gap, 0) };
    private readonly TextBlock _totals = new() { FontSize = Tokens.Small, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(Tokens.Gap, 0) };
    private readonly TextBlock _note = new() { FontSize = Tokens.Text, Padding = new Thickness(Tokens.Gap, Tokens.Narrow), TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TabStrip _strip = new();
    // The list, and what lies over it.
    private readonly Panel _cover = new();
    private readonly ButtonBar _drive;
    private CancellationTokenSource _stop = new();
    private Listing _listing = Listing.Empty;
    private SortOrder _order = NewOrder;
    private int _visit;
    private Task _settled = Task.CompletedTask;
    private readonly PaneReading _reading = new();
    private bool _paused;
    private string _applied = "";
    private ShowOnly _only;
    private Pattern _custom = new("");
    private string? _confirming;
    private readonly PaneNotes _notes;
    // Where the cursor of a tab was, until its folder has arrived.
    private (string? Current, bool? IsFolder, double Offset, int Moves)? _restoring;
    private Look _look = Look.For(null);

    /// <summary>Newest first, as the user keeps both sides.</summary>
    public static SortOrder NewOrder => new(SortColumn.Modified, true);

    public PaneView(ListStyle style)
    {
        _notes = new(() => { _confirming = null; ShowState(); });
        var bar = new ScrollBar { Orientation = Orientation.Vertical, AllowAutoHide = false };
        List = new FileList(bar, style);
        Filter = new TextBox
        {
            [Avalonia.Automation.AutomationProperties.NameProperty] = "篩選目前的資料夾", PlaceholderText = "打字篩選", Width = Tokens.FilterWidth,
            MinHeight = Tokens.HeadRow, Height = Tokens.HeadRow, FontSize = Tokens.Small, Padding = new Thickness(Tokens.Narrow, 0),
            BorderThickness = new Thickness(0, 0, 0, Tokens.Hairline), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        // No box around a pane: the sheet on the ground is edge enough.
        _drive = new ButtonBar(("", "▾", () => DriveMenuAsked?.Invoke(this))) { VerticalAlignment = VerticalAlignment.Center };
        _drive.Call(0, "磁碟機清單");
        var top = new DockPanel { Height = Tokens.PaneBar };
        DockPanel.SetDock(_drive, Dock.Left);
        DockPanel.SetDock(_space, Dock.Right);
        top.Children.AddRange([_drive, _space, _path]);
        var foot = new DockPanel { Height = Tokens.PaneBar };
        DockPanel.SetDock(_totals, Dock.Right);
        // What is typed shows at the left, where the line about it begins.
        DockPanel.SetDock(Filter, Dock.Left);
        Avalonia.Automation.AutomationProperties.SetAutomationId(_state, "PaneSelectionState");
        foot.Children.AddRange([_totals, Filter, _state]);
        var body = new DockPanel();
        DockPanel.SetDock(_strip, Dock.Top);
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(foot, Dock.Bottom);
        Avalonia.Automation.AutomationProperties.SetAutomationId(_note, "PaneNotice");
        Avalonia.Automation.AutomationProperties.SetLiveSetting(_note, Avalonia.Automation.AutomationLiveSetting.Polite);
        DockPanel.SetDock(_note, Dock.Bottom);
        DockPanel.SetDock(bar, Dock.Right);
        _cover.Children.Add(List);
        body.Children.AddRange([top, _strip, foot, _note, bar, _cover]);
        Child = body;
        // The scroll bar lies below the list in the brief view.
        bar.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollBar.OrientationProperty) DockPanel.SetDock(bar, bar.Orientation == Orientation.Vertical ? Dock.Right : Dock.Bottom);
        };

        Tabs = new TabSet([new PaneTab("", NewOrder)]);
        Filter.TextChanged += (_, _) => { if ((Filter.Text ?? "") != _applied) ApplyFilter(); };
        List.HeadPressed += SortBy;
        List.Opened += OpenCurrent;
        List.CurrentChanged += ShowState;
        _strip.Chosen += SwitchTab;
        _strip.CloseAsked += CloseTab;
        _strip.NewAsked += NewTab;
        _strip.MenuAsked += _ => TabMenuAsked?.Invoke(this);
        _strip.Moved += () => TabsChanged?.Invoke();
    }

    /// <summary>Lays a hint and the child that receives a drop over the list.</summary>
    internal void Cover(Control hint, Control pad) => _cover.Children.AddRange([hint, pad]);

    public FileList List { get; }
    public TextBox Filter { get; }
    public TabSet Tabs { get; private set; }
    public string Folder { get; private set; } = "";
    public int Visit => _visit;
    private bool Ready => !_paused && _reading.Ready(List.Listing, Folder);
    public bool ReadyForFiles => Ready && !List.Marks.HasAmbiguousNames;
    internal bool ReadFailed => _reading.Failed(List.Listing);
    internal OpenTarget Opening => _reading.Open(List.Listing, List.OnParent, List.CurrentEntry);
    public SortOrder Order => _order;
    public Control DriveButton => _drive;

    public event Action<PaneView>? DriveMenuAsked;
    public event Action<PaneView>? TabMenuAsked;
    /// <summary>The folder, the tabs or their order changed: what is remembered is no longer current.</summary>
    public event Action? TabsChanged;
    public event Action? ListingInvalidated;

    public PreviewTarget Preview(bool comparing = false) =>
        !Ready
            ? new PreviewTarget(List.Listing, null, _reading.PreviewProblem(List.Listing, comparing))
            : List.Preview(comparing);

    /// <summary>Text for the user that is not about the folder, until the next key.</summary>
    public string? Note { get => _notes.Text; set => _notes.Set(value); }

    internal PaneNotes.Selection Describe(Choice choice) => _notes.Begin(choice);

    internal Task WaitForClose(Task closing, Func<bool> current, string message) =>
        _notes.WaitForClose(closing, Task.Delay(350), current, message);

    internal bool RefuseMenu()
    {
        if (!ReadFailed) return false;
        Note = PaneReading.CannotMenu;
        return true;
    }

    public bool Active
    {
        get => List.Active;
        set
        {
            List.Active = value;
            // The pane at work is known by its cursor and by its path in full ink.
            _path.Foreground = value ? _look.Ink : _look.Quiet;
        }
    }

    public void UseLook(Look look)
    {
        _look = look;
        Background = look.Sheet;
        _space.Foreground = _state.Foreground = _totals.Foreground = look.Quiet;
        _note.Foreground = look.Warning;
        look.Dress(Filter, framed: false);
        List.UseLook(look);
        _strip.UseLook(look);
        _drive.UseLook(look);
        Active = Active;
    }

    // Tabs.

    /// <summary>Takes over remembered tabs. Nothing is read until <see cref="ShowTab"/>.</summary>
    public void UseTabs(TabSet tabs)
    {
        Tabs = tabs;
        _strip.Show(Tabs);
    }

    /// <summary>Notes where the cursor is, before another tab is shown.</summary>
    private void Leave()
    {
        // While the folder has not arrived, what was remembered is better than what can be seen.
        if (Tabs.Current.Folder != Folder || _restoring is { } waiting && waiting.Moves == List.Moves) return;
        Tabs.Current.Current = List.CurrentEntry?.Name;
        Tabs.Current.CurrentIsFolder = List.CurrentEntry?.IsFolder;
        Tabs.Current.Offset = List.Offset;
    }

    /// <summary>Shows the folder of the current tab. Only now is a folder of a remembered tab touched.</summary>
    public Task ShowTab()
    {
        var tab = Tabs.Current;
        var (current, offset) = (tab.Current, tab.Offset);
        _order = tab.Order;
        Folder = "";
        _strip.Show(Tabs);
        return Go(tab.Folder, current, remember: false, offset: offset, expectedFolder: tab.CurrentIsFolder);
    }

    public void SwitchTab(int index)
    {
        if (index == Tabs.Active) return;
        Leave();
        Tabs.Select(index);
        _ = ShowTab();
    }

    public void StepTab(int by) => SwitchTab(Tabs.Around(by));

    public void NewTab()
    {
        Leave();
        if (!Tabs.Duplicate()) Note = $"最多 {TabSet.Most} 個頁籤。";
        else _ = ShowTab();
    }

    public void CloseTab(int index)
    {
        if (index >= 0 && index < Tabs.Tabs.Count && Tabs.Tabs[index].Locked) Note = "這個頁籤已鎖定，先解除鎖定才能關閉。";
        var wasCurrent = index == Tabs.Active;
        if (!Tabs.Close(index)) return;
        if (wasCurrent) _ = ShowTab();
        else _strip.Show(Tabs);
        TabsChanged?.Invoke();
    }

    public void ToggleLock()
    {
        Tabs.Current.Locked = !Tabs.Current.Locked;
        _strip.Show(Tabs);
        TabsChanged?.Invoke();
    }

    // Going somewhere.

    /// <summary>
    /// Shows a folder. The task ends when its first content is shown; with fresh = true that is content from the disk.
    /// The window never waits: content from an earlier visit comes first, and reading goes on elsewhere.
    /// remember = true is somebody going somewhere: it enters the history, and leaves a locked tab as it is.
    /// </summary>
    public async Task Go(string folder, string? current = null, bool fresh = false, bool remember = true, double? offset = null,
        bool search = false, bool? expectedFolder = null)
    {
        if (!SafeNames.IsOrdinaryPath(folder))
        {
            // Asked for another tab than what is shown: nothing of the one before may stay.
            if (Folder.Length == 0)
            {
                ++_visit;
                _stop.Cancel();
                _reading.Reset();
                _space.Text = _path.Text = "";
                Accept(Listing.Create([], _order), null, true);
            }
            Note = "不能開啟這種路徑。";
            return;
        }
        var newFolder = folder != Folder;
        if (newFolder && remember && Folder.Length > 0)
        {
            Leave();
            if (Tabs.Current.Locked && !Tabs.Duplicate())
            {
                Note = $"頁籤已鎖定，而且已有 {TabSet.Most} 個頁籤。";
                return;
            }
            Tabs.Current.History.Visit(Folder);
        }
        var visit = ++_visit;
        _stop.Cancel();
        _stop = new CancellationTokenSource();
        var stop = _stop.Token;
        bool Current() => PaneReading.Current(visit, _visit, _paused, stop);
        Folder = folder;
        Tabs.Current.Folder = folder;
        _path.FontFamily = Look.FaceOf(folder).FontFamily;
        _path.Text = SafeNames.Shown(folder);
        _reading.Begin(newFolder);
        ListingInvalidated?.Invoke();
        if (newFolder || search)
        {
            _only = ShowOnly.All;
            // Noted first: clearing the box for a folder or a search hit is not the user typing.
            _applied = "";
            Filter.Text = "";
            _restoring = offset is { } place ? (current, expectedFolder, place, List.Moves) : null;
        }
        if (newFolder)
        {
            _space.Text = "";
            _strip.Show(Tabs);
            TabsChanged?.Invoke();
        }
        Note = null;
        // From here on a move of the cursor is the user's own, and outlives the reading.
        var moves = List.Moves;

        var first = new TaskCompletionSource();
        if (newFolder)
        {
            // Nothing of the folder that was left stays while this one is read or sorted.
            Accept(Listing.Create([], _order), null, true, requireCurrent: search || current is not null);
        }
        else if (search)
        {
            // A command after a search must address the hit alone. Previous marks remain restorable.
            List.Marks.Clear();
            Accept(_listing, null, false, requireCurrent: true);
        }
        var earlier = _reading.Earlier(Memory, folder, _listing, newFolder, fresh, search);
        if (_paused)
        {
            // Nothing is read while the window is hidden; Resume reads this folder.
            _reading.Cancel();
            ShowState();
            return;
        }
        if (earlier is not null)
        {
            var ordered = await Ordered(earlier);
            if (!Current()) return;
            _reading.EarlierShown();
            // On resume an empty cursor can be waiting for a specific entry. Don't substitute a neighbour.
            Accept(ordered.Listing, current, false, fromTop: newFolder && current is null, index: ordered, expectedFolder: expectedFolder);
            Restore(ordered.Listing);
            first.SetResult();
            // Draws what was there before, and only then uses the processor for reading.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            if (!Current()) return;
        }
        var order = _order;
        _settled = ReadAll();
        await first.Task;

        void Partial(Listing soFar)
        {
            // The order may have been changed while the folder is read.
            var wanted = _order;
            var sorted = PaneReading.InOrder(soFar, wanted);
            var index = new RowIndex(sorted);
            Dispatcher.UIThread.Post(() =>
            {
                // Changed once more since: the next part, or the whole, comes in the new order.
                if (wanted != _order) return;
                // Content from an earlier visit is more complete than the first part of the new one.
                if (!Current() || !_reading.TakesPart(first.Task.IsCompleted, _listing.Count, soFar.Count)) return;
                Accept(sorted, List.Moves == moves ? current : null, false, fromTop: List.Moves == moves && current is null,
                    index: index, expectedFolder: expectedFolder);
                _reading.PartShown();
                Restore(sorted);
                first.TrySetResult();
            });
        }

        async Task ReadAll()
        {
            try
            {
                // A thread of its own, because a server that is gone can hold it for a minute.
                var index = await Task.Factory.StartNew(() => new RowIndex(FolderReader.Read(folder, order,
                    newFolder && !search ? Partial : null, stop, Program.Reports)), stop, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                if (!Current()) return;
                if (index.Listing.Order != _order) index = await Ordered(index.Listing);
                if (!Current()) return;
                var listing = index.Listing;
                if (listing.Problem is null) Memory.Keep(folder, listing);
                // The cursor goes where it was asked to be, unless the user has moved it while the folder was read.
                var untouched = List.Moves == moves;
                // When a server cannot be reached, what was there before stays, marked as old.
                if (!_reading.Finish(_listing, listing))
                {
                    await KeepAfterFailure(markEarlier: true);
                    return;
                }
                Accept(listing, untouched ? current : null, false, fromTop: CursorGuard.StartsAtTop(untouched, current, newFolder),
                    requireCurrent: search && untouched, index: index, expectedFolder: expectedFolder);
                if (listing.Problem is null)
                {
                    if (search && untouched && List.Current < 0 && current is not null)
                        Note = $"找不到「{SafeNames.Shown(current)}」、名稱重複或類型已變更，請重新選擇。";
                    Restore(listing);
                    _ = ShowSpace(folder, visit);
                }
                else WarnOfFailure();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e)
            {
                await PaneReading.Unexpected(e, static error => Program.Reports?.Report(DiagnosticStage.Interface, error),
                    Current, ReadingFailed);
            }
            finally { first.TrySetResult(); }
        }
    }

    private Task ReadingFailed()
    {
        _reading.Fail("讀取這個資料夾時發生錯誤。", _listing.Count);
        return KeepAfterFailure(markEarlier: false);
    }

    private void WarnOfFailure()
    {
        // Clear a pending launch question, but keep the identity of a command already in progress.
        if (_confirming is not null) Note = null;
        else ShowState();
        ListingInvalidated?.Invoke();
    }

    private async Task KeepAfterFailure(bool markEarlier)
    {
        var (previous, visit, stop) = (_listing, _visit, _stop.Token);
        WarnOfFailure();
        // A pause can interrupt a sort. Resume reads again, but that read can fail too.
        // On an exception keep the exact displayed snapshot if it needs no reordering.
        if (!markEarlier && (previous.Order == _order || _order.Column == SortColumn.Unsorted)) return;
        try
        {
            var sorted = await Ordered(previous.AsEarlier());
            if (PaneReading.Current(visit, _visit, _paused, stop) && ReferenceEquals(previous, _listing))
                Accept(sorted.Listing, null, false, index: sorted);
        }
        catch (Exception error)
        {
            // Keep the original rows and the read warning if even the fallback sort fails.
            Program.Reports?.Report(DiagnosticStage.Interface, error);
        }
    }

    /// <summary>Puts a tab's list back where it was, once what was under the cursor is there.</summary>
    private void Restore(Listing listing)
    {
        if (_restoring is not { } waiting) return;
        if (waiting.Moves != List.Moves) { _restoring = null; return; }
        if (!listing.Complete && (waiting.Current is null || List.CurrentEntry?.Name != waiting.Current)) return;
        List.Offset = waiting.Offset;
        List.Reveal();
        _restoring = null;
    }

    /// <summary>In the order that is wanted now. A large folder takes longer than one picture, so it is sorted elsewhere.</summary>
    private async Task<RowIndex> Ordered(Listing listing)
    {
        // Again if the order was changed while this one was being sorted.
        while (true)
        {
            var wanted = _order;
            RowIndex Make() => new(PaneReading.InOrder(listing, wanted));
            var index = listing.Count < 1000 ? Make() : await Task.Run(Make);
            if (wanted == _order) return index;
        }
    }

    /// <summary>Only asked about a folder that has just been read, so no server is contacted that the user did not choose.</summary>
    private async Task ShowSpace(string folder, int visit)
    {
        var space = await Drives.SpaceOf(folder);
        if (visit == _visit && !_paused) _space.Text = space;
    }

    /// <summary>Ends when everything in the folder is shown.</summary>
    public Task Settled => _settled;

    /// <summary>Shows made-up files that are not on any disk, to measure drawing.</summary>
    public void ShowSample(Listing listing)
    {
        ++_visit;
        _stop.Cancel();
        _reading.Reset();
        Filter.Text = "";
        (Folder, _path.Text) = ("", "測量中");
        Accept(listing.SortBy(_order), null, true);
    }

    /// <summary>Stops reading, and forgets that a program was about to be opened.</summary>
    public void Pause()
    {
        _paused = true;
        ListingInvalidated?.Invoke();
        _stop.Cancel();
        _reading.Cancel();
        Note = null;
    }

    /// <summary>Reads the folder again, with what was shown before staying until then.</summary>
    public void Resume()
    {
        _paused = false;
        _ = Refresh();
    }

    /// <summary>Reads again. A place that is still waited for is asked for again.</summary>
    public Task Refresh()
    {
        if (Folder.Length == 0) return Task.CompletedTask;
        return _restoring is { } waiting && waiting.Moves == List.Moves
            ? Go(Folder, waiting.Current, expectedFolder: waiting.IsFolder) : Go(Folder);
    }

    public string? ParentFolder => Path.GetDirectoryName(Folder) is { Length: > 0 } parent ? parent : null;

    public void Up()
    {
        if (ParentFolder is { } parent) _ = Go(parent, Path.GetFileName(Folder), expectedFolder: true);
    }

    public void Back() => Step(true);

    public void Forward() => Step(false);

    private void Step(bool back)
    {
        var from = Folder;
        Leave();
        // A locked tab keeps its folder, also when going back: a copy with its history takes the step.
        if (Tabs.Travel(back, from) is not { } folder)
        {
            if (Tabs.Current.Locked && Tabs.Tabs.Count >= TabSet.Most) Note = $"頁籤已鎖定，而且已有 {TabSet.Most} 個頁籤。";
            return;
        }
        _strip.Show(Tabs);
        _ = Go(folder, Path.GetFileName(from), remember: false, expectedFolder: true);
    }

    public async void OpenCurrent()
    {
        var target = Opening;
        if (target == OpenTarget.Parent) { Up(); return; }
        if (List.CurrentEntry is not { } entry) return;
        if (List.Marks.Ambiguous(entry.Name)) { Note = "同名項目重複，請重新讀取資料夾。"; return; }
        if (!SafeNames.IsExact(entry.Name))
        {
            Note = "Windows 會把這個名稱當成另一個檔案，所以不開啟。";
            return;
        }
        if (target == OpenTarget.Folder)
        {
            _ = Go(Path.Combine(Folder, entry.Name));
            return;
        }
        // Also a double click comes here, not only the command.
        if (target == OpenTarget.Refused) { Note = PaneReading.CannotOpen; return; }
        if (Launching.Refusal(Program.Raised, "file.open", true) is { } reason)
        {
            Note = reason;
            return;
        }
        if (!Launching.CanSendFolder(Folder) || !SafeNames.IsReachable(entry.Name))
        {
            Note = "無法把這個路徑原樣交給其他程式，沒有開啟檔案。";
            return;
        }
        var path = Path.Combine(Folder, entry.Name);
        // A second deliberate choice confirms: Enter, a double click or the command. A held Enter is only one.
        if (SafeNames.IsProgram(entry.Name) && _confirming != path)
        {
            Note = $"{SafeNames.EndingOf(entry.Name)} 檔可以執行程式。確定要開啟，請再按一次 Enter（或再按兩下）。";
            _confirming = path;
            return;
        }
        Note = null;
        var visit = _visit;
        var problem = await Helper.Open(Folder, entry.Name);
        if (visit == _visit && !_paused && problem is not null) Note = problem;
    }

    // Order and what is shown.

    /// <summary>A click on a column: again turns the order around; sizes and dates start with the largest.</summary>
    public void SortBy(SortColumn column) =>
        SetOrder(new SortOrder(column, _order.Column == column ? !_order.Descending : column is SortColumn.Size or SortColumn.Modified));

    public async void SetOrder(SortOrder wanted)
    {
        _order = Tabs.Current.Order = wanted;
        TabsChanged?.Invoke();
        // The order of the disk is only known when reading.
        if (wanted.Column == SortColumn.Unsorted) { _ = Refresh(); return; }
        var (listing, visit) = (_listing, _visit);
        // Large folders take longer than one picture on the screen.
        var sorted = await Ordered(listing);
        if (visit == _visit && !_paused && ReferenceEquals(listing, _listing) && wanted == _order)
            Accept(sorted.Listing, null, false, index: sorted);
    }

    public bool ShowsAll => _only == ShowOnly.All;

    public void SetShown(ShowOnly only, Pattern? custom = null)
    {
        _only = only;
        if (custom is not null) _custom = custom;
        ApplyFilter();
    }

    /// <summary>Filters like somebody who types, and returns how long that took without drawing.</summary>
    public TimeSpan FilterBy(string text)
    {
        var start = Stopwatch.GetTimestamp();
        Filter.Text = text;
        if (_applied != text) ApplyFilter();
        return Stopwatch.GetElapsedTime(start);
    }

    private void ApplyFilter()
    {
        List.Moved();
        List.Show(_listing, Matching(_listing), null, false, ParentFolder is not null, filtering: true, selectedOnly: _only == ShowOnly.Selected);
        ShowState();
    }

    private int[]? Matching(Listing listing) => new NameFilter(_applied = Filter.Text ?? "").Apply(listing, _only switch
    {
        ShowOnly.Programs => e => e.IsFolder || SafeNames.IsProgram(e.Name),
        ShowOnly.Custom => e => e.IsFolder || _custom.Matches(e.Name),
        _ => null,
    });

    private void Accept(Listing listing, string? current, bool newFolder, bool fromTop = false, bool requireCurrent = false,
        RowIndex? index = null, bool? expectedFolder = null)
    {
        _listing = listing;
        List.Show(listing, Matching(listing), current, newFolder, ParentFolder is not null, fromTop: fromTop,
            requireCurrent: requireCurrent, selectedOnly: _only == ShowOnly.Selected, index: index, expectedFolder: expectedFolder);
        ShowState();
    }

    private void ShowState()
    {
        var (files, folders, size, allFiles, allFolders, allSize) = List.Totals();
        var problem = _reading.Stale ?? _listing.Problem;
        _note.Text = Note is not null && problem is not null ? $"{problem}　{Note}" : Note ?? problem;
        Avalonia.Automation.AutomationProperties.SetName(_note, _note.Text ?? "");
        _note.IsVisible = _note.Text is not null;
        var selected = files + folders;
        var text = selected > 0 ? $"{selected:N0} 個已選，{FileList.ShowSize(size)}" : "";
        // First, where a narrow pane cannot cut it off.
        if (List.Marks.Count - selected is var hidden and > 0)
            text = $"另有 {hidden:N0} 個已選取但被篩掉{(List.HasStacks ? "或收在版本疊裡" : "")}　{text}";
        if (_reading.Busy) text += _listing.Count == 0 ? "　讀取中" : "　更新中，內容可能是舊的";
        if (List.Marks.HasAmbiguousNames) text += "　同名項目重複，請重新讀取資料夾";
        if (List.Doubt is { } doubt) text += $"　{doubt}";
        if (List.Suggested is var (other, count)) text += $"　「{SafeNames.Shown(other)}」{(count > 1 ? $"等 {count:N0} 個" : "")}可能是同一份文件";
        if (List.StackingFailed) text += "　版本分組失敗，清單照原樣顯示";
        _state.Text = text.Trim('　');
        Avalonia.Automation.AutomationProperties.SetAutomationId(_totals, ReadyForFiles ? "PaneTotals" : "PendingPaneTotals");
        _totals.Text = $"{(allFolders > 0 ? $"{allFolders:N0} 個資料夾、" : "")}{allFiles:N0} 個檔案，{FileList.ShowSize(allSize)}"
            + ((List.ShowsFiltered) ? $"（共 {_listing.Count:N0} 項）" : "");
    }
}

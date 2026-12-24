using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>One half of the window: a folder, its lines, and a box that filters them.</summary>
internal sealed class PaneView : Border
{
    private static readonly FolderMemory Memory = new();

    private readonly TextBlock _path = new() { FontSize = 14, TextTrimming = TextTrimming.PrefixCharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _state = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _note = new() { FontSize = 13, Padding = new Thickness(14, 8), TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Border _foot = new() { Height = 40, Padding = new Thickness(14, 0, 8, 0), BorderThickness = new Thickness(0, 1, 0, 0) };
    private readonly Stack<string> _back = new();
    private CancellationTokenSource _stop = new();
    private Listing _listing = Listing.Empty;
    private SortOrder _order = new(SortColumn.Name, false);
    private int _visit;
    private Task _settled = Task.CompletedTask;
    private bool _reading, _paused;
    private string _applied = "";
    private string? _confirming;
    private Look _look = Look.For(null);

    public PaneView()
    {
        var bar = new ScrollBar { Orientation = Orientation.Vertical, AllowAutoHide = false, Width = 14 };
        List = new FileList(bar);
        Filter = new TextBox { PlaceholderText = "直接打字篩選", Width = 190, MinHeight = 28, Height = 28, FontSize = 13, Padding = new Thickness(8, 4), VerticalAlignment = VerticalAlignment.Center };
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1.5);
        ClipToBounds = true;
        var head = new Border { Height = 38, Padding = new Thickness(14, 0), Child = _path };
        var foot = new DockPanel();
        DockPanel.SetDock(Filter, Dock.Right);
        foot.Children.AddRange([Filter, _state]);
        _foot.Child = foot;
        var body = new DockPanel();
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(_foot, Dock.Bottom);
        DockPanel.SetDock(_note, Dock.Bottom);
        DockPanel.SetDock(bar, Dock.Right);
        body.Children.AddRange([head, _foot, _note, bar, List]);
        Child = body;

        Filter.TextChanged += (_, _) => { if ((Filter.Text ?? "") != _applied) ApplyFilter(); };
        List.HeadPressed += SortBy;
        List.Opened += OpenCurrent;
        List.CurrentChanged += ShowState;
    }

    public FileList List { get; }
    public TextBox Filter { get; }
    public string Folder { get; private set; } = "";

    /// <summary>Text for the user that is not about the folder, until the next key.</summary>
    public string? Note { get; set { field = value; _confirming = null; ShowState(); } }

    public bool Active
    {
        get => List.Active;
        set
        {
            List.Active = value;
            BorderBrush = value ? _look.Accent : _look.Line;
        }
    }

    public void UseLook(Look look)
    {
        _look = look;
        Background = look.Pane;
        _path.Foreground = look.Ink;
        _state.Foreground = look.Muted;
        _note.Foreground = look.Warning;
        _foot.BorderBrush = look.Line;
        List.UseLook(look);
        Filter.Resources["TextControlBorderBrushFocused"] = look.Accent;
        Active = Active;
    }

    /// <summary>
    /// Shows a folder. The task ends when its first content is shown; with fresh = true that is content from the disk.
    /// The window never waits: content from an earlier visit comes first, and reading goes on elsewhere.
    /// </summary>
    public async Task Go(string folder, string? current = null, bool fresh = false, bool remember = true)
    {
        if (!SafeNames.IsOrdinaryPath(folder))
        {
            Note = "不能開啟這種路徑。";
            return;
        }
        var newFolder = folder != Folder;
        if (newFolder && remember && Folder.Length > 0) _back.Push(Folder);
        var visit = ++_visit;
        _stop.Cancel();
        _stop = new CancellationTokenSource();
        var stop = _stop.Token;
        Folder = folder;
        _path.Text = SafeNames.Shown(folder);
        _reading = true;
        if (newFolder) Filter.Text = "";
        Note = null;

        var first = new TaskCompletionSource();
        if (newFolder)
        {
            var earlier = fresh ? null : Memory.Find(folder);
            Accept(earlier is null || earlier.Order == _order ? earlier ?? Listing.Empty : earlier.SortBy(_order), current, true);
            if (earlier is not null) first.SetResult();
        }
        if (_paused)
        {
            // Nothing is read while the window is hidden; Resume reads this folder.
            _reading = false;
            ShowState();
            return;
        }
        if (first.Task.IsCompleted)
        {
            // Draws what was there before, and only then uses the processor for reading.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            if (visit != _visit || _paused) return;
        }
        var order = _order;
        // A thread of its own, because a server that is gone can hold it for a minute.
        _settled = Task.Factory.StartNew(() => FolderReader.Read(folder, order,
                soFar => Dispatcher.UIThread.Post(() =>
                {
                    // Content from an earlier visit is more complete than the first part of the new one.
                    if (visit != _visit || !newFolder || first.Task.IsCompleted && _listing.Count > soFar.Count) return;
                    Accept(soFar, null, false);
                    first.TrySetResult();
                }), stop), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
            .ContinueWith(read => Dispatcher.UIThread.Post(() =>
            {
                if (visit != _visit || read.IsFaulted || read.IsCanceled) { first.TrySetResult(); return; }
                _reading = false;
                var listing = read.Result.Order == _order ? read.Result : read.Result.SortBy(_order);
                if (listing.Problem is null) Memory.Keep(folder, listing);
                // When a server cannot be reached, what was there before stays, marked as old.
                if (listing.Problem is null || listing.Count > 0 || _listing.Count == 0) Accept(listing, current, false);
                else Note = $"{listing.Problem}目前顯示的是上次的內容。";
                first.TrySetResult();
            }), TaskScheduler.Default);
        await first.Task;
    }

    /// <summary>Ends when everything in the folder is shown.</summary>
    public Task Settled => _settled;

    /// <summary>Shows made-up files that are not on any disk, to measure drawing.</summary>
    public void ShowSample(Listing listing)
    {
        ++_visit;
        _stop.Cancel();
        _reading = false;
        Filter.Text = "";
        (Folder, _path.Text) = ("", "測量中");
        Accept(listing.SortBy(_order), null, true);
    }

    /// <summary>Stops reading, and forgets that a program was about to be opened.</summary>
    public void Pause()
    {
        _paused = true;
        _stop.Cancel();
        _reading = false;
        Note = null;
    }

    /// <summary>Reads the folder again, with what was shown before staying until then.</summary>
    public void Resume()
    {
        _paused = false;
        _ = Refresh();
    }

    public Task Refresh() => Folder.Length > 0 ? Go(Folder) : Task.CompletedTask;

    public void Up()
    {
        if (Path.GetDirectoryName(Folder) is { Length: > 0 } parent) _ = Go(parent, Path.GetFileName(Folder));
    }

    public void Back()
    {
        if (_back.TryPop(out var folder)) _ = Go(folder, Path.GetFileName(Folder), remember: false);
    }

    public async void OpenCurrent()
    {
        if (List.CurrentEntry is not { } entry) return;
        if (!SafeNames.IsExact(entry.Name))
        {
            Note = "Windows 會把這個名稱當成另一個檔案，所以不開啟。";
            return;
        }
        if (entry.IsFolder)
        {
            _ = Go(Path.Combine(Folder, entry.Name));
            return;
        }
        var path = Path.Combine(Folder, entry.Name);
        if (SafeNames.IsProgram(entry.Name) && _confirming != path)
        {
            Note = $"{SafeNames.EndingOf(entry.Name)} 檔可以執行程式。確定要開啟，請再按一次 Enter。";
            _confirming = path;
            return;
        }
        Note = null;
        var problem = await Helper.Open(Folder, entry.Name);
        if (problem is not null) Note = problem;
    }

    public async void SortBy(SortColumn column)
    {
        _order = new SortOrder(column, _order.Column == column ? !_order.Descending : column is SortColumn.Size or SortColumn.Modified);
        var (listing, order, visit) = (_listing, _order, _visit);
        // Large folders take longer than one picture on the screen.
        var sorted = listing.Count < 1000 ? listing.SortBy(order) : await Task.Run(() => listing.SortBy(order));
        if (visit == _visit && ReferenceEquals(listing, _listing) && order == _order) Accept(sorted, null, false);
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
        List.Show(_listing, Matching(_listing), null, false);
        ShowState();
    }

    private int[]? Matching(Listing listing) => new NameFilter(_applied = Filter.Text ?? "").Apply(listing);

    private void Accept(Listing listing, string? current, bool newFolder)
    {
        _listing = listing;
        List.Show(listing, Matching(listing), current, newFolder);
        ShowState();
    }

    private void ShowState()
    {
        var (files, size) = List.MarkedTotal();
        _note.Text = Note ?? _listing.Problem;
        _note.IsVisible = _note.Text is not null;
        _state.Text = (files > 0 ? $"已選 {files:N0} 個，{FileList.ShowSize(size)}"
                : (List.Count == _listing.Count ? $"共 {_listing.Count:N0} 項" : $"符合 {List.Count:N0} 項，共 {_listing.Count:N0} 項")
                + (!_reading ? "" : _listing.Count == 0 ? "　讀取中" : "　更新中，內容可能是舊的"));
    }
}

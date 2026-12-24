using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

internal sealed partial class MainWindow : Window
{
    private const double DragDistance = 6;

    private readonly StartOptions _options;
    private readonly PaneView _left = new(), _right = new();
    private readonly CommandBox _command;
    private readonly StackPanel _side = new() { Width = 168, Margin = new Thickness(10, 8, 10, 8), Spacing = 2 };
    private readonly TextBlock _keys = new()
    {
        FontSize = 13, Margin = new Thickness(16, 0), VerticalAlignment = VerticalAlignment.Center,
        Text = "Tab 換窗格　Enter 開啟　Backspace 上一層　Insert 選取　Ctrl A 全選　Ctrl R 重新讀取　Ctrl K 前往或找檔案　速度試作版，不會改動任何檔案",
    };
    private readonly Button _bench = new() { Content = "測量這個資料夾", Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Focusable = false };
    private readonly Button _setup = new() { Content = "設定", Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Focusable = false };
    private readonly TextBlock _warning = new() { FontSize = 13, Margin = new Thickness(16, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TaskCompletionSource<(int Count, double Milliseconds)> _drives = new();
    private List<(string Name, bool Network)> _shownDrives = [];
    private int _places;
    private bool _measuring;
    private PaneView _active;
    private int _placeClicks;
    private (PointerPressedEventArgs Press, Point At, PaneView Pane)? _drag;

    public MainWindow(StartOptions options, SingleInstance? instance)
    {
        (_options, _instance) = (options, instance);
        _active = _left;
        Title = $"FastFiles {Program.Version} 速度試作";
        var (width, height) = (1280.0, 760.0);
        if (Screens.Primary is { } screen)
        {
            // Leaves room for the title bar.
            width = Math.Min(width, screen.WorkingArea.Width / screen.Scaling);
            height = Math.Min(height, screen.WorkingArea.Height / screen.Scaling - 40);
        }
        (Width, Height, MinWidth, MinHeight) = (width, height, Math.Min(760, width), Math.Min(420, height));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = Look.Font;
        _command = new CommandBox(this);

        var top = new Panel { Height = 52, Children = { _command } };
        var bottom = new DockPanel { Height = 44 };
        DockPanel.SetDock(_bench, Dock.Right);
        DockPanel.SetDock(_setup, Dock.Right);
        _setup.IsVisible = instance is not null;
        _setup.Click += (_, _) => Run(OpenSettings());
        bottom.Children.AddRange([_bench, _setup, _warning, _keys]);
        _keys.TextTrimming = TextTrimming.CharacterEllipsis;
        var panes = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,10,*,10") };
        Grid.SetColumn(_left, 1);
        Grid.SetColumn(_right, 3);
        panes.Children.AddRange([_side, _left, _right]);
        var all = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        all.Children.AddRange([top, bottom, panes]);
        Content = all;

        foreach (var pane in (PaneView[])[_left, _right])
        {
            pane.Filter.GotFocus += (_, _) => Activate(pane);
            pane.List.PointerPressed += (_, e) => Pressed(pane, e);
            pane.List.PointerMoved += (_, e) => Moved(e);
            pane.List.PointerReleased += (_, e) => Released(pane, e);
        }
        _bench.Click += async (_, _) => await MeasureActive();
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        ActualThemeVariantChanged += (_, _) => UseLook();
        AddPlaces();
        _places = _side.Children.Count;
        UseLook();
        PrepareBackground();
        // Not verified: a folder on a server must not hold up the window.
        Timing.ShellWasLoaded = UserFolder.ShellLoaded;
        var lookup = Stopwatch.GetTimestamp();
        var home = UserFolder.Find();
        Timing.HomeLookup = Stopwatch.GetElapsedTime(lookup).TotalMilliseconds;
        var folders = options.Folders;
        Timing.WindowBuilt = Timing.SinceProcessStart;
        if (options.BenchFile is null)
        {
            Activated += (_, _) => Timing.UseExactSteps(true);
            Deactivated += (_, _) => Timing.UseExactSteps(false);
        }
        _ = ShowFirst(folders.Length > 0 ? folders[0] : home, folders.Length > 1 ? folders[1] : home);
    }

    public PaneView ActivePane => _active;
    public PaneView LeftPane => _left;

    /// <summary>Ends when the drives are in the side bar, with their number and how long Windows took to list them.</summary>
    public Task<(int Count, double Milliseconds)> Drives => _drives.Task;

    private async Task ShowFirst(string left, string right)
    {
        var opened = new TaskCompletionSource();
        // Also raised each time the window is shown again.
        Opened += (_, _) => opened.TrySetResult();
        var reading = FirstContent(_left.Go(left));
        await opened.Task;
        Timing.WindowOpened = Timing.SinceProcessStart;
        Activate(_left);
        _left.Filter.Focus();
        // Not awaited, and before the first folder is read: a server that is gone must not leave the side bar without drives.
        _ = AddDrives();
        Run(StartResident());
        await reading;
        await Bench.Rendered(this);
        Timing.FirstFolder = Timing.SinceProcessStart;
        if (_options.Mode is "" or "--bench") await _right.Go(right);
        if (_options.BenchFile is not { } file) return;
        var failed = false;
        try { await WriteNew(file, _options.Mode switch
        {
            "--time-start" => $"{Timing.FirstFolder:F0}",
            "--drawing" => await Bench.Drawing(this),
            "--compare" => await Bench.CompareDrawing(),
            _ => await Bench.Run(this, _options.Folders) + await Bench.CompareStarts(),
        }); }
        catch (Exception e)
        {
            failed = true;
            await WriteNew(file, $"FAILED {e}");
        }
        if (Environment.GetEnvironmentVariable("FASTFILES_KEEP_OPEN") is null || failed) Close();
    }

    /// <summary>After the first picture, so that the start is not held up.</summary>
    private async Task StartResident()
    {
        await Bench.Rendered(this);
        StartBackground();
    }

    private static async Task FirstContent(Task reading)
    {
        await reading;
        Timing.FirstContent = Timing.SinceProcessStart;
    }

    /// <summary>Never replaces a file that exists, whatever the command line says.</summary>
    private static async Task WriteNew(string file, string text)
    {
        await using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
        await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
    }

    private async Task MeasureActive()
    {
        var folder = _active.Folder;
        _bench.IsEnabled = false;
        // Closing during a measurement ends the program, as without the background.
        _measuring = true;
        try
        {
            _active.Note = "測量中，約兩三分鐘。視窗會自動開關幾次，請先不要操作。";
            var text = await Bench.Run(this, [folder]) + await Bench.CompareDrawing() + await Bench.CompareStarts();
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastFiles", "測速結果.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, text);
            new ResultWindow(text, file).Show(this);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _active.Note = "無法儲存測速結果。"; }
        finally
        {
            _bench.IsEnabled = true;
            _measuring = false;
            if (_active.Folder != folder) _ = _active.Go(folder, remember: false);
            _active.Filter.Focus();
        }
    }

    private void UseLook()
    {
        var look = Look.For(ActualThemeVariant);
        Background = look.Back;
        Foreground = look.Ink;
        _keys.Foreground = look.Muted;
        _warning.Foreground = look.Warning;
        foreach (var title in _side.Children.OfType<TextBlock>()) title.Foreground = look.Muted;
        _left.UseLook(look);
        _right.UseLook(look);
        _command.UseLook(look);
    }

    private void Activate(PaneView pane)
    {
        _active = pane;
        _left.Active = pane == _left;
        _right.Active = pane == _right;
    }

    /// <summary>
    /// The fixed places. Their paths are looked up only on a click, and elsewhere, because Windows may have to ask a server.
    /// </summary>
    private void AddPlaces()
    {
        static string Special(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
        AddTitle("常用");
        AddPlace("桌面", () => _ = GoWhenFound(() => Special(Environment.SpecialFolder.DesktopDirectory)));
        AddPlace("文件", () => _ = GoWhenFound(() => Special(Environment.SpecialFolder.MyDocuments)));
        AddPlace("下載", () => _ = GoWhenFound(() => Special(Environment.SpecialFolder.UserProfile) is { Length: > 0 } home ? Path.Combine(home, "Downloads") : ""));
        AddPlace("使用者資料夾", () => _ = GoWhenFound(() => Special(Environment.SpecialFolder.UserProfile)));
    }

    private void AddTitle(string text) =>
        _side.Children.Add(new TextBlock { Text = text, FontSize = 12, Foreground = Look.For(ActualThemeVariant).Muted, Margin = new Thickness(10, 12, 0, 4) });

    private void AddPlace(string text, Action go)
    {
        var button = new Button
        {
            Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent, FontSize = 14,
            Padding = new Thickness(10, 6), Focusable = false,
        };
        button.Click += (_, _) =>
        {
            // The last click wins, also over a folder that is still being looked for.
            _placeClicks++;
            go();
        };
        _side.Children.Add(button);
    }

    /// <summary>Only finds the path; going there checks it and tells what is wrong with the folder.</summary>
    private async Task GoWhenFound(Func<string> find)
    {
        var (click, pane, before) = (_placeClicks, _active, _active.Folder);
        var folder = await Elsewhere(find);
        // A late answer must not pull the user away from where they went in the meantime.
        if (click != _placeClicks || pane != _active || pane.Folder != before) return;
        if (folder.Length == 0) _active.Note = "找不到這個資料夾。";
        else GoTo(folder);
    }

    /// <summary>
    /// Added once the window has been drawn, without waiting for the first folder, at the end of the side bar, so that
    /// nothing else moves.
    /// </summary>
    private async Task AddDrives()
    {
        await Bench.Rendered(this);
        var (drives, milliseconds) = await Elsewhere(ListDrives);
        ShowDrives(drives);
        _drives.TrySetResult((drives.Count, milliseconds));
    }

    /// <summary>Drives can come and go while the program waits in the background.</summary>
    private async Task RefreshDrives() => ShowDrives((await Elsewhere(ListDrives)).Drives);

    private void ShowDrives(List<(string Name, bool Network)> drives)
    {
        if (drives.SequenceEqual(_shownDrives)) return;
        _shownDrives = drives;
        _side.Children.RemoveRange(_places, _side.Children.Count - _places);
        if (drives.Count > 0) AddTitle("磁碟機");
        foreach (var (name, network) in drives)
            AddPlace(network ? $"網路磁碟 {name[..2]}" : $"磁碟 {name[..2]}", () => GoTo(name));
    }

    private static (List<(string Name, bool Network)> Drives, double Milliseconds) ListDrives()
    {
        var start = Stopwatch.GetTimestamp();
        var drives = new List<(string, bool)>();
        if (OperatingSystem.IsWindows())
        {
            // Only the letter and the kind: asking for more makes Windows wait for servers that are gone.
            try
            {
                foreach (var drive in DriveInfo.GetDrives()) drives.Add((drive.Name, drive.DriveType == DriveType.Network));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return (drives, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    /// <summary>A thread of its own, because a server that is gone can hold it for a minute.</summary>
    private static Task<T> Elsewhere<T>(Func<T> work) =>
        Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public void GoTo(string folder, string? current = null)
    {
        _ = _active.Go(folder, current);
        _active.Filter.Focus();
    }

    /// <summary>
    /// The filter box always has the keyboard, so that every input method works from the first key. The keys that
    /// move in the list are taken out here, before the box sees them.
    /// </summary>
    private void Keys(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && e.KeyModifiers == KeyModifiers.Control)
        {
            _command.Open();
            e.Handled = true;
            return;
        }
        // The input method uses these keys itself while it composes a word.
        if (e.Key == Key.ImeProcessed || !_active.Filter.IsFocused) return;
        var list = _active.List;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var empty = string.IsNullOrEmpty(_active.Filter.Text);
        if (_active.Note is not null && e.Key is not (Key.LeftCtrl or Key.Enter)) _active.Note = null;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Up when e.KeyModifiers == KeyModifiers.Alt: _active.Up(); break;
            case Key.Down: list.MoveTo(list.Current + 1, shift); break;
            case Key.Up: list.MoveTo(list.Current - 1, shift); break;
            case Key.PageDown: list.PageBy(1, shift); break;
            case Key.PageUp: list.PageBy(-1, shift); break;
            case Key.Home when empty: list.MoveTo(0, shift); break;
            case Key.End when empty: list.MoveTo(list.Count - 1, shift); break;
            case Key.Enter: _active.OpenCurrent(); break;
            case Key.Back when empty: _active.Up(); break;
            case Key.Left when e.KeyModifiers == KeyModifiers.Alt: _active.Back(); break;
            case Key.Insert: list.ToggleMark(list.Current); list.MoveTo(list.Current + 1); break;
            case Key.A when control && empty: list.MarkAll(); break;
            case Key.R when control: _ = _active.Refresh(); break;
            case Key.Escape when !empty: _active.Filter.Text = ""; break;
            case Key.Escape: list.ClearMarks(); break;
            case Key.Tab: (_active == _left ? _right : _left).Filter.Focus(); break;
            case Key.Apps or Key.F10 when e.Key == Key.Apps || shift: _ = ShowMenu(_active, list.CurrentPoint); break;
            default: e.Handled = false; break;
        }
    }

    private void Pressed(PaneView pane, PointerPressedEventArgs e)
    {
        pane.Note = null;
        pane.Filter.Focus();
        var at = e.GetPosition(pane.List);
        _drag = e.GetCurrentPoint(pane.List).Properties.IsLeftButtonPressed && pane.List.RowAt(at) >= 0 ? (e, at, pane) : null;
        e.Handled = true;
    }

    private async void Moved(PointerEventArgs e)
    {
        if (_drag is not { } drag) return;
        var moved = e.GetPosition(drag.Pane.List) - drag.At;
        if (Math.Abs(moved.X) < DragDistance && Math.Abs(moved.Y) < DragDistance) return;
        _drag = null;
        var data = new DataTransfer();
        foreach (var name in drag.Pane.List.Chosen())
        {
            // Windows would give the other program a different file.
            if (!SafeNames.IsExact(name)) continue;
            var path = Path.Combine(drag.Pane.Folder, name);
            IStorageItem? item = await StorageProvider.TryGetFileFromPathAsync(path);
            item ??= await StorageProvider.TryGetFolderFromPathAsync(path);
            if (item is not null) data.Add(DataTransferItem.CreateFile(item));
        }
        // Only copying is offered, so that no other program can move files away.
        if (data.Items.Count > 0) await DragDrop.DoDragDropAsync(drag.Press, data, DragDropEffects.Copy);
    }

    private void Released(PaneView pane, PointerReleasedEventArgs e)
    {
        _drag = null;
        if (e.InitialPressMouseButton == MouseButton.Right && pane.List.RowAt(e.GetPosition(pane.List)) >= 0) _ = ShowMenu(pane, e.GetPosition(pane.List));
    }

    private async Task ShowMenu(PaneView pane, Point at)
    {
        var names = pane.List.Chosen();
        if (names.Length == 0) return;
        var screen = pane.List.PointToScreen(at);
        pane.Note = await Helper.ShowMenu(pane.Folder, names, screen.X, screen.Y);
    }
}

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
    private PaneView _active;
    private (PointerPressedEventArgs Press, Point At, PaneView Pane)? _drag;

    public MainWindow(StartOptions options)
    {
        _options = options;
        _active = _left;
        Title = "FastFiles 速度試作";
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
        bottom.Children.AddRange([_bench, _keys]);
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
        UseLook();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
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

    private async Task ShowFirst(string left, string right)
    {
        var opened = new TaskCompletionSource();
        Opened += (_, _) => opened.SetResult();
        var reading = _left.Go(left);
        await opened.Task;
        Timing.WindowOpened = Timing.SinceProcessStart;
        Activate(_left);
        _left.Filter.Focus();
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
            _ => await Bench.Run(this, _options.Folders),
        }); }
        catch (Exception e)
        {
            failed = true;
            await WriteNew(file, $"FAILED {e}");
        }
        if (Environment.GetEnvironmentVariable("FASTFILES_KEEP_OPEN") is null || failed) Close();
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
        try
        {
            _active.Note = "測量中，約兩分鐘。視窗會自動開關幾次，請先不要操作。";
            var text = await Bench.Run(this, [folder]) + await Bench.CompareDrawing();
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastFiles", "測速結果.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, text);
            new ResultWindow(text, file).Show(this);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _active.Note = "無法儲存測速結果。"; }
        finally
        {
            _bench.IsEnabled = true;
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

    private void AddPlaces()
    {
        var look = Look.For(ActualThemeVariant);
        void Title(string text) => _side.Children.Add(new TextBlock { Text = text, FontSize = 12, Foreground = look.Muted, Margin = new Thickness(10, 12, 0, 4) });
        void Place(string text, string folder)
        {
            if (folder.Length == 0) return;
            var button = new Button
            {
                Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent, FontSize = 14,
                Padding = new Thickness(10, 6), Focusable = false,
            };
            button.Click += (_, _) => GoTo(folder);
            _side.Children.Add(button);
        }
        Title("常用");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Place("桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Place("文件", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Place("下載", Path.Combine(home, "Downloads"));
        Place("使用者資料夾", home);
        if (!OperatingSystem.IsWindows()) return;
        Title("磁碟機");
        // Only the letter and the kind: asking for more makes Windows wait for servers that are gone.
        foreach (var drive in DriveInfo.GetDrives())
            Place(drive.DriveType == DriveType.Network ? $"網路磁碟 {drive.Name[..2]}" : $"磁碟 {drive.Name[..2]}", drive.Name);
    }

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

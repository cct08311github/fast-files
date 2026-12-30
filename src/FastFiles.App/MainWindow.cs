using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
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
    private readonly StartOptions _options;
    private readonly ListStyle _style = new();
    private readonly IClipboardText _clipboard;
    private readonly PaneView _left, _right;
    private readonly Grid _panes = new() { Margin = new Thickness(Tokens.Gap, 0) };
    private readonly CommandBox _command;
    private readonly ButtonBar _keyBar, _settingsWord, _workspace;
    private readonly TextBlock _warning = new() { FontSize = Tokens.Small, Margin = new Thickness(Tokens.Wide, Tokens.Tight), TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TaskCompletionSource<(int Count, double Milliseconds)> _drivesListed = new();
    private List<Drives.Drive> _drives = [];
    // Replaced by test programs on computers without drive letters.
    private Func<List<Drives.Drive>> _driveList = Drives.List;
    private bool _measuring, _stacked;
    private static readonly HeldKey Enter = new();
    private static readonly Dictionary<Key, HeldKey> FileKeys = [];
    private readonly string? _dataFolder;
    private PaneView _active;
    private int _placeClicks;
    private readonly PressTracker<(PointerPressedEventArgs Args, PaneView Pane, int Visit)> _press = new();
    private readonly OutgoingDrag<IStorageItem> _outgoing = new(() => Program.Reports?.Report(DiagnosticStage.Interface));

    /// <summary>
    /// Every window, box and menu sees this first: a held Enter is one press wherever it goes, also into what opens or
    /// closes because of it.
    /// </summary>
    static MainWindow()
    {
        InputElement.KeyDownEvent.AddClassHandler<TopLevel>((_, e) =>
        {
            if (e.Key == Key.Enter && Enter.Down(e)) e.Handled = true;
            // Count even text edits. A held Ctrl+X must never become a cut of files after emptying the filter.
            if (FileKeys.TryGetValue(e.Key, out var held)) held.Down(e);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        InputElement.KeyUpEvent.AddClassHandler<TopLevel>((_, e) =>
        {
            if (e.Key == Key.Enter) Enter.Up();
            if (FileKeys.TryGetValue(e.Key, out var held)) held.Up();
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial short GetKeyState(int key);

    // A key can be released in another window. Keep suppressing a key that is still down on return.
    private static void CheckFileKeys()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var (key, held) in FileKeys)
        {
            var code = Avalonia.Win32.Input.KeyInterop.VirtualKeyFromKey(key);
            if (code > 0) held.OnActivation(GetKeyState(code) < 0);
        }
    }

    public MainWindow(StartOptions options, SingleInstance? instance)
    {
        (_options, _instance) = (options, instance);
        _clipboard = options.Clipboard ?? new WindowClipboard(this);
        _paneClipboard = new PaneClipboard(this);
        _left = new PaneView(_style);
        _right = new PaneView(_style);
        _active = _left;
        var (width, height) = (Tokens.Window, Tokens.WindowHigh);
        if (Screens.Primary is { } screen)
        {
            // Leaves room for the title bar.
            width = Math.Min(width, screen.WorkingArea.Width / screen.Scaling);
            height = Math.Min(height, screen.WorkingArea.Height / screen.Scaling - Tokens.TitleBar);
        }
        (Width, Height, MinWidth, MinHeight) = (width, height, Math.Min(Tokens.LeastWindow, width), Math.Min(Tokens.LeastWindowHigh, height));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = Look.Font;
        _command = new CommandBox(this);
        BuildCommands();
        _keyBar = BuildKeyBar();
        _workspace = new ButtonBar(("", "工作區", () => Do("workspace.manage")))
        { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Thickness(Tokens.Gap, 0) };
        _workspace.Call(0, "儲存與切換工作區");
        // In sight without knowing Ctrl K: settings is what somebody new looks for.
        _settingsWord = new ButtonBar(("", "設定", () => Do("tools.settings")))
        { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Margin = new Thickness(Tokens.Gap, 0) };

        // One line on top and one bar at the bottom; no menus and no toolbar.
        var top = new Grid { Height = Tokens.TopBar, ColumnDefinitions = new ColumnDefinitions("*,Auto,*") };
        Grid.SetColumn(_command, 1);
        Grid.SetColumn(_settingsWord, 2);
        top.Children.AddRange([_workspace, _command, _settingsWord]);
        _keyBar.Margin = new Thickness(Tokens.Gap, Tokens.Tight);
        _keyBar.Height = Tokens.BarHeight - 2 * Tokens.Tight;
        var bottom = new StackPanel { Children = { _warning, _keyBar } };
        _panes.Children.AddRange([_left, _right]);
        Arrange(false);
        var all = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        all.Children.AddRange([top, bottom, _panes]);
        Content = all;

        foreach (var pane in (PaneView[])[_left, _right])
        {
            pane.Filter.GotFocus += (_, _) => Activate(pane);
            pane.Filter.AddHandler(KeyUpEvent, FilterKeyUp, RoutingStrategies.Tunnel);
            // A click anywhere on a pane makes it the one that keys and commands work on.
            pane.AddHandler(PointerPressedEvent, (_, e) =>
            {
                pane.Filter.Focus();
                // Before the list handles the press. A press on the same row keeps a question that waits for an answer.
                if (pane.List.RowAt(e.GetPosition(pane.List)) != pane.List.Current) pane.Note = null;
            }, RoutingStrategies.Tunnel);
            void Changed() { if (pane == _active) _preview?.Update(); }
            pane.List.CurrentChanged += Changed;
            pane.List.ViewportChanged += Changed;
            pane.ListingInvalidated += () =>
            {
                if (pane == _active) CancelPress();
                Changed();
            };
            pane.List.PointerPressed += (_, e) => Pressed(pane, e);
            pane.List.PointerMoved += (_, e) => Moved(pane, e);
            pane.List.PointerReleased += (_, e) => Released(pane, e);
            pane.List.PointerCaptureLost += (_, _) => CancelPress();
            pane.DriveMenuAsked += ShowDriveMenu;
            pane.TabMenuAsked += ShowTabMenu;
            pane.TabsChanged += TabsChanged;
        }
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        Activated += (_, _) => CheckFileKeys();
        // The key may be let go in another program. A box or dialog of our own taking over is not that.
        Deactivated += (_, _) => Dispatcher.UIThread.Post(() => { if (!IsActive && !OwnedWindows.Any(w => w.IsActive)) Enter.Up(); });
        _style.SetDeviceScale(RenderScaling);
        ScalingChanged += (_, _) => _style.SetDeviceScale(RenderScaling);
        ActualThemeVariantChanged += (_, _) => UseLook();
        if (Application.Current?.PlatformSettings is { } platform) platform.ColorValuesChanged += (_, _) => UseLook();
        PrepareBackground();
        // Not verified: a folder on a server must not hold up the window.
        Timing.ShellWasLoaded = UserFolder.ShellLoaded;
        var lookup = Stopwatch.GetTimestamp();
        var home = UserFolder.Find();
        Timing.HomeLookup = Stopwatch.GetElapsedTime(lookup).TotalMilliseconds;
        _dataFolder = options.DataFolder ?? UserFolder.LocalData(home);
        RestoreState(home);
        UseLook();
        Timing.WindowBuilt = Timing.SinceProcessStart;
        if (!options.Measuring)
        {
            Activated += (_, _) => Timing.UseExactSteps(true);
            Deactivated += (_, _) =>
            {
                Timing.UseExactSteps(false);
                SaveState();
            };
        }
        PrepareDropTargets();
        _ = ShowFirst();
    }

    public PaneView ActivePane => _active;
    private PaneView Other => _active == _left ? _right : _left;

    /// <summary>Ends when the drives are listed, with their number and how long Windows took.</summary>
    public Task<(int Count, double Milliseconds)> DrivesListed => _drivesListed.Task;

    private async Task ShowFirst()
    {
        var opened = new TaskCompletionSource();
        // Also raised each time the window is shown again.
        Opened += (_, _) => opened.TrySetResult();
        var reading = FirstContent(_left.ShowTab());
        // A left folder on a server must not keep the right side waiting.
        var apart = !_options.Measuring && Program.IsOnServer(_left.Folder);
        await opened.Task;
        Timing.WindowOpened = Timing.SinceProcessStart;
        var first = _restoredActive == 1 ? _right : _left;
        Activate(first);
        first.Filter.Focus();
        _style.SetDeviceScale(RenderScaling);
        // Not awaited, and before the first folder is read: a server that is gone must not leave the pane without drives.
        _ = ListDrives();
        Run(StartResident());
        if (apart) await Bench.Rendered(this);
        else await reading;
        await Bench.Rendered(this);
        Timing.FirstFolder = Timing.SinceProcessStart;
        if (!_options.Measuring)
        {
            await _right.ShowTab();
            // Said once, after the reading that would clear it.
            if (_stateNote is not null) first.Note = _stateNote;
            return;
        }
        try
        {
#if FASTFILES_MEASURE
            if (_options.Mode == MeasurementMode.Bench) await _right.ShowTab();
            // A start without both overlays registered is not the start that is to be measured.
            if (_options.Mode == MeasurementMode.Startup
                && !(OperatingSystem.IsWindows() && _drops is [{ Pad.Ready: true }, { Pad.Ready: true }]))
                throw new InvalidOperationException();
#endif
            var text = _options.Mode switch
            {
                MeasurementMode.Frames => await Bench.Drawing(this),
#if FASTFILES_MEASURE
                MeasurementMode.Startup or MeasurementMode.StartupBare => $"{Timing.FirstFolder:F0}",
                MeasurementMode.Compare => await Bench.CompareDrawing(),
                MeasurementMode.Bench => await Bench.Run(this, _options.Folders) + await Bench.CompareStarts(),
#endif
                _ => throw new InvalidOperationException(),
            };
            await using var output = Console.OpenStandardOutput();
            await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
        }
        catch (Exception)
        {
            // This is a measurement process only. A failed measurement never supplies a result file or a stack trace.
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown(1);
            return;
        }
        Close();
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

    private async Task MeasureActive()
    {
        if (_measuring || _options.Measuring) return;
        if (Program.Raised)
        {
            _active.Note = Launching.RaisedReason;
            return;
        }
        // The user may go to the other pane meanwhile.
        var pane = _active;
        var folder = pane.Folder;
        // Saved before: the measurement moves about, and none of that is to be remembered.
        SaveState();
        // Closing during a measurement ends the program, as without the background.
        CloseQuick();
        // Their searches would be measured too.
        var searches = Task.WhenAll(_searchesEnding, _find?.Idle ?? Task.CompletedTask, _duplicates?.Idle ?? Task.CompletedTask);
        _find?.Close();
        _duplicates?.Close();
        _measuring = true;
        try
        {
            // Closing only asks a search to stop, and a disk can hold its worker for long.
            if (!searches.IsCompleted)
            {
                await Task.WhenAny(searches, Task.Delay(TimeSpan.FromSeconds(5)));
                if (_closed) return;
                if (!searches.IsCompleted)
                {
                    pane.Note = "搜尋還沒停下，請稍後再測量。";
                    return;
                }
            }
            pane.Note = "測量中，約兩三分鐘。視窗會自動開關幾次，請先不要操作。";
            var text = await Bench.Run(this, [folder]) + await Bench.CompareDrawing() + await Bench.CompareStarts();
            if (_closed) return;
            string? file = null;
            try
            {
                if (!Program.Raised) file = await Task.Run(() => MeasurementReport.Save(_dataFolder, text));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
                or ArgumentException or System.Security.SecurityException)
            {
                Program.Reports?.Report(DiagnosticStage.Interface, e);
            }
            if (!_closed) new ResultWindow(text, file).Show(this);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Program.Reports?.Report(DiagnosticStage.Interface, e);
            if (!_closed) pane.Note = "無法完成測量。";
        }
        finally
        {
            if (!_closed && pane.Folder != folder) await pane.Go(folder, remember: false);
            _measuring = false;
            if (!_closed) pane.Filter.Focus();
        }
    }

    private void UseLook()
    {
        Look.HighContrast = Application.Current?.PlatformSettings?.GetColorValues().ContrastPreference == Avalonia.Platform.ColorContrastPreference.High;
        var look = Look.For(ActualThemeVariant);
        Background = look.Ground;
        Foreground = look.Ink;
        _warning.Foreground = look.Warning;
        _left.UseLook(look);
        _right.UseLook(look);
        _command.UseLook(look);
        _preview?.UseLook(look);
        _keyBar.UseLook(look);
        _settingsWord.UseLook(look);
        _workspace.UseLook(look);
    }

    /// <summary>Side by side, or one above the other.</summary>
    private void Arrange(bool stacked)
    {
        _stacked = stacked;
        _panes.ColumnDefinitions = stacked ? [new ColumnDefinition(GridLength.Star)]
            : [new ColumnDefinition(GridLength.Star), new ColumnDefinition(new GridLength(Tokens.Gap)), new ColumnDefinition(GridLength.Star)];
        _panes.RowDefinitions = stacked ? [new RowDefinition(GridLength.Star), new RowDefinition(new GridLength(Tokens.Gap)), new RowDefinition(GridLength.Star)]
            : [new RowDefinition(GridLength.Star)];
        Grid.SetColumn(_right, stacked ? 0 : 2);
        Grid.SetRow(_right, stacked ? 2 : 0);
        PlaceQuick();
    }

    private void Activate(PaneView pane)
    {
        if (_active != pane)
        {
            _placeClicks++;
            CancelPress();
            _command.Reset();
        }
        _active = pane;
        _left.Active = pane == _left;
        _right.Active = pane == _right;
        PlaceQuick();
        _preview?.Update();
        ShowTitle();
    }

    private void ShowTitle() => Title = $"FastFiles {Program.Version}　{SafeNames.Shown(_active.Folder)}";

    private async Task ListDrives()
    {
        await Bench.Rendered(this);
        var (drives, milliseconds) = await Drives.Elsewhere(() =>
        {
            var start = Stopwatch.GetTimestamp();
            return (_driveList(), Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        });
        _drives = drives;
        _drivesListed.TrySetResult((drives.Count, milliseconds));
    }

    /// <summary>Drives can come and go while the program waits in the background.</summary>
    private async Task RefreshDrives() => _drives = await Drives.Elsewhere(_driveList);

    /// <summary>The task ends as that of <see cref="PaneView.Go"/> does; most callers need not wait.</summary>
    public Task GoTo(string folder, string? current = null, bool? expectedFolder = null)
    {
        var going = _active.Go(folder, current, search: current is not null, expectedFolder: expectedFolder);
        _active.Filter.Focus();
        return going;
    }

    /// <summary>Only finds the path; going there checks it and tells what is wrong with the folder.</summary>
    private async Task GoWhenFound(Func<string> find)
    {
        var (click, pane, before) = (++_placeClicks, _active, _active.Visit);
        var folder = await Drives.Elsewhere(find);
        // A late answer must not pull the user away from where they went in the meantime.
        if (click != _placeClicks || pane != _active || pane.Visit != before || _hidden || _closed) return;
        if (folder.Length == 0) _active.Note = "找不到這個資料夾。";
        else _ = GoTo(folder);
    }

    /// <summary>
    /// The filter box always has the keyboard, so that every input method works from the first key. The keys that
    /// move in the list and run commands are taken out here, before the box sees them.
    /// </summary>
    private void Keys(object? sender, KeyEventArgs e)
    {
        // The input method uses these keys itself while it composes a word.
        if (e.Key == Key.ImeProcessed) return;
        if (_fileStop is { } stop)
        {
            if (e.Key == Key.Escape || e.Key == Key.F4 && e.KeyModifiers == KeyModifiers.Alt
                || CommandFor(e)?.Id == "app.quit") stop.Cancel();
            e.Handled = true;
            return;
        }
        if (!_active.Filter.IsFocused)
        {
            // Elsewhere only the box for paths and commands can be asked for.
            if (CommandFor(e)?.Id == "go.find") { _command.Open(); e.Handled = true; }
            return;
        }
        var pane = _active;
        var list = pane.List;
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var plain = (e.KeyModifiers & ~KeyModifiers.Shift) == 0;
        var empty = string.IsNullOrEmpty(pane.Filter.Text);
        // A question that waits for an answer stays while the answer is being looked for among the commands.
        if (pane.Note is not null && e.Key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.Enter)
            && CommandFor(e)?.Id != "go.find") pane.Note = null;
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Down when plain: list.MoveTo(list.Current + 1, shift); return;
            case Key.Up when plain: list.MoveTo(list.Current - 1, shift); return;
            case Key.PageDown when plain: list.PageBy(1, shift); return;
            case Key.PageUp when plain: list.PageBy(-1, shift); return;
            case Key.Home when plain && empty: list.MoveTo(0, shift); return;
            case Key.End when plain && empty: list.MoveTo(list.Rows - 1, shift); return;
            case Key.Left when plain && empty && list.Brief: list.Sideways(-1, shift); return;
            case Key.Right when plain && empty && list.Brief: list.Sideways(1, shift); return;
            case Key.Right when plain && empty && list.SetStack(true): return;
            case Key.Left when plain && empty && list.SetStack(false): return;
            // The filter first, also the one of the view, and only then the marks.
            case Key.Escape when !empty: pane.Filter.Text = ""; return;
            case Key.Escape when !pane.ShowsAll: pane.SetShown(ShowOnly.All); return;
            case Key.Escape: list.Marks.Clear(); list.Changed(); return;
        }
        // With text in the box, a key that edits text stays with it.
        if (CommandFor(e) is not { } command || !empty && ChordOf(e).GivesWayToText) e.Handled = false;
        else if (!Launching.IsFileAction(command.Id) || !FileKeys.TryGetValue(e.Key, out var held) || !held.Down(e))
            Do(command);
    }

    // The list takes its commands on key down. On key up the text box would also open its
    // editing menu (Apps or Shift+F10 on Windows). Leave unassigned keys and the mouse alone.
    private void FilterKeyUp(object? sender, KeyEventArgs e)
    {
        if (CommandFor(e) is null || Application.Current?.PlatformSettings is not { } platform) return;
        foreach (var gesture in platform.HotkeyConfiguration.OpenContextMenu)
            if (gesture.Matches(e)) { e.Handled = true; return; }
    }

    private bool UsesCursor(string id) =>
        id is "file.open" or "file.menu" or "select.toggle" or "select.space" or "select.ext" or "select.stack" or "go.into"
        || (id is "file.view" or "file.copy" or "file.move" or "file.rename" or "file.clipcopy" or "file.cut"
            || id.StartsWith("copy.", StringComparison.Ordinal)) && _active.List.Marks.Count == 0;

    /// <summary>What the press is about is taken down now: the list can be sorted or left before the pointer moves.</summary>
    private void Pressed(PaneView pane, PointerPressedEventArgs e)
    {
        _outgoing.Cancel();
        if (_outgoing.Busy) { e.Handled = true; return; }
        var at = e.GetPosition(pane.List);
        var button = e.GetCurrentPoint(pane.List).Properties;
        var right = button.IsRightButtonPressed;
        var row = pane.List.RowAt(at);
        if (right && pane.List.IsEntryRow(row) && pane.RefuseMenu())
        {
            _press.Cancel();
            e.Handled = true;
            return;
        }
        var press = !pane.ReadFailed && row >= 0 && (right || button.IsLeftButtonPressed)
            ? new Press<(PointerPressedEventArgs, PaneView, int)>((e, pane, pane.Visit), pane.Folder, pane.List.ChooseLater(row), right) : null;
        _press.Down(press, at.X, at.Y, e.ClickCount, marking: (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift)) != 0);
        e.Handled = true;
    }

    private void CancelPress()
    {
        _press.Cancel();
        _outgoing.Cancel();
    }

    private async void Moved(PaneView pane, PointerEventArgs e)
    {
        var at = e.GetPosition(pane.List);
        if (_press.Pressed?.Source.Pane != pane
            || _press.Move(at.X, at.Y, e.GetCurrentPoint(pane.List).Properties.IsLeftButtonPressed, pane.Folder) is not { } drag) return;
        if (drag.Source.Visit != pane.Visit || _hidden || _closed || pane.ReadFailed) return;
        using var data = _outgoing.Begin(drag.Source.Visit);
        if (data is null) return;
        PaneNotes.Selection? note = null;
        try
        {
            var (folder, choice) = (drag.Folder, drag.Chosen.Value);
            note = pane.Describe(choice);
            if (!Launching.CanSendFolder(folder))
            {
                note.Finish("無法原樣傳送資料夾路徑，已取消拖曳。");
                return;
            }
            foreach (var entry in choice.Items)
            {
                // Windows would give the other program a different file.
                if (!SafeNames.IsReachable(entry.Name)) continue;
                var path = Path.Combine(folder, entry.Name);
                IStorageItem? item = entry.IsFolder ? await StorageProvider.TryGetFolderFromPathAsync(path)
                    : await StorageProvider.TryGetFileFromPathAsync(path);
                if (!data.Received(item) || !data.CurrentAt(pane.Visit, _hidden, _closed) || pane.ReadFailed) return;
            }
            note.Drag(data.Items.Count);
            if (!data.CurrentAt(pane.Visit, _hidden, _closed) || pane.ReadFailed || !data.Start()) return;
            // Avalonia owns the transfer once called. The storage items stay with this attempt until it ends.
            var transfer = new DataTransfer();
            try
            {
                foreach (var item in data.Items) transfer.Add(DataTransferItem.CreateFile(item));
            }
            catch
            {
                ((IDisposable)transfer).Dispose();
                throw;
            }
            await DragDrop.DoDragDropAsync(drag.Source.Args, transfer, DragDropEffects.Copy);
        }
        // Nothing may end the program from here: the storage of other companies takes part.
        catch (Exception error)
        {
            Program.Reports?.Report(DiagnosticStage.Interface, error);
            if (data.CurrentAt(pane.Visit, _hidden, _closed))
                note?.Finish("無法拖曳這些項目。");
        }
        finally { note?.Dispose(); }
    }

    private void Released(PaneView pane, PointerReleasedEventArgs e)
    {
        _outgoing.Cancel();
        var at = e.GetPosition(pane.List);
        if (_press.Release(e.InitialPressMouseButton == MouseButton.Right, pane.Folder) is { } press
            && press.Source.Pane == pane && press.Source.Visit == pane.Visit)
            _ = ShowMenu(pane, press.Chosen.Value, at);
    }

    private async Task ShowMenu(PaneView pane, Choice choice, Point at)
    {
        if (pane.RefuseMenu()) return;
        using var note = pane.Describe(choice);
        if (choice.Items.Length == 0) return;
        if (Launching.Refusal(Program.Raised, "file.menu", false) is { } reason)
        {
            note.Finish(reason);
            return;
        }
        if (!Launching.CanSendFolder(pane.Folder))
        {
            note.Finish("無法原樣傳送資料夾路徑，沒有開啟右鍵選單。");
            return;
        }
        // As with opening: Windows would take another file for these names, and the menu could delete it.
        var names = SafeNames.Reachable(choice.Items.Select(i => i.Name));
        note.Menu(names.Length);
        if (names.Length == 0) return;
        var screen = pane.List.PointToScreen(at);
        var visit = pane.Visit;
        var result = await Helper.ShowMenu(pane.Folder, names, screen.X, screen.Y);
        // The names were already handed off. A later read warning can coexist with this result.
        if (visit == pane.Visit && !_hidden && !_closed) note.Finish(result);
    }
}

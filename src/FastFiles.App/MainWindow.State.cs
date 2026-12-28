using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// The window and the tabs from the last run. Only a plain start reads or writes this: a start with folders and a
/// measurement neither use nor change what the user left.
/// </summary>
internal sealed partial class MainWindow
{
    private string? _stateFile, _stateNote;
    private StateStore? _store;
    private Task _clearing = Task.CompletedTask;
    private SavedWorkspaces _workspaces = SavedWorkspaces.Empty;
    private string _theme = "system";
    private int _restoredActive;
    private WindowPlace? _normal;
    private DispatcherTimer? _save;

    private void RestoreState(string home)
    {
        var plain = !_options.Measuring && _options.Folders.Length == 0;
        var session = new Session();
        // A program with raised rights neither reads nor writes what an ordinary one left.
        if (plain && !Program.Raised && _dataFolder is { } data
            && Settings.FileIn(data) is { } settings && Session.FileIn(data) is { } file && !Program.IsOnServer(file))
        {
            // Needed before the first picture: it says whether anything is to be remembered. Unreadable settings could
            // be hiding a "no", so then nothing is touched.
            LoadSettings();
            if (_settingsFile?.Unreadable == true) _stateNote = $"{SettingsUnread}；這次用預設值。";
            else
            {
                _stateFile = file;
                if (!_settings.Remember) _clearing = Task.Run(new StateStore(file) { Reports = Program.Reports }.Forget);
                else
                {
                    _store = new StateStore(file) { Reports = Program.Reports };
                    session = _store.Load(out var read);
                    _stateNote = read switch
                    {
                        StateRead.Damaged => "上次記住的畫面讀不懂，沒讀到的部分用預設值；原檔會另存成 state.txt.bak。",
                        StateRead.Busy => "記住畫面的檔案讀不到（可能被其他程式使用），讀得到之前不會覆寫它。",
                        _ => null,
                    };
                    var store = _store;
                    _ = Task.Run(() => store.Clean(TimeSpan.FromDays(1)));
                }
            }
        }
        _workspaces = session.Workspaces;
        var folders = _options.Folders;
        Restore(_left, session.Left, folders.Length > 0 ? folders[0] : home);
        Restore(_right, session.Right, folders.Length > 1 ? folders[1] : home);
        for (var i = 0; i < 4; i++) _style.SetWidth(i, session.Widths[i]);
        if (session.Comfortable) _style.SetRows(true);
        if (session.Attributes) _style.SetAttributes(true);
        if (session.Stacked) Arrange(true);
        _keyBar.IsVisible = session.Bar;
        _restoredActive = session.ActivePane;
        _theme = session.Theme;
        if (plain) ApplyTheme();
        if (session.Window is { } saved) Place(saved);
        PositionChanged += (_, _) => NoteBounds();
        SizeChanged += (_, _) => NoteBounds();
        _style.Changed += TabsChanged;
    }

    private static void Restore(PaneView pane, SavedPane saved, string otherwise)
    {
        var tabs = saved.Tabs.Count > 0
            ? new TabSet(saved.Tabs.Select(t => new PaneTab(t.Folder, new SortOrder(t.Column, t.Descending), t.Locked)), saved.Active)
            : new TabSet([new PaneTab(otherwise, PaneView.NewOrder)]);
        pane.List.Brief = saved.Brief;
        pane.UseTabs(tabs);
    }

    /// <summary>Puts the window back where it was, if that is still on a screen.</summary>
    private void Place(WindowPlace saved)
    {
        var screens = Screens.All.Select(s => (s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height, s.Scaling)).ToArray();
        if (saved.Fit(screens) is not { } place) return;
        _normal = place;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(place.X, place.Y);
        (Width, Height) = (Math.Max(MinWidth, place.Width), Math.Max(MinHeight, place.Height));
        if (place.Maximized) WindowState = WindowState.Maximized;
    }

    private void NoteBounds()
    {
        if (WindowState != WindowState.Normal || !IsVisible || ClientSize.Width <= 0) return;
        _normal = new WindowPlace(Position.X, Position.Y, ClientSize.Width, ClientSize.Height, false);
    }

    private Session Capture()
    {
        static SavedPane Pane(PaneView pane) => new(
            [.. pane.Tabs.Tabs.Select(t => new SavedTab(t.Folder, t.Order.Column, t.Order.Descending, t.Locked))], pane.Tabs.Active, pane.List.Brief);
        var maximized = (WindowState == WindowState.Minimized ? _stateBefore : WindowState) == WindowState.Maximized;
        return new Session
        {
            Window = _normal is { } n ? n with { Maximized = maximized } : null,
            Widths = [.. _style.Widths], Comfortable = _style.Comfortable, Attributes = _style.Attributes, Stacked = _stacked, Bar = _keyBar.IsVisible, Theme = _theme,
            Workspaces = _store is null ? SavedWorkspaces.Empty : _workspaces,
            ActivePane = _active == _right ? 1 : 0, Left = Pane(_left), Right = Pane(_right),
        };
    }

    /// <summary>Saved a moment after the last change, so that little is lost when the program is ended from outside.</summary>
    private void TabsChanged()
    {
        ShowTitle();
        if (_store is null) return;
        if (_save is null)
        {
            _save = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _save.Tick += (_, _) => SaveState();
        }
        _save.Stop();
        _save.Start();
    }

    /// <summary>Written elsewhere, so that the window never waits for the disk; closing = true waits.</summary>
    private void SaveState(bool closing = false)
    {
        _save?.Stop();
        if (_store is null || _measuring) return;
        var text = Capture().Write();
        if (closing) _store.SaveNow(text);
        else _ = _store.Save(text);
    }

    /// <summary>Turns remembering on or off. Returns what the user has to know, or null.</summary>
    private string? Remember(bool on)
    {
        if (on)
        {
            if (_stateFile is null) return null;
            if (_store is null)
            {
                // What the start is still clearing away must not take what is kept from now on with it, so Choose does
                // not come here before that has ended. It is not waited for: the disk can be slow.
                _store = new StateStore(_stateFile) { Reports = Program.Reports };
                // Never persist views made when this window said it would not save them.
                _workspaces = SavedWorkspaces.Empty;
                _ = _store.Load(out _);
            }
            SaveState();
            return null;
        }
        if (_store is not null) _workspaces = SavedWorkspaces.Empty;
        // Also when this run never read it, because the settings could not be read.
        var file = _stateFile ?? (_dataFolder is { } data && !Program.Raised && Session.FileIn(data) is { } found && !Program.IsOnServer(found) ? found : null);
        var gone = file is null || (_store ?? new StateStore(file) { Reports = Program.Reports }).Forget();
        _store = null;
        _save?.Stop();
        return gone ? null : "無法確認已清除所有畫面紀錄，可能還留有 state.txt、備份或暫存檔。請完全結束後再檢查。";
    }
}

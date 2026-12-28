using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// Staying in the background: closing the window only hides it, because starting a program again is slow on office
/// computers. Only the program of a plain start does this.
/// </summary>
internal sealed partial class MainWindow
{
    private const int HotKeyId = 1;

    private readonly SingleInstance? _instance;
    private Settings _settings = new(Background: false);
    private TrayIcon? _tray;
    private Window? _notice;
    private WindowState _stateBefore;
    private SettingsFile? _settingsFile;
    private bool _settingsRead;
    private bool _hidden, _closed, _hotKeyTaken;

    private bool Stays => _instance is not null && _settings.Background && !_measuring && !_closed;

    private void PrepareBackground()
    {
        Closing += OnClosing;
        Closed += (_, _) => Release();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized) _stateBefore = WindowState;
        };
        if (_instance is null) return;
        Win32Properties.AddWndProcHookCallback(this, OnMessage);
        // As soon as there is a window: a second start waits only a limited time for the answer.
        _instance.Listen(() => Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            Run(Summon());
            _instance.Answer();
        }));
    }

    /// <summary>
    /// Read after the first picture, or when first needed: finding the folder loads the Windows shell. Without a local
    /// folder of its own nothing is read or written, and the usual choices apply.
    /// </summary>
    private void LoadSettings()
    {
        if (_settingsRead) return;
        _settingsRead = true;
        _settingsFile = _dataFolder is { } folder && Settings.FileIn(folder) is { } file && !Program.IsOnServer(file) ? new SettingsFile(file) : null;
        _settings = _settingsFile?.Load() ?? new Settings();
        if (_settingsFile?.Unreadable == true) Program.Reports?.Report(DiagnosticStage.Settings);
    }

    private const string SettingsUnread = "設定檔 settings.txt 讀不到，原檔保留、沒有覆寫";

    private bool SaveSettings()
    {
        if (_settingsFile?.Save(_settings) == true) return true;
        Program.Reports?.Report(DiagnosticStage.Settings);
        return false;
    }

    /// <summary>Starts work that nobody waits for. A failure is not hidden: it is raised on the thread of the window.</summary>
    private static async void Run(Task work) => await work;

    /// <summary>Sets up the icon and the hot key.</summary>
    private void StartBackground()
    {
        if (_instance is null || _closed) return;
        LoadSettings();
        ApplyBackground();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        // Only a close that somebody asked of this window is turned into hiding. Shutting down, logging off (which
        // Avalonia reports as the application shutting down) and quitting are never held up.
        if (_fileStop is { } stop)
        {
            stop.Cancel();
            if (e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                ActivateDialog();
                return;
            }
        }
        if (e.CloseReason == WindowCloseReason.WindowClosing) LoadSettings();
        if (e.CloseReason != WindowCloseReason.WindowClosing || !Stays)
        {
            Release();
            return;
        }
        e.Cancel = true;
        if (_hidden) return;
        // In case the window is closed before the start has come this far: there must be a way back.
        StartBackground();
        ToBackground();
        if (!_settings.Told) TellOnce();
    }

    /// <summary>Gives back everything that reaches this program from outside. Safe to call more than once.</summary>
    private void Release()
    {
        if (_closed) return;
        if (Program.Reports is { } reports) reports.Stage = DiagnosticStage.Shutdown;
        SaveState(closing: true);
        _closed = true;
        CancelPress();
        StopDropTargets();
        _fileStop?.Cancel();
        _find?.Stop();
        _duplicates?.Stop();
        _paneClipboard.Forget();
        EndPreview();
        _instance?.Dispose();
        UnregisterKey();
        if (_tray is not null) _tray.IsVisible = false;
        _notice?.Close();
    }

    /// <summary>Hides the window and stops everything that would use the computer while nobody looks.</summary>
    public void ToBackground()
    {
        if (_fileStop is not null) return;
        SaveState();
        _hidden = true;
        _paneClipboard.Forget();
        EndPreview();
        foreach (var window in OwnedWindows.ToArray()) window.Close();
        _command.Reset();
        Helper.CloseMenu();
        CancelPress();
        _left.Pause();
        _right.Pause();
        // A box with the keyboard blinks its cursor with a timer.
        FocusManager?.Focus(null);
        Timing.UseExactSteps(false);
        Hide();
    }

    /// <summary>
    /// Shows the window in front. After hiding, the earlier content is there at once; painted is called when it has
    /// been drawn, and only then are the folders read again.
    /// </summary>
    public async Task Summon(Action? painted = null)
    {
        if (_closed) return;
        var wasHidden = _hidden;
        _hidden = false;
        _notice?.Close();
        if (wasHidden || WindowState == WindowState.Minimized) WindowState = _stateBefore;
        if (wasHidden)
        {
            Timing.UseExactSteps(true);
            Show();
        }
        Activate();
        ActivateDialog();
        if (!wasHidden) return;
        _active.Filter.Focus();
        await Bench.Rendered(this);
        painted?.Invoke();
        // Hidden again in the meantime.
        if (_hidden || _closed) return;
        _left.Resume();
        _right.Resume();
        await RefreshDrives();
    }

    private void Quit()
    {
        if (_fileStop is { } stop)
        {
            stop.Cancel();
            ActivateDialog();
            return;
        }
        Release();
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>The icon and the hot key exist only while closing the window keeps the program running.</summary>
    private void ApplyBackground()
    {
        if (_settings.Background) _tray ??= CreateTray();
        if (_tray is not null) _tray.IsVisible = _settings.Background;
        UnregisterKey();
        _hotKeyTaken = false;
        if (_settings.Background && _settings.HotKey != HotKey.Off && OperatingSystem.IsWindows()
            && TryGetPlatformHandle()?.Handle is { } window)
        {
            const uint noRepeat = 0x4000;
            var (modifiers, key) = Settings.Codes(_settings.HotKey);
            _hotKeyTaken = RegisterHotKey(window, HotKeyId, modifiers | noRepeat, key) == 0;
        }
        _warning.Text = _hotKeyTaken ? TakenText : null;
        _warning.IsVisible = _hotKeyTaken;
    }

    private string TakenText => $"快速鍵 {Settings.Name(_settings.HotKey)} 已被其他程式使用。請按右上角的「設定」改選；不用快速鍵也能正常使用。";

    private void UnregisterKey()
    {
        if (_instance is not null && OperatingSystem.IsWindows() && TryGetPlatformHandle()?.Handle is { } window) _ = UnregisterHotKey(window, HotKeyId);
    }

    private nint OnMessage(nint window, uint message, nint w, nint l, ref bool handled)
    {
        const uint hotKey = 0x0312;
        if (message == hotKey && w == HotKeyId)
        {
            handled = true;
            Dispatcher.UIThread.Post(() => Run(Summon()));
        }
        return 0;
    }

    private TrayIcon CreateTray()
    {
        var menu = new NativeMenu();
        void Add(string text, Action act)
        {
            var item = new NativeMenuItem(text);
            item.Click += (_, _) => act();
            menu.Add(item);
        }
        Add("顯示", () => Run(Summon()));
        Add("設定", () => Run(OpenSettings()));
        Add("完全結束", Quit);
        var tray = new TrayIcon { Icon = DrawTrayIcon(), ToolTipText = "FastFiles（在背景執行）", Menu = menu };
        tray.Clicked += (_, _) => Run(Summon());
        TrayIcon.SetIcons(Application.Current!, [tray]);
        return tray;
    }

    /// <summary>The folder of the lists, drawn here so that the program has no picture file to load.</summary>
    private static WindowIcon DrawTrayIcon()
    {
        const int size = 32;
        var picture = new RenderTargetBitmap(new PixelSize(size, size));
        using (var context = picture.CreateDrawingContext())
        using (context.PushTransform(Matrix.CreateScale(size / Tokens.Mark, size / Tokens.Mark)))
            KindMarks.Draw(context, Look.For(null), false, new FileEntry("", 0, 0, FileAttributes.Directory), false, false, default, Tokens.Hairline);
        return new WindowIcon(picture);
    }

    private async Task OpenSettings()
    {
        // Not awaited here: the window is shown at once, and the rest of it, such as the drives, can take long.
        Run(Summon());
        if (_hidden || _closed || _fileStop is not null || OwnedWindows.OfType<SettingsWindow>().Any()) return;
        LoadSettings();
        var dialog = new SettingsWindow(_settings, Choose, Quit) { Background = Background, Foreground = Foreground };
        await dialog.ShowDialog(this);
        // Closing the window also closes the dialog.
        if (!_hidden && !_closed) _active.Filter.Focus();
    }

    /// <summary>Takes over a choice from the dialog. Returns what the user has to know, or null.</summary>
    private string? Choose(bool background, HotKey key, bool remember)
    {
        // Nothing is kept of this choice either; see Remember.
        if (remember && _stateFile is not null && _store is null && !_clearing.IsCompleted)
            return "先前的畫面紀錄還在清除，請稍後再按一次。";
        var before = _settings;
        _settings = _settings with { Background = background, HotKey = key, Remember = remember };
        ApplyBackground();
        if (_hotKeyTaken)
        {
            // Nothing is kept of a choice that cannot work, so that cancelling leaves everything as it was.
            _settings = before;
            ApplyBackground();
            return $"{Settings.Name(key)} 已被其他程式使用，請改選另一個。";
        }
        var saved = SaveSettings();
        var problem = Remember(remember);
        if (saved) return problem;
        var why = _settingsFile?.Unreadable == true ? SettingsUnread : "無法儲存設定";
        return $"{why}；這次執行仍照你的選擇。{problem}";
    }

    private void TellOnce()
    {
        _settings = _settings with { Told = true };
        _ = SaveSettings();
        _notice = new NoticeWindow { Background = Background, Foreground = Foreground };
        _notice.Closed += (_, _) => _notice = null;
        _notice.Show();
    }

    [LibraryImport("user32")] private static partial int RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32")] private static partial int UnregisterHotKey(nint window, int id);
}

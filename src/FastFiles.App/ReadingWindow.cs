using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Progress of read-only work. Only the worker's return, never a counter or a click, ends the dialog.</summary>
internal sealed class ReadingWindow : OperationWindow, IProgress<FolderComparison.Progress>,
    IProgress<SyncProgress>, IProgress<int>
{
    private readonly Lock _gate = new();
    private (int Done, int Total) _latest;
    private string? _words;

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private readonly Action _cancel;
    private readonly TextBlock _state;
    private readonly Button _stop;
    private bool _stopping, _ended;

    internal ReadingWindow(string title, Action cancel, string working = "正在核對") : base(title, Tokens.SettingsWidth, Tokens.PreviewShort)
    {
        _cancel = cancel;
        _state = Label("ReadingState", working, Palette.Ink, true);
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        Body.Children.Add(_state);
        _stop = Press("ReadingStop", "取消", RequestStop);
        Actions(_stop);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            RequestStop();
        }, RoutingStrategies.Tunnel);
        _timer.Tick += (_, _) => RefreshProgress();
        Opened += (_, _) => _timer.Start();
        Closing += (_, e) =>
        {
            if (_ended) return;
            // Like the main window, never hold up system shutdown.
            if (e.CloseReason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown))
                e.Cancel = true;
            RequestStop();
        };
        Closed += (_, _) => { _ended = true; _timer.Stop(); };
    }

    /// <summary>Safe from the worker, also before the window is shown.</summary>
    public void Report(int done, int total)
    {
        lock (_gate) _latest = (done, total);
    }

    void IProgress<FolderComparison.Progress>.Report(FolderComparison.Progress value) => Report(value.Checked, value.Total);

    /// <summary>Progress in other words, for work with no known total. Safe from the worker.</summary>
    public void Report(string words)
    {
        lock (_gate) _words = words;
    }

    void IProgress<SyncProgress>.Report(SyncProgress value) =>
        Report($"已掃描 {value.Folders:N0} 個資料夾，看過 {value.Visited:N0} 個項目");

    void IProgress<int>.Report(int found) => Report(ZipText.Found(found));

    private void RequestStop()
    {
        if (_stopping || _ended) return;
        _stopping = true;
        _timer.Stop();
        _stop.IsEnabled = false;
        _state.Text = "正在取消";
        try { _cancel(); }
        catch (Exception error)
        {
            Program.Reports?.Report(DiagnosticStage.Interface, error);
            _state.Text = "無法確認取消要求";
            _state.Foreground = Palette.Warning;
        }
    }

    private void RefreshProgress()
    {
        if (_stopping || _ended) return;
        int done, total;
        string? words;
        lock (_gate) ((done, total), words) = (_latest, _words);
        if (total > 0) _state.Text = $"已核對 {done:N0} 項，共 {total:N0} 項";
        else if (words is not null) _state.Text = words;
    }

    /// <summary>Call on the UI thread in a finally block after awaiting the work, even if it failed.</summary>
    public void Finish()
    {
        if (_ended) return;
        _ended = true;
        _timer.Stop();
        Close();
    }
}

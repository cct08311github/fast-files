using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Pass the window directly to Execute. Only the worker's return, never a counter or a click, ends the dialog.</summary>
internal sealed class OperationProgressWindow : OperationWindow, IProgress<OperationProgress>
{
    private readonly Lock _gate = new();
    private OperationProgress? _latest;
    private long _heard = Stopwatch.GetTimestamp();

    // Only the UI thread reads or changes the controls. A burst of reports costs one snapshot, not a queue of posts.
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private readonly Action _cancel;
    private readonly string _working;
    private readonly int _items;
    private readonly long _bytes;
    // A synchronisation counts its items over all of its operations.
    private readonly bool _many;
    private readonly TextBlock _state, _counts, _hint;
    private readonly Button _stop;
    private readonly ProgressBar _bar;
    private OperationProgress? _shown;
    private bool _quiet, _stopping, _ended;

    /// <summary>While preparing a plan, neither the total work nor an item number is known.</summary>
    public OperationProgressWindow(OperationKind kind, Action cancel) : this(kind, null, cancel) { }

    public OperationProgressWindow(OperationPlan plan, Action cancel) : this(plan.Request.Kind, plan, cancel) { }

    public OperationProgressWindow(UndoHistory.Row row, Action cancel) : this(row.Kind, null, cancel, undo: true) { }

    /// <summary>For a synchronisation, which is many operations told as one.</summary>
    public OperationProgressWindow(int items, long bytes, Action cancel)
        : this("同步進度", "正在同步", items, bytes, cancel, "取消可能需要一點時間，已完成的變更不會自動復原。") => _many = true;

    // Of an archive, which has one total of files and words of its own.
    private string? _copying, _comparing;
    private long _files;

    /// <summary>Unpacking: the reports count the bytes written.</summary>
    internal static OperationProgressWindow ForUnpack(long files, long bytes, Action cancel) =>
        new("解壓縮進度", "正在解壓縮", 0, bytes, cancel, "取消時只清理確認未變動的檔案。若有保留，結果會列出位置。")
        {
            _copying = "正在解壓縮", _files = files, _counts = { Text = $"共 {files:N0} 個檔案" },
        };

    /// <summary>Packing: what goes in is read once and then read back, so the reports count twice the bytes.</summary>
    internal static OperationProgressWindow ForPack(long files, long bytes, Action cancel) =>
        new("建立 ZIP 進度", "正在壓縮", 0, bytes > long.MaxValue / 2 ? 0 : 2 * bytes, cancel,
            "取消時會嘗試移除未完成的 ZIP。若有保留，結果會列出位置。")
        {
            _copying = "正在壓縮", _comparing = "正在核對", _files = files, _counts = { Text = $"共 {files:N0} 個檔案" },
        };

    private OperationProgressWindow(OperationKind kind, OperationPlan? plan, Action cancel, bool undo = false)
        : this(undo ? "復原進度" : OperationText.Verb(kind) + "進度",
            undo ? "正在復原" : (plan is null ? "正在準備" : "正在") + OperationText.Verb(kind),
            plan?.Items.Count ?? 0, plan?.Bytes ?? 0, cancel,
            plan is null && !undo ? "正在檢查這次操作的項目。" : "取消可能需要一點時間，已完成的變更不會自動復原。") { }

    private OperationProgressWindow(string title, string working, int items, long bytes, Action cancel, string hint)
        : base(title, Tokens.SettingsWidth, Tokens.PreviewShort)
    {
        _cancel = cancel;
        (_working, _items, _bytes) = (working, items, bytes);
        _state = Label("OperationPhase", _working, Palette.Ink, true);
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        _counts = Label("OperationCounts", _items > 0 ? $"共 {_items:N0} 項" : "", Palette.Ink);
        _counts.TextAlignment = TextAlignment.Right;
        _bar = new ProgressBar { IsVisible = false, Maximum = 1, Foreground = Palette.Accent, Background = Palette.Sheet };
        AutomationProperties.SetAutomationId(_bar, "OperationBytes");
        AutomationProperties.SetName(_bar, "資料處理進度");
        _hint = Label("OperationProgressHint", hint, Palette.Quiet);
        Body.Children.AddRange([_state, _counts, _bar, _hint]);
        _stop = Press("OperationStop", "取消操作", RequestStop);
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

    public void Report(OperationProgress value)
    {
        lock (_gate)
        {
            if (_latest?.Phase == OperationPhase.Cancelling) return;
            _latest = value;
            _heard = Stopwatch.GetTimestamp();
        }
    }

    private void RequestStop()
    {
        if (_stopping || _ended) return;
        _stopping = true;
        _timer.Stop();
        _stop.IsEnabled = false;
        _state.Text = "正在取消";
        _hint.Text = "請等候目前的工作結束，再核對實際結果。";
        lock (_gate)
            if (_latest?.Phase == OperationPhase.Cancelling) return;
        // Never invoke cancellation under the lock: the engine can report back synchronously.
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
        OperationProgress? snapshot;
        long heard;
        lock (_gate) (snapshot, heard) = (_latest, _heard);
        if (snapshot?.Phase == OperationPhase.Cancelling) { RequestStop(); return; }
        var quiet = Stopwatch.GetElapsedTime(heard) >= TimeSpan.FromSeconds(1);
        if (_shown == snapshot && _quiet == quiet) return;
        _shown = snapshot;
        _quiet = quiet;
        var phase = snapshot?.Phase switch
        {
            OperationPhase.Copying => _copying ?? "正在複製",
            OperationPhase.Comparing => _comparing ?? "正在核對",
            OperationPhase.RemovingSource => "正在移除來源",
            _ => _working,
        };
        _state.Text = quiet ? phase + "　仍在進行" : phase;
        if (snapshot is not { } p) return;
        // In a synchronisation the report after an item has ended counts what has ended, not the item at work.
        var count = _many && p.Phase == OperationPhase.Working ? $"已處理 {Math.Min(p.Number, _items):N0} 項，共 {_items:N0} 項"
            : (uint)p.Number < (uint)_items ? $"第 {p.Number + 1:N0} 項，共 {_items:N0} 項" : "";
        if (_copying is not null) count = $"已處理 {Math.Min(p.Files, _files):N0} 個檔案，共 {_files:N0} 個";
        else if (p.Files > 0) count += $"　已處理 {p.Files:N0} 個檔案";
        if (p.Bytes > 0 || p.Phase is OperationPhase.Copying or OperationPhase.Comparing)
        {
            count += _comparing is null ? "　" : "　壓縮與核對合計 ";
            count += FileList.ShowSize(Math.Max(0, p.Bytes));
            // Streams, skipped items and comparisons can change the amount of work.
            _bar.IsVisible = _bytes > 0 && p.Bytes >= 0 && p.Bytes <= _bytes;
            if (_bar.IsVisible)
            {
                _bar.Value = (double)p.Bytes / _bytes;
                count += $" / 預估 {FileList.ShowSize(_bytes)}";
            }
        }
        else _bar.IsVisible = false;
        _counts.Text = count;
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

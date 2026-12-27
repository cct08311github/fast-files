using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>
/// Files dragged in from Explorer are copied, after the same questions as F5. Avalonia only tells that something is
/// over a list, and offers nothing for it; its wrapped data is never read. A child of our own is then laid over the
/// list, and only that child receives the files.
/// </summary>
internal sealed partial class MainWindow
{
    // A hint whose child the drag has not reached by then is taken away again.
    private static readonly TimeSpan DropWait = TimeSpan.FromMilliseconds(500);
    private readonly List<DropArea> _drops = [];
    private DispatcherTimer? _dropWatch;

    /// <summary>What lies over one list.</summary>
    private sealed class DropArea(PaneView pane, TextBlock text, Border hint)
    {
        public PaneView Pane => pane;
        public TextBlock Text => text;
        public Border Hint => hint;
        public DropPad? Pad { get; set; }
        // Of the latest showing: the end of an earlier visit must not take away a later one.
        public int Number { get; set; }
        public int Visit { get; set; }
        public long Shown { get; set; }
        public bool Begun { get; set; }
    }

    private void PrepareDropTargets()
    {
        var skipped = _options.Measuring;
#if FASTFILES_MEASURE
        // The start time is that of the real program, which lays these over its lists. Nothing is received while measuring.
        if (_options.Mode == MeasurementMode.Startup) skipped = false;
#endif
        if (!OperatingSystem.IsWindows() || skipped || Program.Raised || _options.DataFolder is not null) return;
        foreach (var pane in (PaneView[])[_left, _right]) AddDropTarget(pane);
        _dropWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _dropWatch.Tick += (_, _) => WatchDrops();
    }

    [SupportedOSPlatform("windows")]
    private void AddDropTarget(PaneView pane)
    {
        var text = new TextBlock
        {
            FontSize = Tokens.Text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new(Tokens.Wide),
        };
        AutomationProperties.SetAutomationId(text, "DropHint");
        var hint = new Border { Child = text, BorderThickness = new(Tokens.Hairline), IsHitTestVisible = false, IsVisible = false };
        var area = new DropArea(pane, text, hint);
        area.Pad = new DropPad(() => BeginDrop(area), error => Program.Reports?.Report(DiagnosticStage.Interface, error), overlay: true)
        { IsVisible = false };
        pane.Cover(hint, area.Pad);
        _drops.Add(area);

        DragDrop.SetAllowDrop(pane.List, true);
        void Over(object? sender, DragEventArgs e)
        {
            // Never an offer from here: left alone, Avalonia would promise whatever the source allows.
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            if (CanReceive(pane)) ShowDrop(area);
        }
        pane.List.AddHandler(DragDrop.DragEnterEvent, Over);
        pane.List.AddHandler(DragDrop.DragOverEvent, Over);
        pane.List.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
        });
    }

    private bool CanReceive(PaneView pane) =>
        FilesAllowed() && pane.ReadyForFiles && _dragging is null && !_draggingOut && PreviewFile.LocalPath(pane.Folder);

    private void ShowDrop(DropArea area)
    {
        // Without a registered child there is nothing to promise.
        if (!OperatingSystem.IsWindows() || area.Hint.IsVisible || area.Pad is not { Ready: true } pad) return;
        var look = Look.For(ActualThemeVariant);
        var folder = area.Pane.Folder;
        var name = Path.GetFileName(folder) is { Length: > 0 } last ? last : folder;
        area.Hint.Background = look.SelectedRow;
        area.Hint.BorderBrush = look.Selected;
        area.Text.Foreground = look.Ink;
        area.Text.FontFamily = Look.FaceOf(name).FontFamily;
        area.Text.Text = $"放開即可複製到「{SafeNames.Shown(name)}」";
        area.Number++;
        area.Visit = area.Pane.Visit;
        area.Shown = Stopwatch.GetTimestamp();
        area.Begun = false;
        area.Hint.IsVisible = pad.IsVisible = true;
        _dropWatch?.Start();
    }

    private void HideDrop(DropArea area)
    {
        area.Hint.IsVisible = false;
        if (area.Pad is { } pad) pad.IsVisible = false;
        if (_drops.TrueForAll(other => !other.Hint.IsVisible)) _dropWatch?.Stop();
    }

    private void WatchDrops()
    {
        foreach (var area in _drops)
        {
            if (area.Hint.IsVisible && (area.Pane.Visit != area.Visit || !CanReceive(area.Pane) || WindowState == WindowState.Minimized
                || !area.Begun && Stopwatch.GetElapsedTime(area.Shown) >= DropWait)) HideDrop(area);
        }
    }

    // Called inside the OLE call of the source: only looks, and hands on.
    private DropVisit? BeginDrop(DropArea area)
    {
        var pane = area.Pane;
        if (!area.Hint.IsVisible || !CanReceive(pane)) return null;
        var view = new FileView(pane, null);
        var number = area.Number;
        area.Begun = true;
        return new DropVisit(_ => view.Current() && CanReceive(pane),
            bytes => Dispatcher.UIThread.Post(() => Run(ReceiveDrop(pane, view, bytes))),
            () => { if (area.Number == number) HideDrop(area); });
    }

    private async Task ReceiveDrop(PaneView pane, FileView view, byte[]? bytes)
    {
        try
        {
            if (!CanReceive(pane) || !view.Current() || !OperatingSystem.IsWindows())
            {
                pane.Note = ChangedFiles;
                return;
            }
            Activate(pane);
            Activate();
            // The keyboard comes along, before any dialog: focus handed back to the other filter would make that pane
            // the active one again.
            pane.Filter.Focus();
            if (bytes is null)
            {
                pane.Note = "無法讀取拖入的項目。只支援檔案總管裡同一個本機資料夾的檔案。";
                return;
            }
            await FileWork(pane, false, async (stop, submitted) =>
            {
                if (!OperatingSystem.IsWindows()) return;
                bool Current() => pane == _active && !_closed && !_hidden && view.Current();
                var folder = pane.Folder;
                var checking = FileOperations.ForWindows(new ReadOnlyJournal(), Program.Reports);
                var plan = await InspectFiles(OperationKind.Copy, stop, () => checking.PrepareDrop(bytes, folder, stop.Token));
                stop.Token.ThrowIfCancellationRequested();
                if (!Current()) { pane.Note = ChangedFiles; return; }
                if (plan is null)
                {
                    pane.Note = $"無法複製拖入的項目。只支援同一個本機資料夾的一般檔案，一次最多 {FileOperations.MaximumDropFiles:N0} 個；資料夾、連結和雲端檔案請用 F5 複製。";
                    return;
                }
                await ConfirmAndRun(pane, checking, plan, stop, submitted, () =>
                {
                    if (Current()) return true;
                    pane.Note = ChangedFiles;
                    return false;
                });
            });
        }
        finally { bytes?.AsSpan().Clear(); }
    }

    private void StopDropTargets()
    {
        _dropWatch?.Stop();
        if (!OperatingSystem.IsWindows()) return;
        foreach (var area in _drops) area.Pad?.Stop();
    }
}

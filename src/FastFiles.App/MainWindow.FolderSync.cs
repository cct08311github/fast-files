using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    // Called by FileAction, which owns the cancellation, the error reporting and the focus afterwards.
    [SupportedOSPlatform("windows")]
    private async Task SyncFolders(CancellationTokenSource stop, Action submitted)
    {
        var pane = _active;
        CloseQuick();
        // Only the paths are taken from the panes. The scan reads by itself, and the engine checks each item.
        var left = _left.List.Listing.Folder ?? throw new InvalidOperationException();
        var right = _right.List.Listing.Folder ?? throw new InvalidOperationException();
        var stacked = _stacked;

        var options = await new SyncOptionsWindow(left, right, stacked).ShowDialog<SyncOptions?>(this);
        if (options is null) { pane.Note = null; return; }
        stop.Token.ThrowIfCancellationRequested();
        if (_closed || _hidden) return;

        var reading = new ReadingWindow("掃描兩側資料夾進度", stop.Cancel, "正在掃描");
        SyncScan scan;
        SyncChoices? view;
        try
        {
            (scan, view) = await Watch(stop, () =>
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                var engine = FileOperations.ForWindows(new ReadOnlyJournal(), Program.Reports);
                var found = engine.ScanFolders(left, right, options, reading, stop.Token);
                if (found.State is not (SyncState.Complete or SyncState.Limited) || found.Rows.Length == 0)
                    return (found, (SyncChoices?)null);
                return (found, new SyncChoices(found, options.Direction, stacked, FreeSpace(found.LeftRoot),
                    FreeSpace(found.RightRoot), string.Equals(Path.GetPathRoot(found.LeftRoot),
                        Path.GetPathRoot(found.RightRoot), StringComparison.OrdinalIgnoreCase)));
            }, () => (reading, reading.Finish));
        }
        finally { reading.Finish(); } // Also releases a window which was never shown.

        if (_closed || _hidden) return;
        // Whatever a cancelled scan had found is dropped.
        if (scan.State == SyncState.Cancelled || stop.IsCancellationRequested && scan.Refusal != SyncRefusal.RestoreFailed)
        {
            pane.Note = SyncText.Cancelled;
            return;
        }
        if (scan.State == SyncState.Unavailable) { pane.Note = SyncText.Refusal(scan.Refusal); return; }
        if (view is null) { pane.Note = SyncText.Nothing(scan); return; }

        var rows = await new SyncPreviewWindow(view, scan, options.Direction, stacked).ShowDialog<int[]?>(this);
        if (rows is null) { pane.Note = null; return; }
        stop.Token.ThrowIfCancellationRequested();
        if (_closed || _hidden) return;
        var counts = view.Counts;
        if (counts.Replaces > 0
            && !await new SyncOverwriteWindow(counts.Replaces, counts.Newer).ShowDialog<bool>(this))
        {
            pane.Note = BeforeFiles;
            return;
        }
        stop.Token.ThrowIfCancellationRequested();
        pane.Note = null;
        await RunFolderSync(stop, scan, rows, stacked, submitted);
    }

    // Unknown is not a warning, but it is noted.
    private static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace; }
        catch (Exception error)
        {
            Program.Reports?.Report(DiagnosticStage.Planning, error);
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task RunFolderSync(CancellationTokenSource stop, SyncScan scan, int[] rows, bool stacked, Action submitted)
    {
        var progress = new OperationProgressWindow(rows.Length, scan.ProgressBytesOf(rows), stop.Cancel);
        var shown = progress.ShowDialog(this);
        SyncResult? result = null;
        try
        {
            if (shown.IsCompleted || _closed || _hidden) throw new InvalidOperationException();
            stop.Token.ThrowIfCancellationRequested();
            // Ctrl+Z must not take back what was done before the synchronisation as if it were the last thing done.
            _history.Retire();
            try
            {
                submitted();
                // As in Watch: the engine gets a thread of its own.
                result = await Task.Factory.StartNew(() =>
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                    using var journal = new OperationJournal(static () => new FileJournal(), Program.Reports);
                    var engine = FileOperations.ForWindows(journal, Program.Reports);
                    var checking = FileOperations.ForWindows(new ReadOnlyJournal(), Program.Reports);
                    return engine.RunSync(scan, rows, checking, progress, stop.Token);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally
            {
                if (!_closed && !_hidden)
                {
                    _ = RefreshAfterOperation(_left);
                    _ = RefreshAfterOperation(_right);
                }
            }
        }
        finally { progress.Finish(); await shown; }
        if (_closed || _hidden) return;
        await new SyncResultWindow(scan, result, stacked).ShowDialog(this);
    }
}

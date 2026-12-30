using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    // Called by FileAction, which owns the cancellation, the error reporting and the focus afterwards.
    [SupportedOSPlatform("windows")]
    private async Task CompareFolders(CancellationTokenSource stop, Action submitted)
    {
        var pane = _active;
        CloseQuick();
        var left = new FileView(_left, null);
        var right = new FileView(_right, null);
        var stacked = _stacked;
        bool Current() => pane == _active && !_closed && !_hidden && left.Current() && right.Current();

        var reading = new ReadingWindow("比對兩側資料夾進度", stop.Cancel);
        FolderComparison.Result result;
        FolderDifferences? view;
        try
        {
            (result, view) = await Watch(stop, () =>
            {
                var found = FolderComparison.Compare(left.Listing, right.Listing, stop.Token, reading);
                return (found, found.Status == FolderComparison.State.Complete
                    ? new FolderDifferences(left.Listing, right.Listing, found, stacked) : null);
            }, () => (reading, reading.Finish));
        }
        finally { reading.Finish(); } // Also releases a window which was never shown.
        if (_closed || _hidden) return;

        if (stop.IsCancellationRequested || result.Status == FolderComparison.State.Cancelled)
        {
            pane.Note = "已取消比對。";
            return;
        }
        if (view is null)
        {
            pane.Note = result.Status == FolderComparison.State.TooMany
                ? $"兩側合計超過 {FolderComparison.Limit:N0} 項，無法比對。"
                : "無法比對這兩個資料夾。只支援本機磁碟上兩個不同的資料夾。";
            return;
        }
        if (!Current()) { pane.Note = ComparisonText.Changed; return; }
        var picked = await new FolderComparisonWindow(view, stacked)
            .ShowDialog<(FolderComparison.Direction Direction, int[] Rows)?>(this);
        if (picked is not { } choice) { pane.Note = null; return; }
        stop.Token.ThrowIfCancellationRequested();
        if (!Current()) { pane.Note = ComparisonText.Changed; return; }

        var checking = FileOperations.ForWindows(new ReadOnlyJournal(), Program.Reports);
        var plan = await InspectFiles(OperationKind.Copy, stop, () =>
            result.PrepareCopy(checking, left.Listing, right.Listing, choice.Direction, choice.Rows, stop.Token));
        stop.Token.ThrowIfCancellationRequested();
        if (!Current()) { pane.Note = ComparisonText.Changed; return; }
        if (plan is null)
        {
            pane.Note = "有項目在比對後已變更，或目的地已有新檔案。請重新比對。未開始檔案操作。";
            return;
        }
        await ConfirmAndRun(pane, checking, plan, stop, submitted, () =>
        {
            if (Current()) return true;
            pane.Note = ComparisonText.Changed;
            return false;
        });
    }
}

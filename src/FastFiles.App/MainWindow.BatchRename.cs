using System.Runtime.Versioning;
using Avalonia.Controls;
using FastFiles.Core.Operations;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    // Called by FileAction, which owns the cancellation, the error reporting and the focus afterwards.
    [SupportedOSPlatform("windows")]
    private async Task BatchRename(PaneView pane, CancellationTokenSource stop, Action submitted)
    {
        var source = new FileView(pane, pane.List.Choose());
        var listing = source.Listing;
        var choice = source.Choice!.Value;
        bool Current() => pane == _active && !_closed && !_hidden && source.Current();

        if (BatchNames.Example(listing, choice) is not { } example)
        {
            pane.Note = BatchNames.Refusal(listing, choice);
            return;
        }
        var change = await Ask("批次改名", $"把第一個檔案改成想要的名稱，其餘 {choice.Items.Length - 1:N0} 個會照同樣規則列出建議。", example);
        if (change is null) { pane.Note = BeforeFiles; return; }
        stop.Token.ThrowIfCancellationRequested();
        if (!Current()) { pane.Note = ChangedFiles; return; }

        var draft = await InspectFiles(OperationKind.Rename, stop, () => BatchNames.Preview(listing, choice, change, stop.Token));
        stop.Token.ThrowIfCancellationRequested();
        if (!Current()) { pane.Note = ChangedFiles; return; }
        if (draft is null) { pane.Note = "無法從這個範例推算其他名稱，未開始檔案操作。請換一個改法，或逐項改名。"; return; }
        if (await new BatchNamesWindow(draft).ShowDialog<bool?>(this) is not true) { pane.Note = BeforeFiles; return; }
        if (draft.Freeze() is not { } picked) { pane.Note = BeforeFiles; return; }
        stop.Token.ThrowIfCancellationRequested();
        if (!Current()) { pane.Note = ChangedFiles; return; }

        var run = await InspectFiles(OperationKind.Rename, stop, () =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            return BatchRenameRun.Prepare(journal => FileOperations.ForWindows(journal, Program.Reports), listing, picked, stop.Token);
        });
        stop.Token.ThrowIfCancellationRequested();
        if (!Current()) { pane.Note = ChangedFiles; return; }
        if (run is null) { pane.Note = "無法核對選取的檔案，未開始檔案操作。"; return; }
        var confirmed = await new OperationConfirmWindow(run.Plan).ShowDialog<Confirmed?>(this);
        if (confirmed is null) { pane.Note = BeforeFiles; return; }
        var answers = Answers.ForPlan(run.Plan, new Dictionary<int, ConflictChoice>(), confirmed.Value);
        stop.Token.ThrowIfCancellationRequested();
        await RunFiles(stop, run.Plan, answers, null, submitted, () =>
        {
            if (Current()) return true;
            pane.Note = ChangedFiles;
            return false;
        }, run);
    }
}

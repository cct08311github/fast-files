using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    // Capture only the visible choice. Its mapping into a large listing can take time.
    private static Task<(Selection? Items, string? Error)> ZipSelection(FileView source, bool opening, CancellationToken stop) =>
        Task.Run<(Selection?, string?)>(() =>
        {
            var choice = source.Choice!.Value;
            if (ZipText.ChoiceProblem(choice, opening) is { } problem) return (null, problem);
            var items = Selection.FromChoice(source.Listing, choice, out var why);
            return (items, items is null ? OperationText.ReasonText(why) : null);
        }, stop);

    private bool ZipCurrent(PaneView pane, FileView source, CancellationTokenSource stop)
    {
        stop.Token.ThrowIfCancellationRequested();
        if (_closed || _hidden) return false;
        if (pane == _active && source.Current()) return true;
        pane.Note = ChangedFiles;
        return false;
    }

    // Watch runs the read on its own thread and waits for it even when the dialog is cancelled.
    private async Task<T> ReadZip<T>(CancellationTokenSource stop, string title, string working, Func<ReadingWindow, T> read)
    {
        var reading = new ReadingWindow(title, stop.Cancel, working);
        try { return await Watch(stop, () => read(reading), () => (reading, reading.Finish)); }
        finally { reading.Finish(); }
    }

    [SupportedOSPlatform("windows")]
    private async Task OpenZip(PaneView pane, CancellationTokenSource stop, Action submitted)
    {
        CloseQuick();
        var source = new FileView(pane, pane.List.Choose());
        var (here, there, stacked) = (pane.Folder, Other.Folder, _stacked);
        bool Current() => ZipCurrent(pane, source, stop);
        var (items, error) = await ZipSelection(source, opening: true, stop.Token);
        if (!Current()) return;
        if (items is null) { pane.Note = error; return; }

        var checking = FileOperations.ForWindows(new ReadOnlyJournal(), Program.Reports);
        HeldArchive? archive = null;
        ExtractPlan plan;
        ExtractResult? result;
        try
        {
            var (view, problem) = await ReadZip<(ZipView?, string?)>(stop, "讀取 ZIP 進度", "正在讀取 ZIP", _ =>
            {
                var opened = checking.OpenArchive(items, stop.Token);
                // Take ownership before building the tree. Even if that or closing the progress window fails,
                // the finally below will see the handle once Watch has finished waiting for this worker.
                archive = opened.Archive;
                return archive is null ? (null, ZipText.OpenFailed(opened))
                    : ZipView.Read(archive.Reader, ZipNameCoding.Automatic, true, stop.Token);
            });
            if (!Current()) return;
            if (archive is not { } held || view is null) { pane.Note = problem; return; }

            while (true)
            {
                var request = await new ZipWindow(held.Name, view, here, there, stacked, items.SaysLeftOut, problem)
                    .ShowDialog<ZipRequest?>(this);
                if (!Current()) return;
                if (request is null) { pane.Note = null; return; }
                problem = null;
                if (request.Coding is { } coding)
                {
                    (view, problem) = await ReadZip(stop, "讀取 ZIP 進度", "正在讀取 ZIP",
                        _ => view.ChangeCoding(held.Reader, coding, stop.Token));
                    if (!Current()) return;
                    continue;
                }

                var target = request.ToOther ? there : here;
                plan = await ReadZip(stop, "準備解壓縮", "正在準備解壓縮",
                    _ => checking.PrepareExtract(held, view.Contents, request.Selected, target, stop.Token));
                if (!Current()) return;
                var confirmed = await new ExtractConfirmWindow(plan).Confirm(this);
                if (!Current()) return;
                if (!confirmed || plan.Refused != Reason.None) continue; // Keep the same view, checks and position.

                pane.Note = null;
                var progress = OperationProgressWindow.ForUnpack(plan.Files, plan.Bytes, stop.Cancel);
                result = await RunZip(progress, Current, submitted, engine => engine.RunExtract(plan, progress, stop.Token));
                break;
            }
        }
        finally
        {
            // Closing a file on a share can block. Never cancel the close or hold the file while showing the result.
            if (archive is not null)
            {
                var closing = Task.Factory.StartNew(archive.Dispose, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                var visit = pane.Visit;
                try
                {
                    await pane.WaitForClose(closing, () => !_closed && !_hidden && pane == _active && pane.Visit == visit,
                        "正在關閉 ZIP，請等候檔案釋放。");
                }
                // A close error must not replace a result or hide the original failure.
                catch (Exception closeError) { Program.Reports?.Report(DiagnosticStage.Interface, closeError); }
            }
        }
        // A cancellation after submission has an actual result, including anything left behind.
        if (_closed || _hidden || result is null) return;
        await new ZipResultWindow(plan, result).ShowDialog(this);
    }

    [SupportedOSPlatform("windows")]
    private async Task CreateZip(PaneView pane, CancellationTokenSource stop, Action submitted)
    {
        CloseQuick();
        var source = new FileView(pane, pane.List.Choose());
        var (here, there, stacked) = (pane.Folder, Other.Folder, _stacked);
        bool Current() => ZipCurrent(pane, source, stop);
        var (items, error) = await ZipSelection(source, opening: false, stop.Token);
        if (!Current()) return;
        if (items is null) { pane.Note = error; return; }

        var options = await new PackOptionsWindow(items, here, there, stacked).ShowDialog<PackRequest?>(this);
        if (!Current()) return;
        if (options is null) { pane.Note = null; return; }
        var checking = FileOperations.ForWindows(new ReadOnlyJournal(), Program.Reports);
        var target = options.ToOther ? there : here;
        var plan = await ReadZip(stop, "列出要壓縮的項目", "正在列出要壓縮的項目",
            reading => checking.PreparePack(items, target, options.Name, reading, stop.Token));
        if (!Current()) return;
        var confirmed = await new PackConfirmWindow(plan).ShowDialog<bool>(this);
        if (!Current()) return;
        if (plan.Refused != Reason.None) { pane.Note = null; return; }
        if (!confirmed) { pane.Note = BeforeFiles; return; }

        pane.Note = null;
        var progress = OperationProgressWindow.ForPack(plan.Files, plan.Bytes, stop.Cancel);
        var result = await RunZip(progress, Current, submitted, engine => engine.RunPack(plan, progress, stop.Token));
        if (_closed || _hidden || result is null) return;
        await new PackResultWindow(plan, result).ShowDialog(this);
        if (!_closed && !_hidden && items.SaysLeftOut is { } leftOut) pane.Note = leftOut;
    }

    // The only writing path, shared by packing and unpacking. FileWork reports any exception after submission
    // as an uncertain result. Never let a cancelled task hide the engine's account of the operation.
    private async Task<T?> RunZip<T>(OperationProgressWindow progress, Func<bool> current, Action submitted,
        Func<FileOperations, T> run) where T : class
    {
        var shown = progress.ShowDialog(this);
        try
        {
            if (shown.IsCompleted) throw new InvalidOperationException();
            if (!current()) return null;
            _history.Retire();
            try
            {
                submitted();
                return await Task.Factory.StartNew(() =>
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                    using var journal = new OperationJournal(static () => new FileJournal(), Program.Reports);
                    return run(FileOperations.ForWindows(journal, Program.Reports));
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
    }
}

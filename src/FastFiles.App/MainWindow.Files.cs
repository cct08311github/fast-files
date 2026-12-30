using System.Runtime.Versioning;
using Avalonia.Controls;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    private readonly PaneClipboard _paneClipboard;
    private readonly UndoHistory _history = new();
    private CancellationTokenSource? _fileStop;
    private const string BeforeFiles = "已取消，未開始檔案操作。";
    private const string ChangedFiles = "清單或選取已變更，請重新確認。未開始檔案操作。";

    // What every way to change files needs, apart from the panes it is about.
    private bool FilesAllowed() =>
        OperatingSystem.IsWindows() && !_closed && !_hidden && !_measuring && !_options.Measuring
        && _options.DataFolder is null && !Program.Raised && _fileStop is null && !_history.Busy
        && _preview is not { Quick: false } && !DialogOpen;

    private bool CanUseFiles(string command) =>
        FilesAllowed()
        && (command is "file.undo" or "file.restore" || _active.ReadyForFiles
            && (command is not ("file.copy" or "file.move" or "folder.compare" or "folder.sync") || Other.ReadyForFiles));

    // The visible choice can change without a visit, for example when the version grouping completes.
    private sealed class FileView(PaneView pane, Choice? choice)
    {
        private readonly int _visit = pane.Visit;
        public Listing Listing { get; } = pane.List.Listing;
        public Choice? Choice => choice;

        public bool Current()
        {
            if (!pane.ReadyForFiles || _visit != pane.Visit || !ReferenceEquals(pane.List.Listing, Listing)) return false;
            if (choice is not { } original) return true;
            var now = pane.List.Choose();
            return now.Hidden == original.Hidden && now.Items.AsSpan().SequenceEqual(original.Items);
        }
    }

    // Planning and capturing a selection must be read-only. Even an accidental write through this
    // interface stops before the engine can change an item.
    private sealed class ReadOnlyJournal : IOperationJournal
    {
        public void Write(JournalRecord record) => throw new InvalidOperationException();
    }

    private async Task FileAction(string command)
    {
        if (!CanUseFiles(command) || !OperatingSystem.IsWindows()) return;
        var pane = _active;
        await FileWork(pane, command is "file.clipcopy" or "file.cut" or "file.paste", (stop, submitted) =>
        {
            if (!OperatingSystem.IsWindows()) return Task.CompletedTask;
            return RunCommand(command, pane, stop, submitted);
        });
    }

    // One at a time, cancellable with Esc, and every failure is said in the pane.
    private async Task FileWork(PaneView pane, bool usesClipboard, Func<CancellationTokenSource, Action, Task> work)
    {
        using var stop = new CancellationTokenSource();
        _fileStop = stop;
        var started = false;
        try { await work(stop, () => started = true); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !started)
        {
            if (usesClipboard) _paneClipboard.Forget();
            if (!_closed && !_hidden) pane.Note = BeforeFiles;
        }
        catch (Exception error)
        {
            if (usesClipboard) _paneClipboard.Forget();
            Program.Reports?.Report(DiagnosticStage.Interface, error);
            if (!_closed && !_hidden) pane.Note = started
                ? "無法確認完整結果。請先核對檔案和操作紀錄，勿直接重做。"
                : "這次操作未開始，請查看診斷日誌。";
        }
        finally
        {
            _fileStop = null;
            if (!_closed && !_hidden) _active.Filter.Focus();
        }
    }

    // Within FileWork, which owns the cancellation, the error reporting and the focus afterwards.
    [SupportedOSPlatform("windows")]
    private async Task RunCommand(string command, PaneView pane, CancellationTokenSource stop, Action submitted)
    {
        if (command is "file.undo" or "file.restore")
        {
            CloseQuick();
            var row = await new UndoWindow(_history, command == "file.restore").ShowDialog<UndoHistory.Row?>(this);
            if (row is null || stop.IsCancellationRequested || _closed || _hidden) return;
            await RunFiles(stop, null, null, row, submitted);
            return;
        }
        if (command == "file.batchrename")
        {
            await BatchRename(pane, stop, submitted);
            return;
        }
        if (command == "folder.compare")
        {
            await CompareFolders(stop, submitted);
            return;
        }
        if (command == "folder.sync")
        {
            await SyncFolders(stop, submitted);
            return;
        }
        if (command == "zip.open")
        {
            await OpenZip(pane, stop, submitted);
            return;
        }
        if (command == "zip.create")
        {
            await CreateZip(pane, stop, submitted);
            return;
        }

        var saving = command is "file.clipcopy" or "file.cut";
        var transfer = command is "file.copy" or "file.move";
        if (transfer) CloseQuick(); // Reveal the receiving pane before asking for confirmation.
        var observed = saving ? _paneClipboard.Observe() : default;
        var intent = command == "file.paste" ? _paneClipboard.Take() : null;
        var paste = intent?.Selection;
        if (command == "file.paste" && paste is null)
        {
            pane.Note = "無法貼上，請在這個視窗重新複製或剪下。";
            return;
        }
        var kind = command switch
        {
            "file.copy" or "file.clipcopy" => OperationKind.Copy,
            "file.move" or "file.cut" => OperationKind.Move,
            "file.rename" => OperationKind.Rename,
            "file.newfolder" => OperationKind.CreateFolder,
            "file.paste" => paste!.Kind,
            _ => throw new InvalidOperationException(),
        };
        var source = new FileView(pane, paste is null && kind != OperationKind.CreateFolder ? pane.List.Choose() : null);
        var target = transfer ? new FileView(Other, null) : null;
        var destination = kind == OperationKind.Rename ? null : (target ?? source).Listing.Folder;
        var checking = FileOperations.ForWindows(new ReadOnlyJournal(), Program.Reports);
        bool SameView() => pane == _active && !_closed && !_hidden && source.Current() && target?.Current() != false;

        Selection? items = paste?.Items;
        if (source.Choice is { } choice)
        {
            if (choice.Items.Length == 0) { pane.Note = choice.SaysLeftOut ?? "請先選取項目。"; return; }
            if (kind == OperationKind.Rename && choice.Items.Length != 1)
            {
                pane.Note = "改名請只選取一個項目。要一次改多個，請按 Ctrl+M 批次改名。";
                return;
            }
            var selected = await Task.Run(() =>
            {
                var value = Selection.FromChoice(source.Listing, choice, out var why);
                return (value, why);
            }, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (!SameView()) { pane.Note = ChangedFiles; return; }
            if (selected.value is null) { pane.Note = OperationText.ReasonText(selected.why); return; }
            items = selected.value;
            if (saving)
            {
                var request = _paneClipboard.Begin(kind, items, observed);
                if (request is null) { pane.Note = "剪貼簿已變更或無法使用，請重新複製或剪下。"; return; }
                pane.Note = "正在核對選取的檔案，按 Esc 可取消。";
                var (saved, refusal) = await Task.Run(() =>
                {
                    var value = checking.CapturePasteSelection(kind, items, stop.Token, out var why);
                    return (value, why);
                }, stop.Token);
                stop.Token.ThrowIfCancellationRequested();
                if (saved is null || !SameView() || !IsActive)
                {
                    _paneClipboard.Forget();
                    pane.Note = saved is null ? OperationText.ReasonText(refusal) : ChangedFiles;
                    return;
                }
                pane.Note = _paneClipboard.Publish(request, saved) switch
                {
                    ClipboardPublication.Published => (kind == OperationKind.Copy
                        ? $"已複製 {choice.Items.Length:N0} 個檔案，可貼上。"
                        : $"已剪下 {choice.Items.Length:N0} 個檔案，請在這個視窗貼上。") + choice.SaysLeftOut,
                    ClipboardPublication.Unchanged => "沒有複製或剪下，請核對名稱、路徑及剪貼簿狀態。",
                    _ => "剪貼簿可能已變更，請勿貼上。請重新複製或剪下。",
                };
                return;
            }
        }

        string? name = null;
        if (kind is OperationKind.CreateFolder or OperationKind.Rename)
        {
            var previous = items?.Items[0].Name;
            name = previous is null ? await Ask("新資料夾", "請輸入資料夾名稱", "")
                : SafeNames.IsWellFormedUtf16(previous) && SafeNames.Shown(previous) == previous
                    ? await Ask("改名", "請輸入新名稱", previous)
                    : await Ask("改名", "原名稱含有看不見的字元。請完整輸入新名稱。", "");
            if (name is null) { pane.Note = BeforeFiles; return; }
            if (!SafeNames.IsNewName(name) || SafeNames.Shown(name) != name)
            {
                pane.Note = "名稱含有無法使用或看不見的字元，未開始檔案操作。";
                return;
            }
        }

        var operation = new OperationRequest(kind, items, destination, name);
        stop.Token.ThrowIfCancellationRequested();
        if (!SameView()) { pane.Note = ChangedFiles; return; }
        var (plan, problem) = await InspectFiles(kind, stop, () =>
        {
            var planned = checking.PrepareInteractive(operation, stop.Token);
            return (planned, paste?.Validate(planned, stop.Token) ?? Reason.None);
        });
        if (problem != Reason.None)
        {
            _paneClipboard.Forget();
            pane.Note = "無法貼上。" + OperationText.ReasonText(problem) + "請重新複製或剪下。";
            return;
        }
        stop.Token.ThrowIfCancellationRequested();
        if (!SameView()) { pane.Note = ChangedFiles; return; }
        await ConfirmAndRun(pane, checking, plan, stop, submitted, CheckRequest);

        bool CheckRequest()
        {
            if (!SameView()) { pane.Note = ChangedFiles; return false; }
            // Validate again after opening the progress dialog, with no await before submission.
            if (intent is null || _paneClipboard.Current(intent)) return true;
            _paneClipboard.Forget();
            pane.Note = "剪貼簿已變更，請重新複製或剪下。未開始檔案操作。";
            return false;
        }
    }

    // The one way from a checked plan to the disk. If a choice determines which permissions change,
    // resolve the conflicts first. Bind the answers only after the last dialog.
    private async Task ConfirmAndRun(PaneView pane, FileOperations checking, OperationPlan plan, CancellationTokenSource stop,
        Action submitted, Func<bool> checkRequest)
    {
        var chooseFirst = OperationText.ChooseBeforeConfirming(plan);
        FileOperations.ConflictDecisions? decisions = null;
        if (chooseFirst && !await Choose()) return;
        stop.Token.ThrowIfCancellationRequested();
        if (_closed || _hidden) return;
        var confirmed = await new OperationConfirmWindow(plan, decisions).ShowDialog<Confirmed?>(this);
        if (confirmed is null) { pane.Note = BeforeFiles; return; }
        if (!chooseFirst && (plan.Request.Kind is OperationKind.Copy or OperationKind.Move) && !await Choose()) return;
        stop.Token.ThrowIfCancellationRequested();
        if (_closed || _hidden) return;
        var answers = decisions?.Confirm(confirmed.Value)
            ?? Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), confirmed.Value);
        await RunFiles(stop, plan, answers, null, submitted, checkRequest);

        async Task<bool> Choose()
        {
            var (choices, refused) = await AskConflicts(checking, plan, stop);
            decisions = choices;
            if (choices is not null) return true;
            pane.Note = OperationText.ReasonText(refused) + BeforeFiles;
            return false;
        }
    }

    private Task<T> InspectFiles<T>(OperationKind kind, CancellationTokenSource stop, Func<T> read) =>
        Watch(stop, read, () =>
        {
            var progress = new OperationProgressWindow(kind, stop.Cancel);
            return (progress, progress.Finish);
        });

    // Show the window only for slow work, and close it only when the work has really ended.
    private async Task<T> Watch<T>(CancellationTokenSource stop, Func<T> read, Func<(Window Window, Action Finish)> open)
    {
        stop.Token.ThrowIfCancellationRequested();
        // Reading can change the thread's placeholder mode. A thread left that way must not return to the shared pool.
        var work = Task.Factory.StartNew(read, stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (await Task.WhenAny(work, Task.Delay(240)) == work || _closed || _hidden || stop.IsCancellationRequested)
            return await work;
        Action finish;
        Task shown;
        try
        {
            var progress = open();
            finish = progress.Finish;
            shown = progress.Window.ShowDialog(this);
        }
        catch (Exception error)
        {
            Program.Reports?.Report(DiagnosticStage.Interface, error);
            stop.Cancel();
            return await work;
        }
        try { return await work; }
        finally { finish(); await shown; }
    }

    private async Task<(FileOperations.ConflictDecisions? Choices, Reason Refusal)> AskConflicts(FileOperations checking, OperationPlan plan,
        CancellationTokenSource stop)
    {
        var decisions = checking.DecideConflicts(plan);
        while (decisions.Current is { } item)
        {
            var suggestion = await InspectFiles(plan.Request.Kind, stop, () => decisions.SuggestName(stop.Token));
            stop.Token.ThrowIfCancellationRequested();
            if (_closed || _hidden) return (null, Reason.None);
            var dialog = new ConflictWindow(item, suggestion, decisions.Remaining, decisions.Reserved);
            var response = await dialog.ShowDialog<ConflictResponse?>(this);
            if (response is null) return (null, Reason.None);
            var reason = decisions.Choose(response.Choice, response.ApplyToRemaining, response.NewName);
            if (reason != Reason.None) return (null, reason);
        }
        return (decisions, Reason.None);
    }

    private async Task RefreshAfterOperation(PaneView pane)
    {
        var visit = pane.Visit;
        try
        {
            var reading = pane.Refresh();
            visit = pane.Visit; // Reading again is a visit of its own, counted before the first wait.
            await reading;
        }
        catch (Exception error)
        {
            Program.Reports?.Report(DiagnosticStage.Interface, error);
            if (!_closed && !_hidden && pane.Visit == visit) pane.Note = "無法更新畫面，請重新讀取資料夾。";
        }
    }

    private async Task RunFiles(CancellationTokenSource stop, OperationPlan? plan, Answers? answers,
        UndoHistory.Row? row, Action submitted, Func<bool>? checkRequest = null, BatchRenameRun? batch = null)
    {
        var progress = row is null ? new OperationProgressWindow(plan!, stop.Cancel)
            : new OperationProgressWindow(row, stop.Cancel);
        var shown = progress.ShowDialog(this);
        OperationResult? result = null;
        UndoHistory.Attempt? attempt = null;
        var matched = false;
        try
        {
            if (shown.IsCompleted || _closed || _hidden) throw new InvalidOperationException();
            stop.Token.ThrowIfCancellationRequested();
            // A dialog that failed to open must never retire the last batch or consume an undo.
            if (row is not null)
            {
                attempt = _history.Take(row);
                if (attempt is null)
                {
                    _active.Note = "這項操作已無法復原。請先查看操作紀錄。";
                    return;
                }
            }
            else
            {
                if (checkRequest?.Invoke() != true) return;
                if (!_history.Begin(plan!)) { _active.Note = ChangedFiles; return; }
            }
            try
            {
                submitted();
                // As in Watch: the engine gets a thread of its own.
                result = await Task.Factory.StartNew(() =>
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                    using var journal = new OperationJournal(static () => new FileJournal(), Program.Reports);
                    // The batch plan can only be run by the engine that issued it.
                    if (batch is not null) return batch.Execute(plan!, answers!, journal, progress, stop.Token);
                    var engine = FileOperations.ForWindows(journal, Program.Reports);
                    return attempt is null ? engine.Execute(plan!, answers!, progress, stop.Token)
                        : engine.Undo(attempt.Record, stop.Token);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            finally
            {
                matched = attempt is null ? _history.Finish(plan!, result) : _history.Finish(attempt, result);
                if (!_closed && !_hidden)
                {
                    // Refresh both views. The target might also be visible through another name.
                    _ = RefreshAfterOperation(_left);
                    _ = RefreshAfterOperation(_right);
                }
            }
        }
        finally { progress.Finish(); await shown; }
        if (_closed || _hidden) return;
        if (!matched || result is null) throw new InvalidOperationException();
        var feedback = attempt is null ? new OperationResultWindow(plan!, result) : new OperationResultWindow(attempt.Record, result);
        await feedback.ShowDialog(this);
    }
}

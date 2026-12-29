using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace FastFiles.Core.Operations;

/// <summary>
/// Changes files in two steps: <see cref="Prepare"/> only reads and says what would happen and what has to be asked,
/// <see cref="Execute"/> does it with the answers. Items run one after another on the calling thread, which must not be
/// the window's. Anything that does not look as it did stops that item before it is touched.
/// </summary>
public sealed partial class FileOperations
{
    private readonly IFileSystem _files;
    private readonly IOperationJournal _journal;

    private readonly DiagnosticEvents? _reports;

    internal FileOperations(IFileSystem files, IOperationJournal journal, TimeProvider? clock = null,
        DiagnosticEvents? reports = null) =>
        (_files, _journal, _clock, _reports) = (files, journal, clock ?? TimeProvider.System, reports);

    // Only for saying when a run was last heard of; nothing is decided by it, and there is no timer.
    private readonly TimeProvider _clock;

    // Tests can advance a wait without a timer. Real waits can be interrupted by the user.
    internal Action<TimeSpan>? Pause { get; init; }

    [SupportedOSPlatform("windows")]
    public static FileOperations ForWindows(IOperationJournal journal, DiagnosticEvents? reports = null) =>
        new(new WindowsFileSystem(), journal, reports: reports);

    private static readonly ItemStamp NoStamp = new(default, 0, 0, 0, 0, 0, 0);

    /// <summary>Ends one item. Thrown only inside this class and never leaves it.</summary>
    private sealed class Halt(Outcome outcome, Reason reason, int code = 0) : Exception
    {
        public Outcome Outcome { get; } = outcome;
        public Reason Reason { get; } = reason;
        public int Code { get; } = code;
    }

    private static Halt Refuse(Reason reason) => new(Outcome.Refused, reason);

    /// <summary>A held folder with what the journal and undo need to know about it.</summary>
    private sealed class Folder(IHeld held, FolderRef about) : IDisposable
    {
        public IHeld Held { get; } = held;
        public FolderRef Ref { get; } = about;
        /// <summary>Set when a folder on a server was no longer found to be itself; it is then held afresh.</summary>
        public bool Lost { get; set; }
        public bool OnServer => Ref.Id.OnServer;
        public void Dispose() => Held.Dispose();
    }

    /// <summary>How far one item came with what has to be told or written down however it ends.</summary>
    private sealed class Step
    {
        /// <summary>The record of a step that is on the journal as intended and has no end there yet.</summary>
        public JournalRecord? Unfinished;
        public Guid Attempt;
        public Exception? Fault;
        /// <summary>A write failed, possibly while recording another failure.</summary>
        public bool NotRecorded;
        /// <summary>True from just before a call that changes what is under a name that the user sees.</summary>
        public bool Changing;
        public FolderRetention? Retention;
        public string? AlternateName;
    }

    /// <summary>What is common to the items of one run, and what is held and looked up only once for all of them.</summary>
    private sealed class Run(OperationPlan plan, Answers answers, IProgress<OperationProgress>? progress, TimeProvider clock,
        CancellationToken stop)
        : IDisposable
    {
        /// <summary>The folders, held from the first item that needs them to the end of the run.</summary>
        public Folder? Source, Target;
        public HashSet<string>? Reserved;
        public HashSet<string>? TypedNames;
        /// <summary>The file that keeps the target folder from being empty, and its name.</summary>
        public IHeld? Anchor;
        public string AnchorName = "";
        /// <summary>Whether the target keeps streams; null while the volume has not said, so it is asked again.</summary>
        public bool? Streams;
        /// <summary>The access list of the target and who moves, as they were when the first item was moved.</summary>
        public (AccessList? Target, Account? Me, bool Asked) Rights;
        /// <summary>The last two lists that were judged, and what came of it.</summary>
        public (AccessList Target, AccessList Item, bool IsFolder, bool More)? Judged;

        public void Dispose()
        {
            _reports.Dispose();
            Anchor?.Dispose();
            Target?.Dispose();
            Source?.Dispose();
        }

        public OperationPlan Plan { get; } = plan;
        public Answers Answers { get; } = answers;
        private readonly OperationReports _reports = new(progress, clock, stop);
        public CancellationToken Stop { get; } = stop;
        /// <summary>The bytes last reported of the running copy, including earlier streams.</summary>
        public long Sofar;
        /// <summary>What is copied completely so far.</summary>
        public long Bytes, Files;
        /// <summary>Why nothing more is started: the server is gone, or the journal cannot be written.</summary>
        public Reason Broken;
        /// <summary>Set when a file was copied from a server.</summary>
        public bool FromServer;
        /// <summary>The items whose move was asked about, looked up once for each item.</summary>
        public HashSet<int> KeptPermissions { get; } =
            [.. plan.Warnings.Where(w => w.Kind == WarningKind.KeepsOldPermissions).Select(w => w.Number)];
        /// <summary>The item that is running.</summary>
        public Step Now = new();

        /// <summary>Tells the window how far the run is. What it does with that can never harm the run.</summary>
        public void Report(long bytes, int number, OperationPhase phase = OperationPhase.Working) =>
            _reports.Report(new OperationProgress(bytes, Files, number) { Phase = phase });
    }

    public OperationPlan Prepare(OperationRequest request, CancellationToken stop) => Prepare(request, stop, false);

    // Test the copy and readback part of a move in isolation. Do not enable a move in the window
    // until the final removal has its own protection and verification.
    internal OperationPlan PrepareCrossVolume(OperationRequest request, CancellationToken stop)
    {
        if (request.Kind != OperationKind.Move) throw new ArgumentException(null, nameof(request));
        return Prepare(request, stop, true);
    }

    // Kept separate from both the copy-only probe and the public same-volume move.
    internal OperationPlan PrepareVerifiedMove(OperationRequest request, CancellationToken stop)
    {
        if (request.Kind != OperationKind.Move) throw new ArgumentException(null, nameof(request));
        return Prepare(request, stop, acrossVolumes: true, removeVerifiedSource: true);
    }

    private OperationPlan Prepare(OperationRequest request, CancellationToken stop, bool acrossVolumes,
        bool removeVerifiedSource = false, bool interactive = false)
    {
        var items = new List<PlannedItem>();
        var warnings = new List<Warning>();
        FolderRef? source = null, target = null;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_drop, request.Items?.Drop)) throw Refuse(Reason.NotSupported);
            switch (request.Kind)
            {
                case OperationKind.Rename: PlanRename(request, items, ref source); break;
                case OperationKind.CreateFolder: PlanCreate(request, items, ref target); break;
                case OperationKind.Move when acrossVolumes:
                case OperationKind.Copy: PlanCopy(request, items, warnings, ref source, ref target, stop); break;
                case OperationKind.Move: PlanMove(request, items, warnings, ref source, ref target, stop); break;
                default: throw Refuse(Reason.NotSupported);
            }
            if (interactive && request.Items is { } selection && request.Kind != OperationKind.CreateFolder)
            {
                HashSet<int>? stale = null;
                for (var i = 0; i < items.Count; i++)
                {
                    stop.ThrowIfCancellationRequested();
                    var item = items[i];
                    if (item.Refused != Reason.None) continue;
                    var reason = CreationMismatch(item.Source, selection.Items[item.Number]);
                    if (reason == Reason.None) continue;
                    items[i] = item with { Refused = reason, Conflict = null };
                    (stale ??= []).Add(item.Number);
                }
                if (stale is not null) warnings.RemoveAll(warning => stale.Contains(warning.Number));
            }
        }
        catch (Halt halt)
        {
            if (halt.Code != 0 && halt.Outcome is Outcome.Failed or Outcome.Unknown)
                _reports?.Report(DiagnosticStage.Planning, code: halt.Code);
            // Nothing could be looked at, so every chosen item says why.
            items.Clear();
            warnings.Clear();
            var names = request.Items?.Items.Select(i => i.Name).ToArray() ?? [request.NewName ?? ""];
            for (var i = 0; i < names.Length; i++) items.Add(new PlannedItem(i, names[i], NoStamp, null, halt.Reason));
        }
        return new OperationPlan(Guid.NewGuid(), request, items.ToImmutableArray(),
            items.Count(i => i.Refused == Reason.None && !i.Source.IsFolder),
            items.Where(i => i.Refused == Reason.None).Sum(i => acrossVolumes ? 2 * i.TransferBytes : i.Source.Size),
            warnings.ToImmutableArray())
        {
            SourceFolder = source, TargetFolder = target, AcrossVolumes = acrossVolumes,
            RemoveVerifiedSource = removeVerifiedSource,
        }.Issue();
    }

    public OperationResult Execute(OperationPlan plan, Answers answers, IProgress<OperationProgress>? progress, CancellationToken stop)
    {
        if (!plan.IsOriginal) return Rejected(plan, Reason.NotConfirmed);
        if (plan.RenameOwner is { } owner)
        {
            if (!ReferenceEquals(this, owner) || !answers.Bound || !plan.Accept(answers)
                || answers.Conflicts.Count != 0 || answers.Names.Count != 0)
                return Rejected(plan, Reason.NotConfirmed);
            return RunBatchRename(plan, answers, progress, stop);
        }
        var drop = plan.Request.Items?.Drop;
        if ((plan.AcrossVolumes || drop is not null) && !answers.Bound || !plan.Accept(answers))
            return Rejected(plan, Reason.NotConfirmed);
        if (drop is null) return RunAccepted(plan, answers, progress, stop);
        if (stop.IsCancellationRequested) return Rejected(plan, Reason.Cancelled);
        var restoreFailed = false;
        var result = WithDrop(plan, drop, stop, engine => engine.RunAccepted(plan, answers, progress, stop), out var restored,
            () => restoreFailed = true);
        if (result is null)
        {
            var refused = Rejected(plan, stop.IsCancellationRequested ? Reason.Cancelled : Reason.DropChanged);
            if (!restoreFailed) return refused;
            _reports?.Report(DiagnosticStage.Copying);
            return refused with { WorkerRestoreFailed = true };
        }
        if (restored) return result;
        _reports?.Report(DiagnosticStage.Copying);
        return result with { WorkerRestoreFailed = true };
    }

    private static OperationResult Rejected(OperationPlan plan, Reason reason) =>
        new(plan.Id, plan.Items.Select(i => new ItemResult(i.Number,
            reason == Reason.Cancelled ? Outcome.Cancelled : Outcome.Refused, reason, 0, null)).ToArray());

    private OperationResult RunAccepted(OperationPlan plan, Answers answers, IProgress<OperationProgress>? progress,
        CancellationToken stop, HeldRenames? renames = null)
    {
        using var run = new Run(plan, answers.Snapshot(), progress, _clock, stop);
        var results = new List<ItemResult>(plan.Items.Count);
        foreach (var item in plan.Items)
        {
            ItemResult result;
            if (item.Refused != Reason.None) result = new(item.Number, Outcome.Refused, item.Refused, 0, null);
            else if (stop.IsCancellationRequested) result = new(item.Number, Outcome.Cancelled, Reason.Cancelled, 0, null);
            else if (run.Broken != Reason.None)
                result = new(item.Number, renames is null ? Outcome.Failed : Outcome.Skipped, run.Broken, 0, null);
            else if (item.Conflict is { } conflict && !run.Answers.Bound
                && run.Answers.For(item.Number) is ConflictChoice.Overwrite or ConflictChoice.KeepBoth)
            {
                var why = run.Answers.For(item.Number) == ConflictChoice.Overwrite && conflict.WhyNot == Reason.UnknownIdentity
                    ? Reason.UnknownIdentity : Reason.NotSupported;
                result = new(item.Number, Outcome.Refused, why, 0, null);
            }
            else
            {
                run.Now = new Step();
                try
                {
                    result = plan.Request.Kind switch
                    {
                        OperationKind.Rename => Rename(run, item, renames),
                        OperationKind.CreateFolder => Create(run, item),
                        OperationKind.Move or OperationKind.Copy when Replacing(run, item) => Replace(run, item),
                        OperationKind.Move when plan.AcrossVolumes => Copy(run, item),
                        OperationKind.Move => Move(run, item),
                        OperationKind.Copy => Copy(run, item),
                        _ => throw Refuse(Reason.NotSupported),
                    };
                }
                catch (Halt halt)
                {
                    result = new(item.Number, halt.Outcome, halt.Reason, halt.Code, null);
                }
                // Anything else is a fault of the program or of the system. It ends this item, not what came before.
                catch (Exception e) { result = Faulted(run.Now, item.Number, e); }
                result = End(run.Now, result, plan.Request.Kind switch
                {
                    OperationKind.Copy => DiagnosticStage.Copying,
                    OperationKind.Move => DiagnosticStage.Moving,
                    OperationKind.Rename => DiagnosticStage.Renaming,
                    OperationKind.CreateFolder => DiagnosticStage.CreatingFolder,
                    OperationKind.Delete => DiagnosticStage.Deleting,
                    _ => DiagnosticStage.Unknown,
                });
            }
            if (result.Reason is Reason.ConnectionLost or Reason.JournalFailed) run.Broken = result.Reason;
            else if (result.NotRecorded) run.Broken = Reason.JournalFailed;
            else if (result.SourceChangedAfterCopy) run.Broken = Reason.PriorSourceChanged;
            else if (result.Outcome == Outcome.Unknown && (plan.RemoveVerifiedSource || Replacing(run, item)))
                run.Broken = Reason.SystemError;
            if (renames is not null)
            {
                if (result.Outcome == Outcome.Done) run.Files++;
                else if (run.Broken == Reason.None) run.Broken = result.Reason == Reason.None ? Reason.SystemError : result.Reason;
            }
            results.Add(result);
            run.Report(run.Bytes, item.Number);
        }
        var (changed, unread) = RightsAfter(run);
        return new OperationResult(plan.Id, results)
        {
            ServerChangesNotExcluded = run.FromServer, TargetRightsChanged = changed, TargetRightsUnread = unread,
        };
    }

    // A name can still answer after the server dropped the handle. Probe the handle before opening any child.
    // If the session was lost, a path alone cannot identify the old folder.
    private bool MustReopen(Folder? folder, Reason gone)
    {
        if (folder is not { OnServer: true }) return false;
        if (!folder.Lost)
        {
            try { CheckFolder(folder, gone); return false; }
            catch (Halt) { folder.Lost = true; }
        }
        if (!folder.Ref.Id.IsKnown) throw Refuse(gone);
        return true;
    }

    private Folder SourceOf(Run run)
    {
        if (MustReopen(run.Source, Reason.SourceChanged))
        {
            run.Source!.Dispose();
            run.Source = null;
        }
        return run.Source ??= HoldSource(run.Plan.Request.Items!.Folder, run.Plan.SourceFolder);
    }

    // A server that lost the session holds nothing: the folder is held and checked afresh, and a new anchor is made.
    private Folder TargetOf(Run run)
    {
        if (MustReopen(run.Target, Reason.TargetChanged))
        {
            run.Anchor?.Dispose();
            run.Anchor = null;
            run.Streams = null;
            run.Judged = null;
            run.Target!.Dispose();
            run.Target = null;
        }
        return run.Target ??= Hold(run.Plan.Request.TargetFolder, run.Plan.TargetFolder);
    }

    // Read once more when the run is over: a change on the way could not be asked about, so at least it is told. A list
    // that cannot be read, then or now, is told as that and not as a change.
    private (bool Changed, bool Unread) RightsAfter(Run run)
    {
        if (!run.Rights.Asked) return default;
        try
        {
            var now = run.Target is null ? null : _files.ReadAccess(run.Target.Held);
            return run.Rights.Target is { } was && now is not null ? (!now.SameAs(was), false) : (false, true);
        }
        catch (Exception) { return (false, true); }
    }

    private static ItemResult Faulted(Step at, int number, Exception e)
    {
        at.Fault = e;
        return new(number, at.Changing ? Outcome.Unknown : Outcome.Failed, Reason.SystemError, e.HResult, null);
    }

    // Every way out after "intended" has an end on the journal, except the one where nothing is known.
    private ItemResult End(Step at, ItemResult result, DiagnosticStage stage)
    {
        if (at.Unfinished is { } record && result.Outcome != Outcome.Unknown) TryLog(at, record, JournalStep.Failed);
        if (at.AlternateName is not null && result.Outcome is Outcome.Done or Outcome.Unknown or Outcome.CopiedSourceKept)
            result = result with { AlternateName = at.AlternateName };
        if (at.Retention is not null) result = result with { Retention = at.Retention };
        // The journal has its own failure notification. Never queue the record, names or the item.
        if (result.Outcome is Outcome.Failed or Outcome.Unknown or Outcome.CopiedSourceKept
            && result.Reason is not (Reason.JournalFailed or Reason.Cancelled or Reason.ComparisonCancelled))
            _reports?.Report(stage, at.Fault, result.WindowsError != 0 ? result.WindowsError : null);
        return at.NotRecorded ? result with { NotRecorded = true } : result;
    }

    // Errors as reasons. A server of Windows keeps the names of devices to itself, which is its answer "access denied".
    private static Reason Why(FsError error, string name, bool onServer, Reason gone = Reason.SourceChanged) => error.Kind switch
    {
        FsKind.AccessDenied when onServer && SafeNames.IsDevice(name) => Reason.NameRefusedByServer,
        FsKind.NotFound => gone,
        FsKind.NameTaken => Reason.NameTaken,
        FsKind.InUse => Reason.InUse,
        FsKind.DiskFull => Reason.DiskFull,
        FsKind.ConnectionLost => Reason.ConnectionLost,
        FsKind.OtherVolume => Reason.OtherVolume,
        FsKind.NameInvalid => Reason.InvalidName,
        FsKind.NotEmpty => Reason.TargetChanged,
        FsKind.Cancelled => Reason.Cancelled,
        _ => Reason.SystemError,
    };

    // What another program has open is left alone on purpose, so that is "refused" and not a failure.
    private static Halt Fail(FsError error, string name, bool onServer, Reason gone = Reason.SourceChanged) =>
        new(error.Kind == FsKind.InUse ? Outcome.Refused : Outcome.Failed, Why(error, name, onServer, gone), error.Code);

    // A missing or different folder of the items is a changed source, not a changed target.
    private Folder HoldSource(string? path, FolderRef? expected = null) => Hold(path, expected, Reason.SourceChanged);

    private Folder Hold(string? path, FolderRef? expected = null, Reason gone = Reason.TargetChanged)
    {
        if (path is null || !SafeNames.IsExactFolder(path)) throw Refuse(Reason.InvalidPath);
        var error = _files.HoldFolder(path, out var held);
        if (!error.Ok) throw Fail(error, "", false, gone);
        try
        {
            var stamp = Read(held!, "", false);
            var failed = _files.FinalPath(held!, out var final);
            if (!failed.Ok) throw Fail(failed, "", stamp.Id.OnServer, gone);
            if (!stamp.IsFolder || !stamp.IsOrdinary) throw Refuse(gone);
            if (expected is not null && !SameFolder(expected, stamp.Id, final)) throw Refuse(gone);
            return new Folder(held!, new FolderRef(final, stamp.Id));
        }
        catch
        {
            held!.Dispose();
            throw;
        }
    }

    // Whether it is still the folder that was looked at. Equal numbers that are not complete say nothing alone, and then
    // the path has to be the same as well; a folder's size and time change with what happens in it.
    private static bool SameFolder(FolderRef was, FileIdentity now, string path) =>
        was.Id.Equals(now) && (now.IsKnown || path.Equals(was.FinalPath, StringComparison.OrdinalIgnoreCase));

    // A held folder that is empty can still be turned into a junction, so its tag is read again before it is used, and
    // on a server, where a lost session holds nothing, that it is still the same one.
    private void StillThatFolder(Folder folder, Reason gone = Reason.TargetChanged)
    {
        try { CheckFolder(folder, gone); }
        catch
        {
            folder.Lost |= folder.OnServer;
            throw;
        }
    }

    private void CheckFolder(Folder folder, Reason gone)
    {
        var stamp = Read(folder.Held, "", folder.OnServer, gone);
        var path = folder.Ref.FinalPath;
        if (!stamp.Id.IsKnown)
        {
            var asked = _files.FinalPath(folder.Held, out path);
            if (!asked.Ok) throw Fail(asked, "", folder.OnServer, gone);
        }
        if (!stamp.IsFolder || !stamp.IsOrdinary || !SameFolder(folder.Ref, stamp.Id, path)) throw Refuse(gone);
    }

    private ItemStamp Read(IHeld item, string name, bool onServer, Reason gone = Reason.SourceChanged)
    {
        var error = _files.Stamp(item, out var stamp);
        return error.Ok ? stamp! : throw Fail(error, name, onServer, gone);
    }

    // A folder's size and time change with what is in it, and the listing of its parent may be behind. So the time of
    // its last change is compared only when nothing else tells which folder it is. When it was made does not change, and
    // so shows another folder under the name, except one that Windows gave the old time because it came so soon after.
    private static bool AsListed(ItemStamp now, SelectedItem listed) =>
        now.IsFolder == ((listed.Attributes & FileAttributes.Directory) != 0)
        && (now.ReparseTag != 0) == ((listed.Attributes & FileAttributes.ReparsePoint) != 0)
        && (now.IsFolder
            ? (listed.Created == 0 || now.Created == listed.Created) && (now.Id.IsKnown || now.Modified == listed.Modified)
            : now.Size == listed.Size && now.Modified == listed.Modified);

    // A plain probe can describe a newer file for comparison. A command must still match the listing
    // at confirmation and again on the actual handle, including creation time when the listing has it.
    private static Reason CreationMismatch(ItemStamp now, SelectedItem listed) =>
        listed.Created == 0 || now.Created == listed.Created ? Reason.None
            : now.Created <= ItemStamp.Ticks(0) ? Reason.NoValidTime : Reason.SourceChanged;

    // Without a complete identity the size and both times decide, for folders too.
    internal static bool Unchanged(ItemStamp now, ItemStamp before) =>
        now.Id.Equals(before.Id) && now.IsFolder == before.IsFolder && now.ReparseTag == before.ReparseTag
        && (now.IsFolder && now.Id.IsKnown || now.Size == before.Size && now.Modified == before.Modified)
        && now.Created == before.Created && (now.Id.IsKnown || now.Changed == before.Changed);

    private static Use ToChange(SelectedItem listed) =>
        (listed.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory
            ? Use.ChangeFolder : Use.ChangeFile;

    /// <summary>
    /// Opens a chosen item and refuses it when it is not what the user saw: not as listed, or not as it was when the
    /// run was planned.
    /// </summary>
    private (IHeld Item, ItemStamp Stamp) Chosen(Folder folder, SelectedItem listed, Use use, ItemStamp? planned = null,
        ITransferTransaction? transfer = null)
    {
        if (listed.HasCaseTwin) throw Refuse(Reason.CaseTwin);
        var error = transfer is null ? _files.Open(folder.Held, listed.Name, use, out var item)
            : transfer.OpenSource(folder.Held, listed.Name, out item);
        if (!error.Ok) throw Fail(error, listed.Name, folder.OnServer);
        try
        {
            var stamp = Read(item!, listed.Name, folder.OnServer);
            if (planned is not null && CreationMismatch(stamp, listed) is var changed and not Reason.None) throw Refuse(changed);
            if (!AsListed(stamp, listed) || planned is not null && !Unchanged(stamp, planned)) throw Refuse(Reason.SourceChanged);
            if (!stamp.IsOrdinary && !stamp.IsLink) throw Refuse(Reason.UnsupportedLink);
            return (item!, stamp);
        }
        catch
        {
            item!.Dispose();
            throw;
        }
    }

    /// <summary>What has the name in a folder, or null when it is free.</summary>
    private ItemStamp? Taken(Folder folder, string name) => Taken(folder, name, false, out _);

    private ItemStamp? Taken(Folder folder, string name, bool askName, out string? actual, Reason? requireName = null)
    {
        actual = null;
        var error = _files.Open(folder.Held, name, Use.Look, out var item);
        if (error.Kind == FsKind.NotFound) return null;
        // Somebody has it open and shares nothing: it is there.
        if (error.Kind == FsKind.InUse) return NoStamp;
        if (!error.Ok) throw Fail(error, name, folder.OnServer, Reason.TargetChanged);
        using (item)
        {
            var stamp = Read(item!, name, folder.OnServer, Reason.TargetChanged);
            if (!askName) return stamp;
            var found = _files.FinalPath(item!, out var path);
            if (!found.Ok && requireName is { } missing) throw Fail(found, name, folder.OnServer, missing);
            if (found.Ok && path.LastIndexOf('\\') is var split and >= 0)
            {
                var leaf = path[(split + 1)..];
                if (SafeNames.IsOneName(leaf) && OnlyCase(ChildPath(folder, leaf), path)) actual = leaf;
            }
            return stamp;
        }
    }

    private JournalRecord Record(Guid operation, int number, Folder source, Folder target, string sourceName,
        string targetName, ItemStamp stamp) =>
        new(operation, number, JournalStep.Intended, default, source.Ref, target.Ref, sourceName, targetName, null, stamp,
            null, null, false, ReferenceEquals(source, target)
            || source.Ref.Id.Volume != 0 && source.Ref.Id.Volume == target.Ref.Id.Volume);

    /// <summary>Writes the step. When that fails nothing more is done.</summary>
    private bool TryLog(Step at, JournalRecord record, JournalStep step)
    {
        // Whether or not an end can be written, it is written only once.
        if (step is JournalStep.Committed or JournalStep.Finished or JournalStep.Failed or JournalStep.Retained or JournalStep.SourceKept) at.Unfinished = null;
        try
        {
            if (at.Attempt == Guid.Empty) at.Attempt = Guid.NewGuid();
            _journal.Write(record with { Step = step, Utc = DateTime.UtcNow, Attempt = at.Attempt });
            if (step is JournalStep.Intended or JournalStep.Retaining) at.Unfinished = record;
            return true;
        }
        catch (Exception e)
        {
            at.NotRecorded = true;
            _reports?.Report(DiagnosticStage.Journal, e);
            return false;
        }
    }

    private void Log(Step at, JournalRecord record, JournalStep step)
    {
        if (!TryLog(at, record, step)) throw new Halt(Outcome.Failed, Reason.JournalFailed);
    }

    /// <summary>
    /// Whether a change that was answered with this error may have been made all the same. On this computer only a lost
    /// connection leaves that open. A server can answer anything after it has done its work, so there only a clear
    /// refusal means that nothing was done.
    /// </summary>
    private static bool MayHaveHappened(FsError error, bool onServer) =>
        error.Kind == FsKind.ConnectionLost
        || onServer && error.Kind is not (FsKind.NameTaken or FsKind.InUse or FsKind.AccessDenied or FsKind.NameInvalid
            or FsKind.OtherVolume or FsKind.NotEmpty or FsKind.DiskFull);

    /// <summary>
    /// The rename that changes the disk, without replacing: within the folder, or into it when <paramref name="move"/>.
    /// When it may have happened although an error came back, the name is looked at once, and only the file itself
    /// under it makes it done. Else nothing is claimed.
    /// </summary>
    private void Commit(Step at, JournalRecord record, IHeld item, Folder into, bool move, string name, FileIdentity ours)
    {
        at.Changing = true;
        var error = _files.Rename(item, move ? into.Held : null, name);
        if (error.Ok) return;
        // A request that was sent again can find the name taken by what it did itself the first time.
        var repeated = error.Kind == FsKind.NameTaken && into.OnServer;
        if (!repeated && !MayHaveHappened(error, into.OnServer)) throw Fail(error, name, into.OnServer);
        // A lost reply to a retention must leave both candidate names visible, without automatic recovery.
        if (record.RetainsFolder) throw new Halt(Outcome.Unknown, Why(error, name, into.OnServer), error.Code);
        // Either spelling can find the same file after a case-only rename. Another hard link can also look like success.
        var telling = move || !OnlyCase(record.TempName ?? record.SourceName, record.TargetName);
        var there = telling ? LookedAt(into, name) : null;
        if (there is { Links: 1 } && there.Id.IsSameAs(ours)) return;
        if (repeated && there is not null && !there.Id.MayBeSameAs(ours)) throw Fail(error, name, into.OnServer);
        throw new Halt(Outcome.Unknown, Why(error, name, into.OnServer), error.Code);
    }

    private ItemStamp? LookedAt(Folder folder, string name)
    {
        try { return Taken(folder, name); }
        catch (Halt) { return null; }
    }

    /// <summary>After the change: it is done whatever the journal says, and can be undone when the file has a number.</summary>
    private ItemResult Done(Step at, int number, JournalRecord record, OperationKind kind, IHeld item,
        Reason doubt = Reason.None, ItemStamp? after = null)
    {
        // The change is made, so nothing here may turn the item into anything but done.
        try { if (after is null && _files.Stamp(item, out var stamp).Ok) after = stamp; }
        catch (Exception) { }
        var written = record with { Result = after };
        var recorded = TryLog(at, written, JournalStep.Committed) && TryLog(at, written, JournalStep.Finished);
        var reason = doubt != Reason.None ? doubt : recorded ? Reason.None : Reason.JournalFailed;
        var undo = kind != OperationKind.Copy && after is { Id.IsKnown: true }
            && record.SourceFolder.Id.IsKnown && record.TargetFolder.Id.IsKnown
            && (kind != OperationKind.CreateFolder || after.IsFolder && after.IsOrdinary && HasFolderTimes(after))
            ? new UndoRecord(kind, record.SourceFolder, record.TargetFolder, record.SourceName, record.TargetName, after)
            {
                Issued = new(kind, record, after)
            }
            : null;
        return new ItemResult(number, Outcome.Done, reason, 0, undo);
    }
}

using System.Collections.Immutable;
using System.Runtime.CompilerServices;

namespace FastFiles.Core.Operations;

/// <summary>
/// One window, on its UI thread. Ctrl+Z selects from the last batch only. Returning a retained
/// folder is a separate, explicit choice. This list never touches files or reconstructs a record.
/// </summary>
public sealed class UndoHistory
{
    public const int BatchLimit = 256, RetentionLimit = 32;

    public sealed class Row
    {
        internal Row(Guid operation, int number, OperationKind kind, string source, string target,
            UndoRecord? record, FolderRetention? retention = null)
        {
            Operation = operation;
            Number = number;
            Kind = kind;
            SourceName = source;
            TargetName = target;
            Record = record;
            _retention = retention;
            SourceFolder = record?.SourceFolder.FinalPath;
            TargetFolder = record?.TargetFolder.FinalPath;
            IsFolder = record?.Result.IsFolder ?? kind == OperationKind.CreateFolder;
        }

        public Guid Operation { get; }
        public int Number { get; }
        public OperationKind Kind { get; }
        public string SourceName { get; }
        public string TargetName { get; }
        public string? SourceFolder { get; internal init; }
        public string? TargetFolder { get; internal init; }
        public bool IsFolder { get; internal init; }
        private FolderRetention? _retention;
        /// <summary>The two names remain useful for inspection even when neither can be confirmed.</summary>
        public string? LastRetainedPath => _retention?.ProposedPath;
        public Outcome? RestoreOutcome { get; private set; }
        public int RestoreWindowsError { get; private set; }
        public FolderRetention? Retention => _retention is { Restore: { Issued: { } issued } ticket } kept
            && !issued.AvailableFor(ticket, Operation, Number) ? kept with { Restore = null } : _retention;
        internal UndoRecord? Record { get; private set; }
        internal void Retire() => Record = null;

        internal void EndAttempt(Outcome outcome, int error)
        {
            Retire();
            RestoreOutcome = outcome;
            RestoreWindowsError = error;
            // Location is null without a live ticket. Never imply that the folder is still there.
            if (_retention is not null) _retention = _retention with { Restore = null };
        }

        // A preview never takes the engine's attempt or claims that the disk still matches.
        public bool Available => Record is { Issued: { } issued } ticket && issued.AvailableFor(ticket, Operation, Number);
    }

    public sealed class Attempt
    {
        internal Attempt(Row row, UndoRecord record) => (Row, Record) = (row, record);
        public Row Row { get; }
        public UndoRecord Record { get; }
    }

    private OperationPlan? _running;
    private Attempt? _pending;
    // Reject a replay while the caller holds the old plan. Never retain a plan or its selection here.
    private readonly ConditionalWeakTable<OperationPlan, object> _seen = new();
    public bool Busy => _running is not null || _pending is not null;
    public int CompletedCount { get; private set; }
    public bool TooLarge => CompletedCount > BatchLimit;
    public int DroppedRetentions { get; private set; }
    public ImmutableArray<Row> Batch { get; private set; } = [];
    public ImmutableArray<Row> Retained { get; private set; } = [];
    public Row? Next => Busy ? null : Batch.LastOrDefault(row => row.Available);

    /// <summary>Register the actual plan immediately before execution. Pair every Begin with Finish.</summary>
    public bool Begin(OperationPlan plan)
    {
        if (Busy || !plan.IsOriginal || plan.Request.Items?.RestoreName is not null || _seen.TryGetValue(plan, out _))
            return false;
        _seen.Add(plan, new object());
        _running = plan;
        return true;
    }

    /// <summary>
    /// Supply null for a lost result. A late callback cannot finish another run.
    /// Keep all successes together, including those without undo, or omit the entire oversized batch.
    /// </summary>
    public bool Finish(OperationPlan plan, OperationResult? result)
    {
        if (_running is null || !ReferenceEquals(_running, plan)) return false;
        _running = null;
        if (result is null || result.Id != plan.Id || result.SubmittedUndo is not null
            || result.Items.Count != plan.Items.Count) return Discard();

        var completed = 0;
        var changed = false;
        for (var i = 0; i < result.Items.Count; i++)
        {
            var item = result.Items[i];
            if (plan.Items[i].Number != i || item.Number != i || !Enum.IsDefined(item.Outcome)
                || item.Outcome == Outcome.Done && item.Reason is not (Reason.None or Reason.JournalFailed)
                    && !(plan.Request.Kind == OperationKind.Copy && item.Reason == Reason.CopiedWhileOpen)) return Discard();
            if (item.Outcome == Outcome.Done) completed++;
            if (item.Outcome is Outcome.Unknown or Outcome.CopiedSourceKept
                || item.Retention is not null || item.TempLeft is not null) changed = true;
        }
        if (completed == 0 && !changed) return true;
        ReplaceBatch(completed);
        if (plan.Request.Kind == OperationKind.CreateFolder && result.Items is [{ Retention: { } kept } creation])
            RememberFolder(result.Id, kept, plan.TargetFolder, plan.Items[0].RelativePath,
                confirmed: creation.Outcome is Outcome.Failed or Outcome.Refused);
        if (completed == 0 || TooLarge) return true;

        var rows = ImmutableArray.CreateBuilder<Row>(completed);
        foreach (var item in result.Items)
        {
            if (item.Outcome != Outcome.Done) continue;
            var entry = plan.Items[item.Number];
            var kind = plan.Request.Kind;
            var source = entry.RelativePath;
            var target = item.AlternateName ?? (kind is OperationKind.CreateFolder or OperationKind.Rename
                ? plan.Request.NewName : entry.Conflict?.ExistingName) ?? source;
            var record = item.Undo;
            if (kind is not (OperationKind.Move or OperationKind.Rename or OperationKind.CreateFolder)
                || entry.Refused != Reason.None || entry.Conflict is not null && item.AlternateName is null
                || record is not { Issued.RestoresFolder: false } || record.Kind != kind
                || record.SourceName != source || record.TargetName != target
                || !record.Issued.AvailableFor(record, plan.Id, item.Number)) record = null;
            rows.Add(new(plan.Id, item.Number, kind, source, target, record)
            {
                SourceFolder = record?.SourceFolder.FinalPath ?? plan.SourceFolder?.FinalPath ?? plan.Request.Items?.Folder,
                TargetFolder = record?.TargetFolder.FinalPath ?? plan.TargetFolder?.FinalPath ?? plan.Request.TargetFolder,
                IsFolder = kind == OperationKind.CreateFolder || entry.Source.IsFolder,
            });
        }
        Batch = rows.MoveToImmutable();
        return true;

        bool Discard()
        {
            ReplaceBatch(0);
            return false;
        }
    }

    /// <summary>
    /// For a run that registers nothing here but changes files: Ctrl+Z would otherwise take back what was done before it.
    /// Retained folders stay, each is a choice of its own.
    /// </summary>
    public void Retire()
    {
        if (Busy) throw new InvalidOperationException();
        ReplaceBatch(0);
    }

    private void ReplaceBatch(int count)
    {
        foreach (var row in Batch) row.Retire();
        Batch = [];
        CompletedCount = count;
    }

    /// <summary>Only a current row can be submitted. The caller runs Undo and reports this exact attempt.</summary>
    public Attempt? Take(Row? row)
    {
        if (Busy || row is null || row.Record is not { } record || !row.Available
            || !(row.Retention is null ? Batch : Retained).Contains(row)) return null;
        return _pending = new Attempt(row, record);
    }

    /// <summary>Never retry automatically. A lost reply retires the ticket but preserves both possible names.</summary>
    public bool Finish(Attempt attempt, OperationResult? result)
    {
        if (_pending is null || !ReferenceEquals(_pending, attempt)) return false;
        _pending = null;
        var row = attempt.Row;
        if (result is null || !result.IsUndoOf(attempt.Record) || result.Items is not [{ Number: 0 } item])
        {
            row.EndAttempt(Outcome.Unknown, 0);
            return false;
        }
        var done = item is { Outcome: Outcome.Done, Reason: Reason.None or Reason.JournalFailed, WindowsError: 0,
            Undo: null, TempLeft: null, AlternateName: null } && !row.Available;
        if (row.Kind == OperationKind.CreateFolder && item.Retention is { } kept)
            done = RememberFolder(result.Id, kept, attempt.Record.TargetFolder, row.TargetName, done, attempt.Record.Result.Id);
        else if (row.Kind == OperationKind.CreateFolder || item.Retention is not null) done = false;

        // The engine can consume a one-shot record even on cancellation. Check its state as well as
        // the outcome. A denied, uncertain or unsuccessful change is never guessed to be reversible.
        var retry = item.Outcome == Outcome.Cancelled && item.Reason == Reason.Cancelled
            || item.Outcome is Outcome.Refused or Outcome.Failed
                && item.Reason is Reason.InUse or Reason.JournalFailed or Reason.NameTaken;
        if (retry && row.Available) return true;
        var outcome = done ? Outcome.Done : item switch
        {
            { Outcome: Outcome.Refused or Outcome.Failed, Reason: not Reason.ConnectionLost } => item.Outcome,
            { Outcome: Outcome.CopiedSourceKept or Outcome.Cancelled } => item.Outcome,
            _ => Outcome.Unknown,
        };
        row.EndAttempt(outcome, item.WindowsError);
        if (outcome == Outcome.Done && row.Retention is not null) Retained = Retained.Remove(row);
        return true;
    }

    // Only a confirmed retention from the very operation which moved the folder aside can offer restore.
    // A missing receipt may still describe one or two possible locations. Keep those for inspection only.
    private bool RememberFolder(Guid operation, FolderRetention kept, FolderRef? parent, string original,
        bool confirmed, FileIdentity? expected = null)
    {
        if (parent is null || operation == Guid.Empty || kept.OriginalPath != Join(parent, original)) return false;
        var name = FolderRetention.NameFor(operation);
        if (kept.ProposedPath is { } proposed && proposed != Join(parent, name)) return false;
        var restore = kept.Restore;
        if (restore is not null && (restore.Issued is not { RestoresFolder: true } issued
            || !issued.AvailableFor(restore, operation, 0)
            || restore.SourceFolder != parent || restore.SourceFolder.Id.OnServer != parent.Id.OnServer
            || restore.TargetFolder != parent || restore.TargetFolder.Id.OnServer != parent.Id.OnServer
            || restore.SourceName != original || restore.TargetName != name
            || expected is { } id && !restore.Result.Id.IsSameAs(id)
            || kept.Location != Join(parent, name))) return false;
        if (!confirmed && restore is not null)
        {
            restore = null;
            kept = kept with { Restore = null };
        }
        if (Retained.Length == RetentionLimit)
        {
            DroppedRetentions++;
            var index = Retained.Length - 1;
            while (index >= 0 && Retained[index].Available) index--;
            if (index < 0 && restore is null) return false;
            if (index < 0) index = Retained.Length - 1;
            Retained[index].Retire();
            Retained = Retained.RemoveAt(index);
        }
        Retained = Retained.Insert(0, new(operation, 0, OperationKind.Rename, original, name, restore, kept) { IsFolder = true });
        return restore is not null;

        static string Join(FolderRef folder, string name) => folder.FinalPath.TrimEnd('\\') + '\\' + name;
    }
}

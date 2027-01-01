using System.Collections.Frozen;

namespace FastFiles.Core.Operations;

// Folder synchronisation, the part that writes. It has no way of its own to change a file: every step is a plan of the
// engine, checked against what the user saw and then run by Execute.
public sealed partial class FileOperations
{
    private const int SyncBatch = 256;

    /// <summary>
    /// Runs the chosen rows of a scan, once. This engine runs them; <paramref name="checking"/> only prepares, so it
    /// can have a journal that takes nothing.
    /// </summary>
    public SyncResult RunSync(SyncScan scan, IReadOnlyList<int> rows, FileOperations checking,
        IProgress<OperationProgress>? progress, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(checking);
        if (scan.State is not (SyncState.Complete or SyncState.Limited)) throw new InvalidOperationException();
        var chosen = rows.ToArray();
        var picked = new HashSet<int>();
        if (chosen.Length == 0 || chosen.Any(row => (uint)row >= (uint)scan.Rows.Length || !picked.Add(row)
            || !scan.Rows[row].CanRun)) throw new ArgumentException(null, nameof(rows));
        if (chosen.Any(row => scan.FolderRowOf(row) is { } folder && !picked.Contains(folder)))
            throw new ArgumentException(null, nameof(rows));
        if (!scan.Claim()) throw new InvalidOperationException();
        return new SyncRunner(this, checking, scan, chosen, progress, stop).Run();
    }

    /// <summary>
    /// What one answer of the engine counts as, and whether anything more is started. The first line that fits decides.
    /// </summary>
    internal static (SyncOutcome Outcome, bool Stop) Judge(ItemResult result, bool workerRestoreFailed)
    {
        var told = result.Outcome switch
        {
            Outcome.Done => result.Reason == Reason.CopiedWhileOpen ? SyncOutcome.DoneWhileOpen : SyncOutcome.Done,
            Outcome.Skipped or Outcome.Refused or Outcome.Failed or Outcome.Cancelled => SyncOutcome.NotDone,
            _ => SyncOutcome.Unknown,
        };
        if (result.NotRecorded || result.Reason == Reason.JournalFailed) return (told, true);
        if (result.SourceChangedAfterCopy) return (told, true);
        if (result.Reason == Reason.PriorSourceChanged) return (SyncOutcome.NotStarted, true);
        if (result.Retention is not null || !string.IsNullOrEmpty(result.TempLeft)) return (told, true);
        if (result.Outcome is Outcome.Unknown or Outcome.CopiedSourceKept) return (SyncOutcome.Unknown, true);
        if (result.Reason is Reason.ConnectionLost or Reason.DiskFull or Reason.NotConfirmed || workerRestoreFailed)
            return (told, true);
        // An outcome that has no name here is not known either.
        return (told, result.Outcome == Outcome.Cancelled || told == SyncOutcome.Unknown);
    }

    /// <summary>
    /// The only answers that a run gives by itself, and only for the files that were chosen to be replaced. The kinds
    /// are in the order of the items of the plan.
    /// </summary>
    internal static Dictionary<int, ConflictChoice> Overwrites(OperationPlan plan, IReadOnlyList<SyncKind> kinds)
    {
        var choices = new Dictionary<int, ConflictChoice>();
        for (var i = 0; i < kinds.Count; i++)
            if (kinds[i] == SyncKind.Replace) choices.Add(plan.Items[i].Number, ConflictChoice.Overwrite);
        return choices;
    }

    /// <summary>Counts of one operation, told as counts of the whole run.</summary>
    private sealed class SyncReports(IProgress<OperationProgress> to, long bytes, long files, int items)
        : IProgress<OperationProgress>
    {
        private volatile bool _closed;
        private long _done;
        /// <summary>The bytes of the whole run as far as they were reported.</summary>
        public long Bytes => bytes + _done;

        public void Report(OperationProgress value)
        {
            if (_closed) return;
            _done = Math.Max(_done, value.Bytes);
            // The report after an item has ended is the only one with this phase, and counts that item.
            to.Report(value with
            {
                Bytes = bytes + value.Bytes, Files = files + value.Files,
                Number = items + value.Number + (value.Phase == OperationPhase.Working ? 1 : 0),
            });
        }

        public void Close() => _closed = true;
    }

    private sealed class SyncRunner(FileOperations engine, FileOperations checking, SyncScan scan, int[] chosen,
        IProgress<OperationProgress>? progress, CancellationToken stop)
    {
        private readonly SyncItem?[] _items = new SyncItem?[chosen.Length];
        // The folders as the scan saw them; those that this run makes are added as the engine names them.
        private readonly FolderRef?[] _left = [.. scan.Folders.Select(f => f.Left)];
        private readonly FolderRef?[] _right = [.. scan.Folders.Select(f => f.Right)];
        // Why a folder that was to be made is not there, for what is below it.
        private readonly Reason[] _unmade = new Reason[scan.Folders.Count];
        private bool _stopped, _cancelled;
        private Reason _why;
        private long _bytes, _files;
        private int _settled;

        public SyncResult Run()
        {
            var made = new Dictionary<int, int>();
            for (var i = 0; i < scan.Folders.Count; i++)
                if (scan.Folders[i].CreateRow is { } row) made.Add(row, i);

            // A folder has a larger number than the one it is in, so it is made before anything goes into it.
            foreach (var folder in Enumerable.Range(0, chosen.Length).GroupBy(n => scan.Rows[chosen[n]].Folder)
                .OrderBy(group => group.Key))
            {
                foreach (var n in folder.Where(n => scan.Rows[chosen[n]].Kind == SyncKind.CreateFolder).OrderBy(n => chosen[n]))
                {
                    var child = made[chosen[n]];
                    if (Ready()) Make(folder.Key, n, child);
                    // A taken name is the folder's own; what is below it only finds its target not as it was seen.
                    if (_items[n] is { } told)
                        _unmade[child] = told.Reason == Reason.NameTaken ? Reason.TargetChanged : told.Reason;
                }
                foreach (var toRight in new[] { true, false })
                    foreach (var batch in folder.Where(n => scan.Rows[chosen[n]] is var row && row.ToRight == toRight
                        && row.Kind != SyncKind.CreateFolder).OrderBy(n => chosen[n]).Chunk(SyncBatch))
                        if (Ready()) Copy(folder.Key, toRight, batch);
            }

            for (var n = 0; n < chosen.Length; n++)
                _items[n] ??= new(chosen[n], SyncOutcome.NotStarted, _cancelled ? Reason.Cancelled : Reason.None, 0, null, false);
            return new(_items!, _stopped, _cancelled, _why) { ScanComplete = scan.State == SyncState.Complete };
        }

        private void Halted(Reason why)
        {
            if (_stopped) return;
            (_stopped, _why) = (true, why);
            _cancelled = why == Reason.Cancelled;
        }

        // Before each operation. A disk that was taken away ends the run here and not item after item.
        private bool Ready()
        {
            if (_stopped) return false;
            if (stop.IsCancellationRequested)
            {
                Halted(Reason.Cancelled);
                return false;
            }
            var forward = scan.Direction != SyncDirection.RightToLeft;
            var why = StillAt(scan.LeftRoot, _left[0]!, forward ? Reason.SourceChanged : Reason.TargetChanged);
            if (why == Reason.None) why = StillAt(scan.RightRoot, _right[0]!, forward ? Reason.TargetChanged : Reason.SourceChanged);
            if (why == Reason.None) return true;
            Halted(why);
            return false;
        }

        /// <summary>None when the path still leads to that folder; it is held for the look only.</summary>
        private Reason StillAt(string path, FolderRef expected, Reason gone)
        {
            try
            {
                using var held = checking.Hold(path, null, gone);
                return IsThatFolder(held.Ref, expected) ? Reason.None : gone;
            }
            catch (Halt halt) { return halt.Reason; }
            catch (Exception e)
            {
                engine._reports?.Report(DiagnosticStage.Planning, e);
                return Reason.SystemError;
            }
        }

        private void Settle(int n, SyncOutcome outcome, Reason why, int code = 0, string? left = null, bool changed = false,
            bool notRecorded = false)
        {
            _items[n] = new(chosen[n], outcome, why, code, left, changed)
            {
                NotRecorded = notRecorded || why == Reason.JournalFailed,
            };
            _settled++;
        }

        // The reason of a folder that is not there, as far as one is known.
        private Reason Missing(int folder) => _unmade[folder] is var why and not Reason.None ? why : Reason.TargetChanged;

        private void NotDone(IEnumerable<int> batch, Reason why)
        {
            foreach (var n in batch) Settle(n, SyncOutcome.NotDone, why);
        }

        private string PathOf(bool left, int folder)
        {
            var root = left ? scan.LeftRoot : scan.RightRoot;
            return folder == 0 ? root : PathBelow(root, scan.FolderPath(folder));
        }

        // Nothing was changed by an operation that did not get as far as being run.
        private void NotPrepared(IReadOnlyList<int> batch, Exception error)
        {
            if (error is OperationCanceledException && stop.IsCancellationRequested)
            {
                Halted(Reason.Cancelled);
                return;
            }
            engine._reports?.Report(DiagnosticStage.Planning, error);
            foreach (var n in batch.Where(n => _items[n] is null)) Settle(n, SyncOutcome.NotDone, Reason.SystemError, error.HResult);
            Halted(Reason.SystemError);
        }

        private OperationResult? Execute(OperationPlan plan, Answers answers, IReadOnlyList<int> batch)
        {
            var reports = progress is null ? null : new SyncReports(progress, _bytes, _files, _settled);
            try
            {
                var result = engine.Execute(plan, answers, reports, stop);
                if (result.Items.Count == batch.Count && result.Items.Select((item, i) => item.Number == i).All(x => x))
                    return result;
                engine._reports?.Report(DiagnosticStage.Copying);
            }
            catch (Exception e)
            {
                if (!(e is OperationCanceledException && stop.IsCancellationRequested))
                    engine._reports?.Report(DiagnosticStage.Copying, e);
            }
            finally
            {
                reports?.Close();
                if (reports is not null) _bytes = reports.Bytes;
            }
            foreach (var n in batch) Settle(n, SyncOutcome.Unknown, Reason.SystemError);
            Halted(Reason.SystemError);
            return null;
        }

        private void Take(int n, ItemResult item, bool workerRestoreFailed, string targetPath, bool confirmed = true)
        {
            var (outcome, halt) = Judge(item, workerRestoreFailed);
            var reason = item.Reason;
            // Whether anything more is started stays as the table says; only the item is not told as complete.
            if (!confirmed && outcome is SyncOutcome.Done or SyncOutcome.DoneWhileOpen)
            {
                outcome = SyncOutcome.Unknown;
                if (reason == Reason.None) reason = Reason.TargetChanged;
            }
            var left = item.TempLeft is { Length: > 0 } temp
                ? temp.Contains('\\') ? temp : PathBelow(targetPath, temp)
                : item.Retention is { } kept ? kept.ProposedPath ?? kept.OriginalPath : null;
            Settle(n, outcome, reason, item.WindowsError, left, item.SourceChangedAfterCopy, item.NotRecorded);
            if (!halt) return;
            var why = item.NotRecorded ? Reason.JournalFailed
                : item.SourceChangedAfterCopy ? Reason.SourceChanged
                : item.Reason != Reason.None ? item.Reason : Reason.SystemError;
            Halted(item.Outcome == Outcome.Cancelled ? Reason.Cancelled : why);
        }

        private void Make(int folder, int n, int child)
        {
            var row = scan.Rows[chosen[n]];
            var refs = row.ToRight ? _right : _left;
            if (refs[folder] is not { } parent)
            {
                Settle(n, SyncOutcome.NotDone, Missing(folder));
                return;
            }
            // A folder is made only while the one that it is made after is still the one that was seen.
            var seen = (row.ToRight ? _left : _right)[child];
            var gone = seen is null ? Reason.SourceChanged
                : StillAt(PathOf(row.ToRight, child), seen, Reason.SourceChanged);
            if (gone != Reason.None)
            {
                if (stop.IsCancellationRequested) Halted(Reason.Cancelled);
                else
                {
                    Settle(n, SyncOutcome.NotDone, gone);
                    if (gone is Reason.ConnectionLost or Reason.SystemError) Halted(gone);
                }
                return;
            }
            var path = PathOf(!row.ToRight, folder);
            OperationPlan plan;
            Answers answers;
            try
            {
                plan = checking.PrepareInteractive(new(OperationKind.CreateFolder, null, path, row.Name), stop);
                if (!plan.IsOriginal || plan.Items.Count != 1 || plan.Request.TargetFolder != path)
                {
                    Settle(n, SyncOutcome.NotDone, Reason.TargetChanged);
                    return;
                }
                if (plan.Items[0].Refused is var refused and not Reason.None)
                {
                    Settle(n, SyncOutcome.NotDone, refused);
                    return;
                }
                if (!IsThatFolder(plan.TargetFolder, parent) || plan.Items[0].RelativePath != row.Name)
                {
                    Settle(n, SyncOutcome.NotDone, Reason.TargetChanged);
                    return;
                }
                answers = Answers.ForPlan(plan, FrozenDictionary<int, ConflictChoice>.Empty);
            }
            catch (Exception e)
            {
                NotPrepared([n], e);
                return;
            }
            if (Execute(plan, answers, [n]) is not { } result) return;
            var item = result.Items[0];
            // Only what the engine says it made is used. A folder is never looked up again by its path.
            if (item is { Outcome: Outcome.Done, Undo: { } undo } && IsThatFolder(undo.TargetFolder, parent)
                && undo.TargetName == row.Name && undo.Result is { IsFolder: true, ReparseTag: 0, Id: { IsKnown: true, OnServer: false } }
                && undo.Result.Id.Volume == parent.Id.Volume)
                refs[child] = new FolderRef(Below(parent, row.Name), undo.Result.Id);
            Take(n, item, result.WorkerRestoreFailed, path, confirmed: refs[child] is not null);
        }

        /// <summary>One prepared plan with what of it is not as the user saw it.</summary>
        private sealed record Checked(OperationPlan? Plan, Reason Whole, Reason[] Items);

        private void Copy(int folder, bool toRight, IReadOnlyList<int> batch)
        {
            var sources = toRight ? _left : _right;
            var targets = toRight ? _right : _left;
            if (targets[folder] is not { } target)
            {
                NotDone(batch, Missing(folder));
                return;
            }
            var listing = toRight ? scan.Folders[folder].LeftList : scan.Folders[folder].RightList;
            var sourcePath = PathOf(toRight, folder);
            var targetPath = PathOf(!toRight, folder);
            var source = sources[folder]!;

            Checked plan;
            Answers answers;
            try
            {
                plan = Check(batch);
                if (plan.Whole != Reason.None)
                {
                    NotDone(batch, plan.Whole);
                    return;
                }
                if (plan.Items.Any(reason => reason != Reason.None))
                {
                    var rest = new List<int>();
                    for (var i = 0; i < batch.Count; i++)
                        if (plan.Items[i] == Reason.None) rest.Add(batch[i]);
                        else Settle(batch[i], SyncOutcome.NotDone, plan.Items[i]);
                    batch = rest;
                    if (batch.Count == 0) return;
                    // The engine cannot drop an item from a plan, and would run one that has a warning.
                    plan = Check(batch);
                    if (plan.Whole != Reason.None)
                    {
                        NotDone(batch, plan.Whole);
                        return;
                    }
                    if (plan.Items.Any(reason => reason != Reason.None))
                    {
                        for (var i = 0; i < batch.Count; i++)
                            Settle(batch[i], SyncOutcome.NotDone,
                                plan.Items[i] != Reason.None ? plan.Items[i] : Reason.PriorItemChanged);
                        return;
                    }
                }
                var choices = Overwrites(plan.Plan!, [.. batch.Select(n => scan.Rows[chosen[n]].Kind)]);
                answers = Answers.ForPlan(plan.Plan!, choices, Confirmed.None);
            }
            catch (Exception e)
            {
                NotPrepared(batch, e);
                return;
            }

            if (Execute(plan.Plan!, answers, batch) is not { } result) return;
            for (var i = 0; i < batch.Count; i++)
            {
                Take(batch[i], result.Items[i], result.WorkerRestoreFailed, targetPath);
                if (result.Items[i].Outcome == Outcome.Done) _files++;
            }

            Checked Check(IReadOnlyList<int> asked)
            {
                var none = new Reason[asked.Count];
                if (listing is null) return new(null, Reason.SourceChanged, none);
                if (Selection.From(listing, asked.Select(n => scan.Rows[chosen[n]].SourceIndex), out var why) is not { } selection)
                    return new(null, why, none);
                var prepared = checking.PrepareInteractive(new(OperationKind.Copy, selection, targetPath, null), stop);
                if (!prepared.IsOriginal || prepared.Items.Count != asked.Count || selection.Folder != sourcePath
                    || !ReferenceEquals(prepared.Request.Items, selection) || prepared.Request.TargetFolder != targetPath)
                    return new(null, Reason.SourceChanged, none);
                if (!IsThatFolder(prepared.SourceFolder, source) || !IsThatFolder(prepared.TargetFolder, target))
                {
                    // A folder that could not be held leaves no folder in the plan, and every item says which it was.
                    var held = prepared.Items[0].Refused;
                    var which = held is Reason.SourceChanged or Reason.TargetChanged ? held
                        : IsThatFolder(prepared.SourceFolder, source) ? Reason.TargetChanged : Reason.SourceChanged;
                    return new(null, which, none);
                }
                for (var i = 0; i < asked.Count; i++)
                    none[i] = Mismatch(scan.Rows[chosen[asked[i]]], listing, prepared, i);
                return new(prepared, Reason.None, none);
            }
        }

        private Reason Mismatch(SyncRow row, Listing listing, OperationPlan plan, int number)
        {
            var item = plan.Items[number];
            var entry = listing[row.SourceIndex];
            if (item.Number != number || item.RelativePath != row.Name || entry.Name != row.Name) return Reason.SourceChanged;
            if (item.Refused != Reason.None) return item.Refused;
            if (!PreviewFile.Matches(entry, item.Source, null)) return Reason.SourceChanged;
            foreach (var warning in plan.Warnings)
            {
                if (warning.Number != number) continue;
                // A second name of a new file's source does not matter: the copy is a file of its own.
                if (warning.Kind == WarningKind.HardLinked && row.Kind == SyncKind.Add) continue;
                return warning.Kind switch
                {
                    WarningKind.OpenElsewhere => Reason.InUse,
                    WarningKind.LosesStreams => Reason.CannotKeepStreams,
                    WarningKind.LinkSkipped => Reason.UnsupportedLink,
                    _ => Reason.NotSupported,
                };
            }
            if (row.Kind == SyncKind.Add) return item.Conflict is null ? Reason.None : Reason.NameTaken;
            // Only the state that the user agreed to replace is replaced.
            if (item.Conflict is not { DetailsUnavailable: false } conflict || conflict.ExistingName != row.Name)
                return Reason.TargetChanged;
            if (row.Source is null || !SameTransferStamp(row.Source, item.Source)) return Reason.SourceChanged;
            if (row.Target is null || !SameTransferStamp(row.Target, conflict.Target)) return Reason.TargetChanged;
            if (!conflict.MayOverwrite) return conflict.WhyNot != Reason.None ? conflict.WhyNot : Reason.NotSupported;
            // The newly prepared plan must not turn a same-stamp edit since the scan into consent.
            return !row.TargetDigest.IsDefaultOrEmpty && row.TargetDigest.AsSpan().SequenceEqual(item.ReplacedDigest.AsSpan())
                ? Reason.None : Reason.TargetChanged;
        }
    }
}

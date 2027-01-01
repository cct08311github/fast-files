namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    // How often a delete that is pending is looked at again. It is never asked for a second time.
    private const int DeleteLooks = 20;

    // The end of a move to another volume and of a replacing move. The copy has its final name, is flushed and on the
    // journal, and temp holds it open since it was made. Only the source that was just compared with it is deleted,
    // by the handle that was compared. What another program writes to the source between the last look and the delete
    // is lost, which is accepted.
    private ItemResult RemoveSource(Run run, JournalRecord record, Folder source, Folder target, IHeld item, Temp temp,
        long bytes, Writers writers, bool? keeps, Action? alsoLook = null,
        bool losesRights = false)
    {
        var number = record.Number;
        var placed = temp.Held!;
        var after = record.Result!;
        var selected = run.Plan.Request.Items!;
        CheckNames();
        var start = new OperationProgress(run.Bytes, run.Files, number);
        var (compared, why) = CompareCopy(run, start, item, record.Source, placed, rememberContents: true);
        if (compared is null)
        {
            if (why == Reason.Cancelled) return Keep(Reason.ComparisonCancelled);
            if (why == Reason.UnknownIdentity && (source.OnServer || target.OnServer))
            {
                CheckNames();
                return Keep(why);
            }
            throw Refuse(why);
        }
        using var proof = compared;
        temp.Held = null; // The proof owns the copy now.
        CheckNames();
        if (run.Stop.IsCancellationRequested) return Keep(Reason.ComparisonCancelled);
        if (run.Bytes != start.Bytes + bytes) throw Refuse(Reason.ContentsDiffer);
        if (proof.ComparedDigest.IsDefaultOrEmpty || selected.RestoreName is not null
            && !selected.RestoreDigest.AsSpan().SequenceEqual(proof.ComparedDigest.AsSpan()))
            throw Refuse(Reason.SourceChanged);
        run.Report(run.Bytes, number, OperationPhase.RemovingSource);
        if (run.Stop.IsCancellationRequested) return Keep(Reason.ComparisonCancelled);

        CheckNames();
        alsoLook?.Invoke();
        if (!MayRemoveSourceAfterCopy(writers, proof, item, placed))
        {
            if (run.Stop.IsCancellationRequested) return Keep(Reason.ComparisonCancelled);
            throw Refuse(Reason.VerificationLost);
        }
        if (run.Stop.IsCancellationRequested) return Keep(Reason.ComparisonCancelled);
        var deleted = _files.Delete(item);
        if (!deleted.Ok)
        {
            if (MayHaveHappened(deleted, onServer: true))
                return new(number, Outcome.Unknown, Why(deleted, record.SourceName, source.OnServer), deleted.Code, null);
            CheckNames();
            return Keep(Reason.SourceRemovalUnavailable, deleted.Code);
        }

        // The file goes when the last handle closes, so ours close before the name is looked for.
        proof.Dispose();
        item.Dispose();
        StillThatFolder(source, Reason.SourceChanged);
        for (var looks = 1; ; looks++)
        {
            var there = _files.Presence(source.Held, record.SourceName, out var error);
            if (there == NamePresence.Absent) break;
            if (there == NamePresence.DeletePending && looks < DeleteLooks)
            {
                (Pause ?? Thread.Sleep)(TimeSpan.FromMilliseconds(100));
                continue;
            }
            // Another program still has it open, or what is there now cannot be told.
            return new(number, Outcome.Unknown, there switch
            {
                NamePresence.DeletePending => Reason.InUse,
                NamePresence.Present => Reason.SourceChanged,
                _ => Why(error, record.SourceName, source.OnServer),
            }, error.Code, null);
        }
        StillThatFolder(target);
        var left = Taken(target, record.TargetName);
        if (left is null || !SameCopy(after, left, false, keeps)) throw Refuse(Reason.TargetChanged);
        run.Files++;
        record = record with { Result = left };
        var recorded = TryLog(run.Now, record, JournalStep.SourceRemoved)
            && TryLog(run.Now, record, JournalStep.Finished);
        // Undoing would not bring back a list that was the file's own.
        var undo = recorded && !losesRights && selected.RestoreName is null
            ? VerifiedUndo(record, run.Plan.Items[number], proof.ComparedDigest) : null;
        return new(number, Outcome.Done, Reason.None, 0, undo);

        void CheckNames()
        {
            StillThatFolder(source, Reason.SourceChanged);
            StillThatFolder(target);
            if (!SameTransferStamp(after, Taken(target, record.TargetName))) throw Refuse(Reason.TargetChanged);
            if (!SameTransferStamp(record.Source, Taken(source, record.SourceName))) throw Refuse(Reason.SourceChanged);
        }

        ItemResult Keep(Reason reason, int code = 0)
        {
            TryLog(run.Now, record with { ContentsVerified = reason == Reason.SourceRemovalUnavailable },
                JournalStep.SourceKept);
            return new(number, Outcome.CopiedSourceKept, reason, code, null);
        }
    }
}

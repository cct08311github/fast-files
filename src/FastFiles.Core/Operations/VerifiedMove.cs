namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private ITransferTransaction BeginTransfer(Run run, bool moving)
    {
        if (!moving || run.Plan.Request.Kind != OperationKind.Move || !run.Answers.Bound)
            throw Refuse(Reason.NotConfirmed);
        return StartTransfer();
    }

    private ITransferTransaction StartTransfer()
    {
        var status = _files.BeginTransfer(out var transfer);
        if (!status.Ok || transfer is null)
        {
            transfer?.Dispose();
            throw new Halt(Outcome.Refused, Reason.NotSupported, status.Code);
        }
        return transfer;
    }

    // The complete copy has already been flushed and named outside the transaction. Its record is
    // durable. The only change in the transaction is a deletion through the compared source handle.
    private ItemResult FinishTransfer(Run run, ITransferTransaction transfer, JournalRecord record,
        Folder source, Folder target, IHeld item, IHeld copy, ReplaceProof.RemovalProof proof)
    {
        var number = record.Number;
        var selected = run.Plan.Request.Items!;
        if (proof.ComparedDigest.IsDefaultOrEmpty || selected.RestoreName is not null
            && !selected.RestoreDigest.AsSpan().SequenceEqual(proof.ComparedDigest.AsSpan()))
            throw Refuse(Reason.SourceChanged);
        run.Report(run.Bytes, number, OperationPhase.RemovingSource);
        var cancelled = run.Stop.IsCancellationRequested;
        FsError marked = default;
        if (!cancelled)
        {
            StillThatFolder(source, Reason.SourceChanged);
            StillThatFolder(target);
            if (!SameTransferStamp(record.Source, Taken(source, record.SourceName))) throw Refuse(Reason.SourceChanged);
            if (!SameTransferStamp(record.Result!, Taken(target, record.TargetName))) throw Refuse(Reason.TargetChanged);
            cancelled = run.Stop.IsCancellationRequested;
            if (!cancelled) marked = transfer.MarkRemoval(item, copy, proof);
        }
        // The proof owns the copy and the content handles. Closing these is mandatory even on cancellation.
        proof.Dispose();
        item.Dispose();

        if (cancelled || run.Stop.IsCancellationRequested || !marked.Ok)
            return AbortTransfer(run, transfer, record, source, target, marked);

        // No retry on any failure. The caller reports Unknown and leaves the last durable record pending.
        var committed = transfer.Commit();
        if (!committed.Ok) throw Fail(committed, record.SourceName, false);
        StillThatFolder(target);
        if (!SameTransferStamp(record.Result!, Taken(target, record.TargetName))) throw Refuse(Reason.TargetChanged);
        StillThatFolder(source, Reason.SourceChanged);
        var absence = transfer.VerifyAbsent();
        if (!absence.Ok) throw Fail(absence, record.SourceName, false);
        run.Files++;
        var recorded = TryLog(run.Now, record, JournalStep.SourceRemoved)
            && TryLog(run.Now, record, JournalStep.Finished);
        var undo = recorded && selected.RestoreName is null
            ? VerifiedUndo(record, run.Plan.Items[number], proof.ComparedDigest) : null;
        return new(number, Outcome.Done, Reason.None, 0, undo);
    }

    // Call after closing all file handles, including the named streams held by the proof.
    private ItemResult AbortTransfer(Run run, ITransferTransaction transfer, JournalRecord record,
        Folder source, Folder target, FsError error)
    {
        var aborted = transfer.Rollback();
        if (!aborted.Ok) throw Fail(aborted, record.SourceName, false);
        StillThatFolder(target);
        if (!SameTransferStamp(record.Result!, Taken(target, record.TargetName))) throw Refuse(Reason.TargetChanged);
        StillThatFolder(source, Reason.SourceChanged);
        if (!SameTransferStamp(record.Source, Taken(source, record.SourceName))) throw Refuse(Reason.SourceChanged);
        if (error.Kind == FsKind.ProofLost && !run.Stop.IsCancellationRequested)
            throw new Halt(Outcome.Unknown, Reason.VerificationLost, error.Code);
        var why = run.Stop.IsCancellationRequested ? Reason.ComparisonCancelled : Reason.SourceRemovalUnavailable;
        // The transaction did not complete, so the record still calls for inspection.
        TryLog(run.Now, record, JournalStep.SourceKept);
        return new(record.Number, Outcome.CopiedSourceKept, why, error.Code, null);
    }
}

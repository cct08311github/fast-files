namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private static bool Replacing(Run run, PlannedItem item) =>
        run.Answers.Bound && run.Answers.For(item.Number) == ConflictChoice.Overwrite
        && item.Conflict is { MayOverwrite: true, WhyNot: Reason.None, ExistingName: not null, DetailsUnavailable: false };

    // Only an issued interactive plan can reserve a replacement. The temporary file is prepared
    // independently. On any uncertain result, leave it and the last durable record for inspection.
    private ItemResult Replace(Run run, PlannedItem planned)
    {
        var plan = run.Plan;
        var request = plan.Request;
        var moving = request.Kind == OperationKind.Move;
        var listed = Listed(request, planned);
        var name = listed.Name;
        var conflict = planned.Conflict!;
        var destination = conflict.ExistingName!;
        var number = planned.Number;
        if (!Replacing(run, planned) || request.Items!.RestoreName is not null || run.Answers.Names.ContainsKey(number)
            || planned.ReplacedStreams.IsDefault || planned.TransferStreams.IsDefault
            || planned.SourceAccess is null || planned.ReplacedAccess is null
            || !SafeNames.IsReachable(destination) || !OnlyCase(name, destination)
            || run.KeptPermissions.Contains(number) && !run.Answers.ConfirmsFor(number, Confirmed.KeepsOldPermissions))
            throw Refuse(Reason.NotConfirmed);

        var source = SourceOf(run);
        var target = TargetOf(run);
        CopyPlaces(source, target);
        CheckFolders();
        RequireLocalNtfs(source, target);
        if (moving && (SurelyApart(source, target) != plan.AcrossVolumes || plan.RemoveVerifiedSource != plan.AcrossVolumes))
            throw Refuse(Reason.NotConfirmed);
        Cancelled(run);
        using var transaction = StartTransfer();
        var temp = new Temp($"~ff-{Guid.NewGuid():N}.tmp");
        var record = Record(plan.Id, number, source, target, name, destination, planned.Source)
            with { TempName = temp.Name, Replaced = conflict.Target };
        var committing = false;
        try
        {
            ItemStamp placed;
            try { placed = Stage(); }
            finally
            {
                temp.Held?.Dispose();
                temp.Original?.Dispose();
            }

            // All transaction handles and proofs have closed. The transaction keeps its reservations
            // until the single commit below. A failed commit must not be retried or rolled back.
            CheckFolders();
            Cancelled(run);
            committing = run.Now.Changing = true;
            Must(transaction.Commit(), destination, false);
            CheckReplacementParent(target, plan.TargetFolder!, Reason.TargetChanged);
            var result = CheckResult(placed);
            var changed = !SameReplacementParent(source, plan.SourceFolder!, Reason.SourceChanged);
            if (moving)
            {
                if (changed) throw Refuse(Reason.SourceChanged);
                Must(transaction.VerifyAbsent(), name, false);
            }
            else if (!changed)
            {
                // The source reservation ended at commit. A later change cannot undo a confirmed replacement.
                var current = Taken(source, name, true, out var actual, Reason.SourceChanged);
                if (current is not null && (!current.Id.IsKnown || current.Id.OnServer || actual is null))
                    throw Refuse(Reason.SourceChanged);
                changed = !SameTransferStamp(planned.Source, current) || actual != name;
            }
            run.Files++;
            record = record with { DidReplace = true, Result = result };
            if (TryLog(run.Now, record, JournalStep.Committed)
                && (!moving || TryLog(run.Now, record, JournalStep.SourceRemoved)))
                TryLog(run.Now, record, JournalStep.Finished);
            return new(number, Outcome.Done, Reason.None, 0, null) { SourceChangedAfterCopy = changed };
        }
        catch (Exception error)
        {
            if (committing) return UncertainTransfer(run, number, error) with { TempLeft = TransferRemainder(target, temp) };
            ItemResult failure;
            try
            {
                var rollback = transaction.Rollback();
                if (!rollback.Ok) throw Fail(rollback, name, false);
                // Once a cancel was asked for, the proof of the copy answers no; that is the cancel, not a lost proof.
                failure = error is Halt halt
                    ? halt.Reason == Reason.VerificationLost && run.Stop.IsCancellationRequested
                        ? new(number, Outcome.Cancelled, Reason.Cancelled, 0, null)
                        : new(number, halt.Outcome, halt.Reason, halt.Code, null)
                    : Faulted(run.Now, number, error);
            }
            catch (Exception lost) { failure = UncertainTransfer(run, number, lost); }
            var left = TransferRemainder(target, temp);
            if (left is not null) run.Now.Unfinished = null;
            return failure with { TempLeft = left };
        }

        void CheckFolders()
        {
            CheckReplacementParent(source, plan.SourceFolder!, Reason.SourceChanged);
            CheckReplacementParent(target, plan.TargetFolder!, Reason.TargetChanged);
        }

        void CheckName(Folder folder, string leaf, ItemStamp expected, Reason changed)
        {
            if (!SameTransferStamp(expected, Taken(folder, leaf, true, out var actual, changed)) || actual != leaf)
                throw Refuse(changed);
        }

        void CheckInput(IHeld held, bool old)
        {
            var parent = old ? target : source;
            var leaf = old ? destination : name;
            var expected = old ? conflict.Target : planned.Source;
            var changed = old ? Reason.TargetChanged : Reason.SourceChanged;
            if (!held.KeepsWritersOut || !TransferFile(parent, expected) || !PermissionPair.PlainFile(expected)
                || !SameTransferStamp(expected, Read(held, leaf, false, changed))
                || ReplacementPath(held, leaf, changed) != ChildPath(parent, leaf)
                || !SameStreams(old ? planned.ReplacedStreams : planned.TransferStreams, StreamsOf(held, leaf, false)))
                throw Refuse(changed);
            var access = old ? planned.ReplacedAccess : planned.SourceAccess;
            if (!access!.SameAs(_files.ReadAccess(held))) throw Refuse(Reason.CannotKeepPermissions);
            CheckName(parent, leaf, expected, changed);
        }

        ItemStamp CheckCopy(IHeld file, string leaf)
        {
            if (ReplacementPath(file, leaf, Reason.TargetChanged) != ChildPath(target, leaf)
                || !SameStreams(planned.TransferStreams, StreamsOf(file, leaf, false)))
                throw Refuse(Reason.TargetChanged);
            var stamp = RequireTransferCopy(target, file, temp.Made!.Id, planned.Source, leaf, moving);
            if (!PermissionPair.CanMatch(conflict.Target, stamp) || stamp.Created <= ItemStamp.Ticks(0))
                throw Refuse(Reason.TargetChanged);
            return stamp;
        }

        static bool SameCopy(ItemStamp before, ItemStamp after, bool renamed)
        {
            if (renamed) before = before with { Changed = after.Changed };
            var archived = (before.Attributes & ~FileAttributes.Normal) | FileAttributes.Archive;
            return SameTransferStamp(before, after) || SameTransferStamp(before with { Attributes = archived }, after);
        }

        ItemStamp CheckResult(ItemStamp expected)
        {
            Must(_files.Open(target.Held, destination, Use.Read, out var check), destination, false);
            using var held = check!;
            var actual = CheckCopy(held, destination);
            if (!SameCopy(expected, actual, true)) throw Refuse(Reason.TargetChanged);
            var verified = transaction.VerifyReplacement(held);
            if (!verified.Ok) throw ChangeFailed(verified);
            if (Taken(target, temp.Name) is not null) throw Refuse(Reason.TargetChanged);
            CheckName(target, destination, actual, Reason.TargetChanged);
            return actual;
        }

        ItemStamp Stage()
        {
            var (held, stamp) = Chosen(source, listed, Use.ReadForMove, planned.Source, transaction);
            using var item = held;
            // Chosen accepted only a successful OpenSource with no shared-writer fallback.
            var writers = Writers.From(default);
            RequireTransferSource(source, item, stamp, listed);
            CheckInput(item, false);
            ItemStamp prepared;
            using (var guard = OpenOld())
            {
                CheckInput(guard, true);
                if (planned.Source.Id.MayBeSameAs(conflict.Target.Id)) throw Refuse(Reason.SameFile);
                if (_files.ReadAccess(source.Held) is null || _files.ReadAccess(target.Held) is null)
                    throw Refuse(Reason.CannotKeepPermissions);
                Anchored(run, target);
                Cancelled(run);
                Log(run.Now, record, JournalStep.Intended);
                Fill(run, source, target, item, stamp, temp, name, number, protectedCopy: true);
                Check(source, target, item, stamp, temp, name, planned.TransferStreams, true, moving);
                var finish = temp.Held!;
                CheckCopy(finish, temp.Name);
                CheckInput(guard, true);
                Cancelled(run);
                KeepPermissions(guard, finish, true);
                Must(_files.Flush(finish), temp.Name, false);
                KeepPermissions(guard, finish, false);
                prepared = CheckCopy(finish, temp.Name);
                CheckInput(guard, true);
                CheckInput(item, false);
                Cancelled(run);
                Log(run.Now, record with { Result = prepared }, JournalStep.TempComplete);
                finish.Dispose();
                temp.Held = null;
            }

            run.Bytes += planned.TransferBytes;
            CheckFolders();
            Cancelled(run);
            Must(transaction.OpenCopy(target.Held, temp.Name, out var second), temp.Name, false);
            using var ready = second!;
            var reopened = CheckCopy(ready, temp.Name);
            if (!SameCopy(prepared, reopened, false)) throw Refuse(Reason.TargetChanged);
            Must(transaction.OpenOriginal(target.Held, destination, out var previous), destination, false);
            using var old = previous!;
            CheckInput(old, true);
            CheckInput(item, false);
            if (!SameTransferStamp(reopened, CheckCopy(ready, temp.Name))) throw Refuse(Reason.TargetChanged);
            using var first = moving ? Compare(item, ready) :
                ReplaceProof.WithoutComparing(_files, item, stamp, ready, run.Stop);
            Cancelled(run);
            if (first is null) throw Refuse(Reason.VerificationLost);
            CheckFolders();
            CheckInput(old, true);
            CheckInput(item, false);
            CheckName(target, temp.Name, reopened, Reason.TargetChanged);
            if (!SameTransferStamp(reopened, CheckCopy(ready, temp.Name))
                || BeforeReplacing(run.Answers.For(number), writers, first, item, ready) != ConflictChoice.Overwrite)
                throw Refuse(Reason.VerificationLost);
            Cancelled(run);
            var renamed = transaction.Replace(item, ready, old, first, moving);
            if (!renamed.Ok) throw ChangeFailed(renamed);
            Cancelled(run);
            if (first.IsFor(item, ready)) throw Refuse(Reason.VerificationLost);
            var placed = CheckCopy(ready, destination);
            if (!SameCopy(reopened, placed, true)) throw Refuse(Reason.TargetChanged);
            CheckInput(item, false);
            if (!moving) return placed;

            // Keep the initial proof and its readers alive until this entirely new comparison finishes.
            using var fresh = Compare(item, ready);
            run.Report(run.Bytes, number, OperationPhase.RemovingSource);
            Cancelled(run);
            CheckFolders();
            CheckInput(item, false);
            if (!SameTransferStamp(placed, CheckCopy(ready, destination))
                || !MayRemoveSourceAfterCopy(writers, fresh, item, ready)) throw Refuse(Reason.VerificationLost);
            Cancelled(run);
            var marked = transaction.MarkRemoval(item, ready, fresh);
            if (!marked.Ok) throw ChangeFailed(marked);
            return placed;
        }

        IHeld OpenOld()
        {
            var status = _files.Open(target.Held, destination, Use.ReadForMove, out var guard);
            if (!status.Ok) throw Fail(status, destination, false, Reason.TargetChanged);
            return guard ?? throw Refuse(Reason.TargetChanged);
        }

        void KeepPermissions(IHeld old, IHeld ready, bool apply)
        {
            var status = _files.MatchPermissions(old, ready, apply);
            if (!status.Ok) throw new Halt(Outcome.Refused, Reason.CannotKeepPermissions, status.Code);
        }

        Halt ChangeFailed(FsError error) => error.Kind == FsKind.ProofLost
            ? new(Outcome.Refused, Reason.VerificationLost, error.Code)
            : Fail(error, destination, false, Reason.TargetChanged);

        ReplaceProof.RemovalProof Compare(IHeld item, IHeld ready)
        {
            Cancelled(run);
            var start = new OperationProgress(run.Bytes, run.Files, number);
            run.Report(run.Bytes, number, OperationPhase.Comparing);
            var (proof, why) = ReplaceProof.RemovalProof.Compare(_files, item, planned.Source, ready, true,
                start, new Compared(run), run.Stop, _clock);
            if (proof is null)
            {
                Cancelled(run);
                throw Refuse(why);
            }
            if (run.Bytes == start.Bytes + planned.TransferBytes) return proof;
            proof.Dispose();
            throw Refuse(Reason.ContentsDiffer);
        }
    }
}

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private static bool Replacing(Run run, PlannedItem item) =>
        run.Answers.Bound && run.Answers.For(item.Number) == ConflictChoice.Overwrite
        && item.Conflict is { MayOverwrite: true, WhyNot: Reason.None, ExistingName: not null, DetailsUnavailable: false };

    // Only an issued interactive plan can replace a file. The new file is written under a temporary name, compared
    // byte by byte and only then renamed over the old one. A change made to the old file between the last look and
    // that rename is lost, which is accepted. On any uncertain answer everything stays for inspection.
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
            || planned.ReplacedDigest.IsDefaultOrEmpty
            || !SafeNames.IsReachable(destination) || !OnlyCase(name, destination)
            || run.KeptPermissions.Contains(number) && !run.Answers.ConfirmsFor(number, Confirmed.KeepsOldPermissions))
            throw Refuse(Reason.NotConfirmed);

        var source = SourceOf(run);
        var target = TargetOf(run);
        CopyPlaces(source, target);
        CheckFolders();
        var posix = NeedsPosix(target);
        if (moving)
        {
            FileSystemOf(source);
            if (Apart(source, target) != plan.AcrossVolumes) throw Refuse(Reason.NotConfirmed);
        }
        var sourceRights = !KeepsNoPermissions(source);
        var targetRights = !KeepsNoPermissions(target);
        // The question must still hold: a volume keeps access lists now exactly if they were read then.
        if (sourceRights != planned.SourceAccess is not null || targetRights != planned.ReplacedAccess is not null)
            throw Refuse(Reason.CannotKeepPermissions);
        var keeps = run.Streams ??= KeepsStreams(target);
        if (planned.TransferStreams.Length > 0 && keeps != true) throw Refuse(Reason.CannotKeepStreams);
        Cancelled(run);
        var temp = new Temp($"~ff-{Guid.NewGuid():N}.tmp");
        var record = Record(plan.Id, number, source, target, name, destination, planned.Source)
            with { TempName = temp.Name, Replaced = conflict.Target };
        var published = false;
        FileDacl? wanted = null;
        try
        {
            var (held, stamp) = Chosen(source, listed, moving ? Use.ReadForMove : Use.Read, planned.Source);
            using var item = held;
            // Chosen opened it so that nobody else can write to it.
            var writers = Writers.From(default);
            RequireTransferSource(source, item, stamp, listed);
            CheckInput(item, false);
            // A replacing move onto a volume that keeps no permissions loses those of the source, as any move there does.
            if (moving && !targetRights && HasOwnRights(source, item)
                && !run.Answers.ConfirmsFor(number, Confirmed.LosesPermissions)) throw Refuse(Reason.NotConfirmed);
            // Opened while the source is held. Where a local volume gives no ids, that both opens succeed shows that
            // they are two files, because neither shares what the other asks for.
            using var guard = OpenOld();
            CheckInput(guard, true);
            if (planned.Source.Id.IsKnown && conflict.Target.Id.IsKnown && planned.Source.Id.MayBeSameAs(conflict.Target.Id))
                throw Refuse(Reason.SameFile);
            if (sourceRights && _files.ReadAccess(source.Held) is null
                || targetRights && _files.ReadAccess(target.Held) is null) throw Refuse(Reason.CannotKeepPermissions);
            // A mapped edit while the question was on screen may have kept every timestamp and length.
            using var readers = new OldContents(_files, guard, destination, conflict.Target, planned.ReplacedStreams, run.Stop);
            if (!readers.Digest().AsSpan().SequenceEqual(planned.ReplacedDigest.AsSpan())) throw Refuse(Reason.TargetChanged);
            CheckInput(guard, true);
            // The list of the old file as it is now, byte for byte. The new file must have it in the end.
            wanted = temp.Wanted = targetRights ? ExactAccess(guard) : null;
            Anchored(run, target);
            Cancelled(run);
            Log(run.Now, record, JournalStep.Intended);
            Fill(run, source, target, item, stamp, temp, name, number, protectedCopy: true);
            Check(source, target, item, stamp, temp, name, planned.TransferStreams, keeps, moving);
            var finish = temp.Held!;
            CheckCopy(finish, temp.Name);
            CheckInput(guard, true);
            Cancelled(run);
            if (targetRights) KeepPermissions(guard, finish, true);
            Must(_files.Flush(finish), temp.Name, target.OnServer);
            if (targetRights) KeepPermissions(guard, finish, false);
            var prepared = CheckCopy(finish, temp.Name);
            CheckInput(guard, true);
            CheckInput(item, false);
            Cancelled(run);
            Log(run.Now, record with { Result = prepared }, JournalStep.TempComplete);
            run.Bytes += planned.TransferBytes;

            // Every byte is compared before the copy may take the place of a file, for a copy too.
            var start = new OperationProgress(run.Bytes, run.Files, number);
            var (compared, why) = CompareCopy(run, start, item, planned.Source, finish, rememberContents: false);
            if (compared is null)
            {
                Cancelled(run);
                throw Refuse(why);
            }
            using (var proof = compared)
            {
                if (run.Bytes != start.Bytes + planned.TransferBytes) throw Refuse(Reason.ContentsDiffer);
                Cancelled(run);
                // Sharing does not stop a change of access lists, and nothing looks at those of the new file later.
                if (targetRights)
                {
                    KeepPermissions(guard, finish, false);
                    CheckAccess(guard, Reason.CannotKeepPermissions);
                }
                CheckFolders();
                readers.CheckHeld();
                CheckInput(guard, true);
                CheckInput(item, false);
                CheckName(target, temp.Name, prepared, Reason.TargetChanged);
                if (!SameTransferStamp(prepared, CheckCopy(finish, temp.Name))
                    || BeforeReplacing(run.Answers.For(number), writers, proof, item, finish) != ConflictChoice.Overwrite)
                    throw Refuse(Reason.VerificationLost);
                Cancelled(run);
                // The rename must not run into our own readers of the copy. Its own handle stays.
                proof.ReleaseReaders();
            }
            readers.Dispose();
            // Local ReFS can replace an open file. Before dropping the guard that denies delete,
            // open its main stream by handle, still denying writes but allowing the POSIX rename.
            IContent? reader = null;
            var opened = posix ? _files.OpenContent(guard, "", pastCache: false, noWriters: true, out reader) : default;
            using (reader)
            {
                if (posix && (!opened.Ok || reader is null || !guard.KeepsWritersOut))
                    throw new Halt(Outcome.Refused, opened.Kind == FsKind.InUse ? Reason.InUse : Reason.VerificationLost, opened.Code);
                guard.Dispose();
                if (reader is not null)
                {
                    var checkedReader = reader.CheckHandle(out var size);
                    if (!checkedReader.Ok || size != conflict.Target.Size)
                        throw new Halt(Outcome.Refused, Reason.VerificationLost, checkedReader.Code);
                    Cancelled(run);
                }
                run.Now.Changing = true;
                var renamed = _files.Replace(finish, destination, posix);
                if (!renamed.Ok) LookAfter(renamed, prepared);
                published = true;
            }

            KeepCreated(finish, destination, prepared, target.OnServer);
            var placed = CheckCopy(finish, destination);
            if (!SameCopy(prepared, placed, true, keeps)) throw Refuse(Reason.TargetChanged);
            if (targetRights) CheckAccess(finish, Reason.CannotKeepPermissions);
            Must(_files.Flush(finish), destination, target.OnServer);
            run.FromServer |= source.OnServer || stamp.Id.OnServer;
            record = record with { DidReplace = true, Result = placed };
            if (moving)
            {
                Log(run.Now, record, JournalStep.Committed);
                // A second complete comparison, now of the file under its final name.
                return RemoveSource(run, record, source, target, item, temp, planned.TransferBytes, writers, keeps,
                    () =>
                    {
                        CheckInput(item, false);
                        if (targetRights) CheckAccess(finish, Reason.CannotKeepPermissions);
                    });
            }

            var recorded = TryLog(run.Now, record, JournalStep.Committed);
            temp.Held = null;
            finish.Dispose();
            CheckResult(placed);
            item.Dispose();
            var changed = !SameReplacementParent(source, plan.SourceFolder!, Reason.SourceChanged);
            if (!changed)
            {
                // A later change cannot undo a confirmed replacement.
                var current = Taken(source, name, true, out var actual, Reason.SourceChanged);
                changed = !SameTransferStamp(planned.Source, current) || actual != name;
            }
            run.Files++;
            if (recorded) TryLog(run.Now, record, JournalStep.Finished);
            return new(number, Outcome.Done, Reason.None, 0, null) { SourceChangedAfterCopy = changed };
        }
        catch (Exception error)
        {
            // The rename is known to have happened, so nothing is left under the temporary name.
            if (published) return UncertainTransfer(run, number, error);
            var failure = error is Halt halt
                // Once a cancel was asked for, the proof of the copy answers no; that is the cancel, not a lost proof.
                ? halt.Reason == Reason.VerificationLost && run.Stop.IsCancellationRequested
                    ? new(number, Outcome.Cancelled, Reason.Cancelled, 0, null)
                    : new(number, halt.Outcome, halt.Reason, halt.Code, null)
                : Faulted(run.Now, number, error);
            var left = TransferRemainder(target, temp);
            if (left is not null) run.Now.Unfinished = null;
            return failure with { TempLeft = left };
        }
        finally
        {
            temp.Held?.Dispose();
            temp.Original?.Dispose();
        }

        // An error of the rename. A clear refusal did nothing. Anything else is looked at once and never tried again.
        void LookAfter(FsError error, ItemStamp ours)
        {
            // A full disk can be answered for a rename that was made, so it is looked at like an unclear answer.
            if (error.Kind != FsKind.DiskFull && !MayHaveHappened(error, onServer: true))
            {
                run.Now.Changing = false;
                // The guard just had the right to delete the old file, so "access denied" means that it is open.
                throw error.Kind == FsKind.AccessDenied ? new Halt(Outcome.Refused, Reason.InUse, error.Code)
                    : Fail(error, destination, target.OnServer, Reason.TargetChanged);
            }
            var there = LookedAt(target, destination);
            if (there is { Links: 1 } && there.Id.IsSameAs(ours.Id)) return;
            var why = Why(error, destination, target.OnServer, Reason.TargetChanged);
            if (there is not null && there.Id.IsSameAs(conflict.Target.Id)
                && LookedAt(target, temp.Name) is { } left && left.Id.IsSameAs(ours.Id))
            {
                run.Now.Changing = false;
                throw new Halt(Outcome.Failed, why, error.Code);
            }
            throw new Halt(Outcome.Unknown, why, error.Code);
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

        void CheckInput(IHeld file, bool old)
        {
            var parent = old ? target : source;
            var leaf = old ? destination : name;
            var expected = old ? conflict.Target : planned.Source;
            var changed = old ? Reason.TargetChanged : Reason.SourceChanged;
            var seen = Read(file, leaf, parent.OnServer, changed);
            // Looked at again here, because a server can stop giving ids after the question was asked.
            if ((source.OnServer || target.OnServer) && !seen.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
            if (!file.KeepsWritersOut || !TransferFile(parent, expected) || !PermissionPair.PlainFile(expected)
                || !SameTransferStamp(expected, seen)
                || ReplacementPath(file, leaf, parent.OnServer, changed) != ChildPath(parent, leaf)
                || !SameStreams(old ? planned.ReplacedStreams : planned.TransferStreams, StreamsOf(file, leaf, parent.OnServer)))
                throw Refuse(changed);
            var access = old ? planned.ReplacedAccess : planned.SourceAccess;
            if ((old ? targetRights : sourceRights) && !access!.SameAs(_files.ReadAccess(file)))
                throw Refuse(Reason.CannotKeepPermissions);
            CheckName(parent, leaf, expected, changed);
        }

        ItemStamp CheckCopy(IHeld file, string leaf)
        {
            if (ReplacementPath(file, leaf, target.OnServer, Reason.TargetChanged) != ChildPath(target, leaf)
                || !SameStreams(planned.TransferStreams, StreamsOf(file, leaf, target.OnServer)))
                throw Refuse(Reason.TargetChanged);
            var stamp = RequireTransferCopy(target, file, temp.Made!.Id, planned.Source, leaf, keeps, moving);
            if (!PermissionPair.CanMatch(conflict.Target, stamp) || stamp.Created <= ItemStamp.Ticks(0))
                throw Refuse(Reason.TargetChanged);
            return stamp;
        }

        // The copy is closed and read once more under its name.
        void CheckResult(ItemStamp expected)
        {
            CheckReplacementParent(target, plan.TargetFolder!, Reason.TargetChanged);
            Must(OpenResult(out var check), destination, target.OnServer);
            using var file = check!;
            var actual = CheckCopy(file, destination);
            if (!SameCopy(expected, actual, false, keeps)) throw Refuse(Reason.TargetChanged);
            // The owner is that of whoever wrote the new file; the lines are those of the old one.
            if (targetRights) CheckAccess(file, Reason.CannotKeepPermissions);
            if (Taken(target, temp.Name) is not null) throw Refuse(Reason.TargetChanged);
            CheckName(target, destination, actual, Reason.TargetChanged);
        }

        // As when the copy was finished, a scanner can hold it for a moment.
        FsError OpenResult(out IHeld? item)
        {
            for (var tries = 1; ; tries++)
            {
                var error = _files.Open(target.Held, destination, Use.Read, out item);
                if (error.Kind != FsKind.InUse || tries == 20) return error;
                (Pause ?? Thread.Sleep)(TimeSpan.FromMilliseconds(100));
            }
        }

        FileDacl ExactAccess(IHeld file)
        {
            var status = _files.ReadExactAccess(file, out var list);
            return status.Ok && list is not null ? list
                : throw new Halt(Outcome.Refused, Reason.CannotKeepPermissions, status.Code);
        }

        void CheckAccess(IHeld file, Reason changed)
        {
            if (!wanted!.Matches(ExactAccess(file))) throw Refuse(changed);
        }

        IHeld OpenOld()
        {
            var status = _files.Open(target.Held, destination, Use.ReadForMove, out var old);
            if (!status.Ok) throw Fail(status, destination, target.OnServer, Reason.TargetChanged);
            return old ?? throw Refuse(Reason.TargetChanged);
        }

        void KeepPermissions(IHeld old, IHeld ready, bool apply)
        {
            var status = _files.MatchPermissions(old, ready, apply);
            if (!status.Ok) throw new Halt(Outcome.Refused, Reason.CannotKeepPermissions, status.Code);
        }
    }
}

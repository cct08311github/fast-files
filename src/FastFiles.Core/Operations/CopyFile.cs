namespace FastFiles.Core.Operations;

// Copying a file: into a temporary file in the target folder, checked and flushed, and only then given its name.
public sealed partial class FileOperations
{
    // Offline, or only in a cloud: reading it would fetch it, which is not handled yet.
    internal const FileAttributes OnlineOnly = FileAttributes.Offline | (FileAttributes)0x0044_0000;
    private const long TwoSeconds = 2 * TimeSpan.TicksPerSecond; // The coarsest time of last write, that of FAT.

    private static Reason Uncopyable(SelectedItem listed) =>
        (listed.Attributes & OnlineOnly) != 0 ? Reason.OnlineOnly
        : (listed.Attributes & FileAttributes.Directory) != 0 ? Reason.NotSupported
        : Reason.None;

    // Without a time of writing a change of the source could go unseen and the copy could not be checked. Refusing says
    // so; a copy with whatever time Windows would give it would look checked.
    private static void HasTime(ItemStamp stamp)
    {
        if (stamp.Modified == 0 || stamp.Modified == ItemStamp.Ticks(0)) throw Refuse(Reason.NoValidTime);
    }

    // The file may have gone online only since it was listed.
    private static void StillLocal(ItemStamp stamp)
    {
        if ((stamp.Attributes & OnlineOnly) != 0) throw Refuse(Reason.OnlineOnly);
    }

    private void CopyPlaces(Folder source, Folder target)
    {
        if (source.Ref.Id.IsSameAs(target.Ref.Id)
            || source.Ref.FinalPath.Equals(target.Ref.FinalPath, StringComparison.OrdinalIgnoreCase))
            throw Refuse(Reason.SameFile);
    }

    private IReadOnlyList<NamedStream> StreamsOf(IHeld item, string name, bool onServer)
    {
        var error = _files.Streams(item, out var streams);
        return error.Ok ? streams : throw Fail(error, name, onServer);
    }

    private static bool SameStreams(IReadOnlyList<NamedStream> a, IReadOnlyList<NamedStream> b) =>
        a.Count == b.Count && (a.Count == 0 ||
            a.OrderBy(s => s.Name, StringComparer.Ordinal).SequenceEqual(b.OrderBy(s => s.Name, StringComparer.Ordinal)));

    private static long TransferSize(long bytes, IReadOnlyList<NamedStream> streams)
    {
        if (bytes < 0) throw Refuse(Reason.NotSupported);
        foreach (var stream in streams)
        {
            if (stream.Size < 0 || stream.Size > long.MaxValue - bytes) throw Refuse(Reason.NotSupported);
            bytes += stream.Size;
        }
        return bytes;
    }

    // A move to another volume gives the file the list of its new folder, so what was set on the file itself is lost.
    // A list that cannot be read may hold such a line.
    private bool HasOwnRights(Folder source, IHeld item) => !KeepsNoPermissions(source)
        && (_files.ReadAccess(item) is not { Aces.Count: > 0 } list
            || list.Aces.Any(ace => (ace.Flags & AccessList.Inherited) == 0));

    // Null when the volume cannot say. Then the user is asked, as for one without streams.
    private bool? KeepsStreams(Folder folder) => _files.KeepsStreams(folder.Held, out var keeps).Ok ? keeps : null;

    private void PlanCopy(OperationRequest request, List<PlannedItem> items, List<Warning> warnings, ref FolderRef? sourceRef,
        ref FolderRef? targetRef, CancellationToken stop)
    {
        var chosen = request.Items?.Items ?? throw Refuse(Reason.NothingSelected);
        using var source = HoldSource(request.Items.Folder);
        using var target = Hold(request.TargetFolder);
        (sourceRef, targetRef) = (source.Ref, target.Ref);
        CopyPlaces(source, target);
        var moving = request.Kind == OperationKind.Move;
        if (moving) RequireTransferVolumes(source, target);
        var keeps = KeepsStreams(target);
        long total = 0;
        for (var number = 0; number < chosen.Count; number++)
        {
            stop.ThrowIfCancellationRequested();
            var listed = chosen[number];
            try
            {
                if (Uncopyable(listed) is var why and not Reason.None) throw Refuse(why);
                // Opened as a copy opens it, which also shows a writer; when there is one, only to look.
                IHeld item;
                ItemStamp stamp;
                var elsewhere = false;
                try { (item, stamp) = Chosen(source, listed, moving ? Use.ReadForMove : Use.Read); }
                catch (Halt halt) when (!moving && halt.Reason == Reason.InUse)
                {
                    (item, stamp) = Chosen(source, listed, Use.Look);
                    elsewhere = true;
                }
                using (item)
                {
                    if (stamp.IsLink)
                    {
                        warnings.Add(new(WarningKind.LinkSkipped, number));
                        throw Refuse(Reason.UnsupportedLink);
                    }
                    StillLocal(stamp);
                    HasTime(stamp);
                    if (moving) RequireTransferSource(source, item, stamp, listed);
                    var conflict = InTheWay(target, request.Items.RestoreName ?? listed.Name, stamp);
                    if (stamp.Links > 1) warnings.Add(new(WarningKind.HardLinked, number));
                    // A move never loses a stream, so it is refused; a copy asks.
                    if (keeps != true && StreamsOf(item, listed.Name, source.OnServer).Count > 0)
                    {
                        if (moving) throw Refuse(Reason.CannotKeepStreams);
                        warnings.Add(new(WarningKind.LosesStreams, number));
                    }
                    if (elsewhere) warnings.Add(new(WarningKind.OpenElsewhere, number));
                    var planned = new PlannedItem(number, listed.Name, stamp, conflict, Reason.None);
                    if (moving)
                    {
                        var streams = StreamsOf(item, listed.Name, source.OnServer);
                        var bytes = TransferSize(stamp.Size, streams);
                        if (bytes > (long.MaxValue - total) / 2) throw Refuse(Reason.NotSupported);
                        total += 2 * bytes;
                        planned = planned with { TransferStreams = [.. streams], TransferBytes = bytes };
                        // Also for a name that is taken: keeping both makes a new file too.
                        if (HasOwnRights(source, item))
                            warnings.Add(new(WarningKind.LosesPermissions, number) { TargetKeepsNone = KeepsNoPermissions(target) });
                    }
                    items.Add(planned);
                }
            }
            catch (Halt halt) { items.Add(new PlannedItem(number, listed.Name, NoStamp, null, halt.Reason)); }
        }
    }

    /// <summary>
    /// What was seen of writers when a source was opened. There is no value to begin with: it is made from the answer to
    /// opening the source so that nobody can write to it.
    /// </summary>
    internal sealed class Writers
    {
        private Writers(Reason doubt) => Doubt = doubt;

        public Reason Doubt { get; }

        public static Writers From(FsError sharingOnlyReading) =>
            new(sharingOnlyReading.Ok ? Reason.None : Reason.CopiedWhileOpen);
    }

    /// <summary>
    /// What an answered conflict comes to for a copy in doubt: it never takes the place of a file, and both are kept.
    /// Replacing must ask this right before the rename that replaces, with what was seen of the copy just made, because
    /// the plan can be older than the writer. A proof of another source or copy counts as doubt too.
    /// </summary>
    internal static ConflictChoice BeforeReplacing(ConflictChoice answer, Writers writers, ReplaceProof proof,
        IHeld source, IHeld copy)
    {
        ArgumentNullException.ThrowIfNull(proof);
        return answer == ConflictChoice.Overwrite && (writers.Doubt != Reason.None || !proof.IsFor(source, copy))
            ? ConflictChoice.KeepBoth : answer;
    }

    /// <summary>
    /// Whether a move to another volume, or a move that replaces a file, may remove its source after copying it: only a
    /// file that nobody can be writing, and that was compared with this copy. It refuses any other before copying, and
    /// never opens it with <see cref="Use.ReadShared"/>.
    /// </summary>
    internal static bool MayRemoveSourceAfterCopy(Writers writers, ReplaceProof.RemovalProof proof, IHeld source, IHeld copy)
    {
        ArgumentNullException.ThrowIfNull(proof);
        return writers.Doubt == Reason.None && proof.IsFor(source, copy);
    }

    /// <summary>The temporary file of one copy, as far as it came.</summary>
    private sealed class Temp(string name, IReadOnlyList<NamedStream> expectedStreams)
    {
        public string Name { get; } = name;
        // Before the copy finishes a file may have no streams yet. Afterwards use the list actually verified.
        public IReadOnlyList<NamedStream> ExpectedStreams { get; } = expectedStreams;
        public IReadOnlyList<NamedStream>? CheckedStreams;
        /// <summary>True from the moment the copy may have made the file.</summary>
        public bool MayExist;
        /// <summary>Which file it is, as soon as that was seen. Only that file is ever removed.</summary>
        public ItemStamp? Made;
        /// <summary>For an incomplete ID, keep a handle continuously from the first stream. No later lookup can replace it.</summary>
        public IHeld? Original;
        public string? OriginalPath;
        /// <summary>Where the copy went when that was not the target folder.</summary>
        public string? Elsewhere;
        public IHeld? Held;
        /// <summary>
        /// The list of the file that the copy will replace, when it has one to keep. While the copy is written, only
        /// its owner may get at it, or those whom that list lets in.
        /// </summary>
        public FileDacl? Wanted;
    }

    private sealed class Watch(IFileSystem files, ItemStamp expected, Temp temp, Run run, int number) : ICopyWatch
    {
        public bool SourceDiffers;
        public FsError NotPrivate;

        public bool Cancelling => run.Stop.IsCancellationRequested;

        public bool Started(ItemStamp source, ItemStamp copy, string copyPath, string folder, IHeld borrowedCopy)
        {
            temp.Made = copy;
            // The second line behind the anchor: the copy was opened by a path, and that must have led into the folder
            // that is held, whatever the path says by now.
            if (!IsDirectlyIn(copyPath, folder) ||
                !copyPath.AsSpan(copyPath.LastIndexOf('\\') + 1).Equals(temp.Name, StringComparison.Ordinal))
                temp.Elsewhere = copyPath;
            else if (!copy.Id.IsKnown && !Cancelling)
            {
                var error = files.Reopen(borrowedCopy, Use.Look, out temp.Original);
                if (!error.Ok) throw Fail(error, temp.Name, copy.Id.OnServer, Reason.TargetChanged);
                temp.OriginalPath = copyPath;
            }
            // Nothing is written yet.
            if (temp.Elsewhere is not null) return false;
            if (temp.Wanted is { } wanted && !(NotPrivate = Guard(borrowedCopy, wanted)).Ok) return false;
            return StreamStarted(source);
        }

        private FsError Guard(IHeld copy, FileDacl wanted)
        {
            var error = files.MakePrivate(copy);
            // A share that gives only the right to change refuses a new list. A copy that already has the list of the
            // file it will replace lets in nobody who could not read that one.
            return error.Kind == FsKind.AccessDenied && files.ReadExactAccess(copy, out var now).Ok
                && wanted.Matches(now) ? default : error;
        }

        public bool StreamStarted(ItemStamp? source)
        {
            // The handle of a named stream gives that stream's size; so the size is compared at the end, and here which
            // file it is and its time.
            if (source is not null)
                SourceDiffers |= !source.Id.Equals(expected.Id) || source.Modified != expected.Modified
                    || !source.Id.IsKnown && source.Changed != expected.Changed;
            run.Report(run.Sofar, number, OperationPhase.Copying);
            return !SourceDiffers && !run.Stop.IsCancellationRequested;
        }

        private static bool IsDirectlyIn(string path, string folder) =>
            path.AsSpan(0, Math.Max(0, path.LastIndexOf('\\'))).Equals(folder.AsSpan().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        public bool Progress(long bytes)
        {
            run.Report(run.Sofar = run.Bytes + bytes, number, OperationPhase.Copying);
            return !run.Stop.IsCancellationRequested;
        }
    }

    private static void Cancelled(Run run)
    {
        if (run.Stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
    }

    private ItemResult Copy(Run run, PlannedItem planned)
    {
        if (planned.Conflict is not null && !KeepingBoth(run, planned)) return Answered(run, planned);
        var request = run.Plan.Request;
        var listed = Listed(request, planned);
        if (Uncopyable(listed) is var why and not Reason.None) throw Refuse(why);
        var source = SourceOf(run);
        var target = TargetOf(run);
        CopyPlaces(source, target);
        IHeld item;
        ItemStamp stamp;
        var sharing = default(FsError);
        var moving = run.Plan.AcrossVolumes;
        if (moving) RequireTransferVolumes(source, target);
        try { (item, stamp) = Chosen(source, listed, moving ? Use.ReadForMove : Use.Read, planned.Source); }
        // Another program has it open: it may be copied, and the copy is thrown away if it changes meanwhile. A write
        // in place need not change the time until that program closes the file, so the copy is never a plain "done".
        catch (Halt halt) when (!moving && halt.Reason == Reason.InUse)
        {
            (item, stamp) = Chosen(source, listed, Use.ReadShared, planned.Source);
            sharing = new(FsKind.InUse, halt.Code);
        }
        var writers = Writers.From(sharing);
        using (item)
        {
            if (stamp.IsLink) throw Refuse(Reason.UnsupportedLink);
            StillLocal(stamp);
            if (_drop is not null && (!item.KeepsWritersOut || !SameTransferStamp(planned.Source, stamp)))
                throw Refuse(Reason.SourceChanged);
            if (moving)
            {
                RequireTransferSource(source, item, stamp, listed);
                if (!SameTransferStamp(planned.Source, stamp)) throw Refuse(Reason.SourceChanged);
            }
            var restoreName = request.Items!.RestoreName;
            if (restoreName is not null) VerifyUndoLocation(run, source, target, item, listed.Name);
            var destination = DestinationName(run, planned, target, restoreName ?? listed.Name);
            var keeps = run.Streams ??= KeepsStreams(target);
            if (_drop is not null && keeps != true) throw Refuse(Reason.CannotKeepStreams);
            var streams = StreamsOf(item, listed.Name, source.OnServer);
            if (moving && keeps != true && streams.Count > 0) throw Refuse(Reason.CannotKeepStreams);
            if (keeps != true && streams.Count > 0 && !run.Answers.ConfirmsFor(planned.Number, Confirmed.LosesStreams)) throw Refuse(Reason.NotConfirmed);

            var losesRights = moving && HasOwnRights(source, item);
            if (losesRights && !run.Answers.ConfirmsFor(planned.Number, Confirmed.LosesPermissions))
                throw Refuse(Reason.NotConfirmed);

            if (moving && !SameStreams(planned.TransferStreams, streams)) throw Refuse(Reason.SourceChanged);
            if (restoreName is not null)
                CheckUndoContents(item, planned, request.Items.RestoreDigest, run.Stop);
            var published = false;
            var temp = new Temp($"~ff-{Guid.NewGuid():N}.tmp", keeps == false ? [] : streams);
            var record = Record(run.Plan.Id, planned.Number, source, target, listed.Name, destination, stamp) with { TempName = temp.Name };
            // A path is made from the target folder only while something in it keeps it from becoming a junction.
            Anchored(run, target);
            // The name is on record before there is a file of that name.
            Log(run.Now, record, JournalStep.Intended);
            try
            {
                Fill(run, source, target, item, stamp, temp, listed.Name, planned.Number);
                Check(source, target, item, stamp, temp, listed.Name, streams, keeps, moving);
                var prepared = !moving ? null
                    : RequireTransferCopy(target, temp.Held!, temp.Made!.Id, stamp, temp.Name, keeps, moving: true);
                Cancelled(run);
                Log(run.Now, record, JournalStep.TempComplete);
                if (planned.Conflict is not null) MustBeFree(target, destination, temp.Made!);
                Cancelled(run);
                Commit(run.Now, record, temp.Held!, target, false, destination, temp.Made!.Id);
                run.FromServer |= source.OnServer || stamp.Id.OnServer;
                if (moving)
                {
                    published = true;
                    return ReadBack(run, source, target, item, record, temp, planned.TransferBytes, writers, keeps,
                        prepared!, losesRights);
                }
                run.Bytes += stamp.Size;
                run.Files++;
                // A copy is not offered to be taken back.
                return Done(run.Now, planned.Number, record, OperationKind.Copy, temp.Held!, writers.Doubt);
            }
            catch (Exception e)
            {
                // The published file must never be treated as a failed temporary copy.
                if (published) return UncertainTransfer(run, planned.Number, e);
                var result = e is Halt halt
                    ? new ItemResult(planned.Number, halt.Outcome, halt.Reason, halt.Code, null)
                    : Faulted(run.Now, planned.Number, e);
                // After a rename whose answer was lost the file may already have its name, so nothing is touched.
                // Otherwise check the temporary file and its streams before removing it.
                var keepsRecord = moving || _drop is not null;
                var left = result.Outcome != Outcome.Unknown ? TryRemove(target, temp)
                    : keepsRecord ? TransferRemainder(target, temp) : temp.Name;
                // Keep the last durable record pending for inspection after a restart.
                if (left is not null) run.Now.Unfinished = null;
                return result with { TempLeft = left };
            }
            finally
            {
                temp.Held?.Dispose();
                temp.Original?.Dispose();
            }
        }
    }

    /// <summary>A file in the folder that nobody else can move or delete, so that the folder is not empty.</summary>
    private IHeld Anchor(Folder target, out string name)
    {
        name = $"~ff-{Guid.NewGuid():N}.hold";
        var made = _files.CreateAnchor(target.Held, name, out var anchor);
        if (made.Ok) return anchor!;
        // Some folders let folders be made and no files; that is said, and not only "access denied".
        if (made.Kind == FsKind.AccessDenied) throw Refuse(Reason.TargetTakesNoFiles);
        throw Fail(made, name, target.OnServer, Reason.TargetChanged);
    }

    /// <summary>
    /// The one anchor of a run, made for its first item. A server that lost the session may have removed it without a
    /// word, so there it is asked for by its own handle and by its name before each further item, because a client can
    /// answer a name from what it remembers, and made anew when either does not have it.
    /// </summary>
    private void Anchored(Run run, Folder target)
    {
        if (run.Anchor is not null && target.OnServer)
        {
            var own = _files.Stamp(run.Anchor, out _);
            var named = default(FsError);
            if (own.Ok)
            {
                named = _files.Open(target.Held, run.AnchorName, Use.Look, out var there);
                there?.Dispose();
            }
            if (!own.Ok || !named.Ok)
            {
                run.Anchor.Dispose();
                run.Anchor = null;
                if (!named.Ok && named.Kind != FsKind.NotFound)
                {
                    target.Lost = true;
                    throw Fail(named, run.AnchorName, true, Reason.TargetChanged);
                }
            }
        }
        try { run.Anchor ??= Anchor(target, out run.AnchorName); }
        catch
        {
            target.Lost |= target.OnServer;
            throw;
        }
    }

    // After a change through a held folder: it must still be that folder, or where the item went is not known.
    private void MovedThere(Folder target)
    {
        try { StillThatFolder(target); }
        catch (Halt halt) { throw new Halt(Outcome.Unknown, halt.Reason, halt.Code); }
    }

    private void Fill(Run run, Folder source, Folder target, IHeld item, ItemStamp stamp, Temp temp, string name,
        int number, bool protectedCopy = false)
    {
        StillThatFolder(target);
        Cancelled(run);
        var watch = new Watch(_files, stamp, temp, run, number);
        // The copy can be silent for long, and can then not be stopped before it speaks or returns. So the start is told,
        // and so is a cancel as soon as it is asked for.
        run.Sofar = run.Bytes;
        run.Report(run.Sofar, number, OperationPhase.Copying);
        Cancelled(run);
        temp.MayExist = true;
        var error = _files.Copy(source.Held, name, target.Held, temp.Name, watch);
        // A name that was taken is not ours, whatever it is. A server can find its own file there when it sends the
        // request again, so there it is looked at; only the file that was seen being made is removed.
        if (error.Kind == FsKind.NameTaken && !target.OnServer) temp.MayExist = false;
        if (temp.Elsewhere is not null) throw Refuse(Reason.TargetChanged);
        if (!watch.NotPrivate.Ok)
            throw watch.NotPrivate.Kind == FsKind.ConnectionLost ? Fail(watch.NotPrivate, temp.Name, target.OnServer)
                : new Halt(Outcome.Refused, Reason.CannotKeepPermissions, watch.NotPrivate.Code);
        if (watch.SourceDiffers) throw new Halt(Outcome.Failed, Reason.SourceChanged);
        Cancelled(run);
        if (!error.Ok) throw Fail(error, name, target.OnServer);
        // Without the callback it was never seen which file was made and where, so nothing is taken for the copy.
        if (temp.Made is null) throw new Halt(Outcome.Failed, Reason.SystemError);
        Open(run, target, stamp, temp, run.Plan.AcrossVolumes || protectedCopy);
    }

    // An unknown ID is never matched by name. The path can veto work on an object that moved, never authorise it.
    private FsError OpenTemp(Folder target, Temp temp, Use use, out IHeld? item)
    {
        item = null;
        if (temp.Made is not { } made) return new(FsKind.Other);
        if (made.Id.IsKnown) return _files.Open(target.Held, temp.Name, use, out item);
        return temp.Original is { } first ? _files.Reopen(first, use, out item) : new(FsKind.Other);
    }

    private bool Ours(Temp temp, IHeld item, ItemStamp found)
    {
        if (found.IsFolder || !found.IsOrdinary || found.Links != 1 || temp.Made is not { } made
            || made.Id != found.Id || made.Id.OnServer != found.Id.OnServer) return false;
        return made.Id.IsKnown || temp.Original is not null && _files.FinalPath(item, out var path).Ok
            && string.Equals(path, temp.OriginalPath, StringComparison.Ordinal);
    }

    /// <summary>
    /// Opens the finished copy to set, flush and rename it. A copy of a read-only file is read-only and could not be
    /// opened to be written through, so that is cleared first; any other copy is opened at once.
    /// </summary>
    private void Open(Run run, Folder target, ItemStamp source, Temp temp, bool moving)
    {
        var error = (source.Attributes & FileAttributes.ReadOnly) != 0
            ? new FsError(FsKind.AccessDenied) : OpenToFinish(run, target, temp);
        // A transfer refuses read-only sources. Never clear a newly observed restriction.
        if (!moving && error.Kind == FsKind.AccessDenied)
        {
            ClearReadOnly(target, temp);
            error = OpenToFinish(run, target, temp);
        }
        if (!error.Ok) throw Fail(error, temp.Name, target.OnServer, Reason.TargetChanged);
        if (!Ours(temp, temp.Held!, Read(temp.Held!, temp.Name, target.OnServer, Reason.TargetChanged))) throw Refuse(Reason.TargetChanged);
    }

    // A scanner for viruses can hold a new file for a moment.
    private FsError OpenToFinish(Run run, Folder target, Temp temp)
    {
        for (var tries = 1; ; tries++)
        {
            var error = OpenTemp(target, temp, Use.Finish, out temp.Held);
            if (error.Kind != FsKind.InUse || tries == 20) return error;
            run.Stop.WaitHandle.WaitOne(100);
            Cancelled(run);
        }
    }

    private void ClearReadOnly(Folder target, Temp temp)
    {
        var error = OpenTemp(target, temp, Use.TempAttributes, out var item);
        if (!error.Ok) throw Fail(error, temp.Name, target.OnServer, Reason.TargetChanged);
        using (item)
        {
            var found = Read(item!, temp.Name, target.OnServer, Reason.TargetChanged);
            if (!Ours(temp, item!, found)) throw Refuse(Reason.TargetChanged);
            if ((found.Attributes & FileAttributes.ReadOnly) != 0)
                Must(_files.SetBasic(item!, found.Attributes & ~FileAttributes.ReadOnly, 0), temp.Name, target.OnServer);
        }
    }

    private static void Must(FsError error, string name, bool onServer)
    {
        if (!error.Ok) throw Fail(error, name, onServer);
    }

    /// <summary>
    /// The copy is compared with what the source was, written to the disk, and the source and both folders are read
    /// once more. A size alone never says that a copy is complete; the copy must have said so, and all of this holds.
    /// </summary>
    private void Check(Folder source, Folder target, IHeld item, ItemStamp stamp, Temp temp, string name,
        IReadOnlyList<NamedStream> streams, bool? keeps, bool moving)
    {
        bool SameSource(ItemStamp now) => _drop is not null ? SameTransferStamp(stamp, now)
            : Unchanged(now, stamp) && now.Changed == stamp.Changed
            && now.Id.OnServer == stamp.Id.OnServer;

        Must(_files.SetBasic(temp.Held!, stamp.Attributes, stamp.Modified, moving ? stamp.Created : 0), temp.Name, target.OnServer);
        Must(_files.Flush(temp.Held!), temp.Name, target.OnServer);
        var written = Read(temp.Held!, temp.Name, target.OnServer, Reason.TargetChanged);
        var copied = StreamsOf(temp.Held!, temp.Name, target.OnServer);
        // Query the original handle for streams even when their loss was accepted. Check the stamp by name:
        // a known ID under exclusive sharing identifies the same object. Otherwise query the held stamp too.
        if (!SameStreams(streams, StreamsOf(item, name, source.OnServer))
            || ((!stamp.Id.IsKnown || !item.KeepsWritersOut) && !SameSource(Read(item, name, source.OnServer)))
            || Taken(source, name) is not { } named || !SameSource(named))
            throw new Halt(Outcome.Failed, Reason.SourceChanged);
        // With unknown support we already asked about loss. A nonempty result must still match exactly.
        var expectNone = keeps == false || keeps is null && copied.Count == 0;
        if (!SameStreams(copied, expectNone ? [] : streams))
            throw new Halt(Outcome.Failed, Reason.CannotKeepStreams);
        temp.CheckedStreams = copied;
        if (_drop is not null && (!written.Id.IsKnown || written.Id.OnServer || written.Id.MayBeSameAs(stamp.Id)
            || !written.Id.IsSameAs(temp.Made!.Id) || written.Links != 1 || written.IsFolder || written.ReparseTag != 0
            || !PreviewFile.Ordinary(written.Attributes) || written.Modified != stamp.Modified))
            throw Refuse(Reason.TargetChanged);
        if (written.Size != stamp.Size || Math.Abs(written.Modified - stamp.Modified) > TwoSeconds)
            throw new Halt(Outcome.Failed, Reason.SystemError);
        StillThatFolder(source, Reason.SourceChanged);
        StillThatFolder(target);
    }

    private string? TransferRemainder(Folder target, Temp temp)
    {
        if (temp.Elsewhere is not null) return temp.Elsewhere;
        if (!temp.MayExist) return null;
        // CopyFile2 itself can remove a failed copy. Inspect the name only, never delete by it.
        try { return LeftByName(target, temp); }
        catch (Exception) { return temp.Name; }
    }

    private string? LeftByName(Folder target, Temp temp)
    {
        var lookup = _files.Open(target.Held, temp.Name, Use.Look, out var seen);
        seen?.Dispose();
        return lookup.Kind == FsKind.NotFound ? null : temp.Name;
    }

    // Cleaning up after a fault can fail the same way; then the file is told as left.
    private string? TryRemove(Folder target, Temp temp)
    {
        try { return Remove(target, temp); }
        catch (Exception) { return temp.Elsewhere ?? temp.Name; }
    }

    /// <summary>
    /// Removes the temporary file of a copy that did not finish, only when it is the file that was seen being made.
    /// Gives its name when something may be left.
    /// </summary>
    private string? Remove(Folder target, Temp temp)
    {
        temp.Held?.Dispose();
        temp.Held = null;
        // Outside the held folder nothing is touched; where it went is told, whether or not anything stayed there.
        if (temp.Elsewhere is not null) return temp.Elsewhere;
        if (!temp.MayExist) return null;
        // A lost object tells us nothing about the current occupant of its name. Only report it.
        if (temp.Made is null || !temp.Made.Id.IsKnown && temp.Original is null) return LeftByName(target, temp);
        foreach (var use in (ReadOnlySpan<Use>)[Use.TempAttributes, Use.ChangeFile])
        {
            var error = OpenTemp(target, temp, use, out var item);
            // As when it was finished, a scanner can hold it. A cancel is not looked at: it is why this is removed.
            for (var tries = 1; error.Kind == FsKind.InUse && tries < 5; tries++)
            {
                Thread.Sleep(100);
                error = OpenTemp(target, temp, use, out item);
            }
            if (error.Kind == FsKind.NotFound) return temp.Made.Id.IsKnown ? null : LeftByName(target, temp);
            if (!error.Ok) return temp.Name;
            using (item)
            {
                if (!_files.Stamp(item!, out var found).Ok || !Ours(temp, item!, found!)) return temp.Name;
                // An extra stream belongs to somebody else, even on the file we made. Check again on the
                // delete handle because clearing the read-only attribute used a different handle.
                if (!_files.Streams(item!, out var streams).Ok) return temp.Name;
                if ((temp.CheckedStreams is not null || streams.Count != 0)
                    && !SameStreams(streams, temp.CheckedStreams ?? temp.ExpectedStreams)) return temp.Name;
                // A read-only file cannot be deleted.
                if (use == Use.TempAttributes && (found!.Attributes & FileAttributes.ReadOnly) != 0
                    && !_files.SetBasic(item!, FileAttributes.Normal, 0).Ok) return temp.Name;
                if (use == Use.ChangeFile && !_files.Delete(item!).Ok) return temp.Name;
            }
        }
        return null;
    }
}

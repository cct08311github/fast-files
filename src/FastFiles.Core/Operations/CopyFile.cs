namespace FastFiles.Core.Operations;

// Copying a file: into a temporary file in the target folder, checked and flushed, and only then given its name.
public sealed partial class FileOperations
{
    // Offline, or only in a cloud: reading it would fetch it, which is not handled yet.
    private const FileAttributes OnlineOnly = FileAttributes.Offline | (FileAttributes)0x0044_0000;
    private const long TwoSeconds = 2 * TimeSpan.TicksPerSecond; // The coarsest time of last write, that of FAT.

    private static Reason Uncopyable(SelectedItem listed) =>
        (listed.Attributes & OnlineOnly) != 0 ? Reason.OnlineOnly
        : (listed.Attributes & FileAttributes.Directory) != 0 ? Reason.NotSupported
        : Reason.None;

    // Without a time of writing a change of the source could go unseen and the copy could not be checked. Refusing says
    // so; a copy with whatever time Windows would give it would look checked.
    private static void HasTime(ItemStamp stamp)
    {
        if (stamp.Modified == 0) throw Refuse(Reason.NoValidTime);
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
        var keeps = KeepsStreams(target);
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
                try { (item, stamp) = Chosen(source, listed, Use.Read); }
                catch (Halt halt) when (halt.Reason == Reason.InUse)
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
                    var conflict = InTheWay(target, listed.Name, stamp);
                    if (stamp.Links > 1) warnings.Add(new(WarningKind.HardLinked, number));
                    if (keeps != true && StreamsOf(item, listed.Name, source.OnServer).Count > 0)
                        warnings.Add(new(WarningKind.LosesStreams, number));
                    if (elsewhere) warnings.Add(new(WarningKind.OpenElsewhere, number));
                    items.Add(new PlannedItem(number, listed.Name, stamp, conflict, Reason.None));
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
        ItemStamp source, ItemStamp copy)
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
    internal static bool MayRemoveSourceAfterCopy(Writers writers, RemovalProof proof, ItemStamp source, ItemStamp copy)
    {
        ArgumentNullException.ThrowIfNull(proof);
        return writers.Doubt == Reason.None && proof.IsFor(source, copy);
    }

    /// <summary>The temporary file of one copy, as far as it came.</summary>
    private sealed class Temp(string name)
    {
        public string Name { get; } = name;
        /// <summary>True from the moment the copy may have made the file.</summary>
        public bool MayExist;
        /// <summary>Which file it is, as soon as that was seen. Only that file is ever removed.</summary>
        public ItemStamp? Made;
        /// <summary>Where the copy went when that was not the target folder.</summary>
        public string? Elsewhere;
        public IHeld? Held;
    }

    private sealed class Watch(ItemStamp expected, Temp temp, Run run, int number) : ICopyWatch
    {
        public bool SourceDiffers;

        public bool Started(ItemStamp source, ItemStamp copy, string copyPath, string folder)
        {
            temp.Made ??= copy;
            // The second line behind the anchor: the copy was opened by a path, and that must have led into the folder
            // that is held, whatever the path says by now.
            if (!IsDirectlyIn(copyPath, folder)) temp.Elsewhere = copyPath;
            return temp.Elsewhere is null && StreamStarted(source);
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
        if (planned.Conflict is not null) return Answered(run, planned);
        var request = run.Plan.Request;
        var listed = Listed(request, planned);
        if (Uncopyable(listed) is var why and not Reason.None) throw Refuse(why);
        var source = SourceOf(run);
        var target = TargetOf(run);
        CopyPlaces(source, target);
        IHeld item;
        ItemStamp stamp;
        var sharing = default(FsError);
        try { (item, stamp) = Chosen(source, listed, Use.Read, planned.Source); }
        // Another program has it open: it may be copied, and the copy is thrown away if it changes meanwhile. A write
        // in place need not change the time until that program closes the file, so the copy is never a plain "done".
        catch (Halt halt) when (halt.Reason == Reason.InUse)
        {
            (item, stamp) = Chosen(source, listed, Use.ReadShared, planned.Source);
            sharing = new(FsKind.InUse, halt.Code);
        }
        var doubt = Writers.From(sharing).Doubt;
        using (item)
        {
            if (stamp.IsLink) throw Refuse(Reason.UnsupportedLink);
            StillLocal(stamp);
            HasTime(stamp);
            if (Taken(target, listed.Name) is not null) throw Refuse(Reason.NameTaken);
            var keeps = run.Streams ??= KeepsStreams(target);
            var streams = StreamsOf(item, listed.Name, source.OnServer);
            if (keeps != true && streams.Count > 0 && !run.Answers.Confirms(Confirmed.LosesStreams)) throw Refuse(Reason.NotConfirmed);

            var temp = new Temp($"~ff-{Guid.NewGuid():N}.tmp");
            var record = Record(run.Plan.Id, planned.Number, source, target, listed.Name, listed.Name, stamp) with { TempName = temp.Name };
            // A path is made from the target folder only while something in it keeps it from becoming a junction.
            Anchored(run, target);
            // The name is on record before there is a file of that name.
            Log(run.Now, record, JournalStep.Intended);
            try
            {
                Fill(run, source, target, item, stamp, temp, listed.Name, planned.Number);
                Check(source, target, item, stamp, temp, listed.Name, keeps switch { true => streams, false => [], null => null });
                Cancelled(run);
                Log(run.Now, record, JournalStep.TempComplete);
                Commit(run.Now, record, temp.Held!, target, false, listed.Name, temp.Made!.Id);
                run.Bytes += stamp.Size;
                run.Files++;
                run.FromServer |= source.OnServer || stamp.Id.OnServer;
                // A copy is not offered to be taken back.
                return Done(run.Now, planned.Number, record, OperationKind.Copy, temp.Held!, doubt) with { Undo = null };
            }
            catch (Exception e)
            {
                var result = e is Halt halt
                    ? new ItemResult(planned.Number, halt.Outcome, halt.Reason, halt.Code, null)
                    : Faulted(run.Now, planned.Number, e);
                // After a rename whose answer was lost the file may already have its name, so nothing is touched.
                return result with { TempLeft = result.Outcome == Outcome.Unknown ? temp.Name : TryRemove(target, temp) };
            }
            finally
            {
                temp.Held?.Dispose();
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
        int number)
    {
        StillThatFolder(target);
        Cancelled(run);
        var watch = new Watch(stamp, temp, run, number);
        temp.MayExist = true;
        // The copy can be silent for long, and can then not be stopped before it speaks or returns. So the start is told,
        // and so is a cancel as soon as it is asked for.
        run.Sofar = run.Bytes;
        run.Report(run.Sofar, number, OperationPhase.Copying);
        FsError error;
        using (run.Stop.Register(() => run.Report(run.Sofar, number, OperationPhase.Cancelling)))
            error = _files.Copy(source.Held, name, target.Held, temp.Name, watch);
        // A name that was taken is not ours, whatever it is. A server can find its own file there when it sends the
        // request again, so there it is looked at; only the file that was seen being made is removed.
        if (error.Kind == FsKind.NameTaken && !target.OnServer) temp.MayExist = false;
        if (temp.Elsewhere is not null) throw Refuse(Reason.TargetChanged);
        if (watch.SourceDiffers) throw new Halt(Outcome.Failed, Reason.SourceChanged);
        Cancelled(run);
        if (!error.Ok) throw Fail(error, name, target.OnServer);
        // Without the callback it was never seen which file was made and where, so nothing is taken for the copy.
        if (temp.Made is null) throw new Halt(Outcome.Failed, Reason.SystemError);
        Open(target, stamp, temp);
    }

    // The numbers must be those that were seen. Where they are not complete, what tells the file apart is its name:
    // 128 random bits that this copy made and that never take a name that is there.
    private static bool Ours(Temp temp, ItemStamp found) =>
        !found.IsFolder && !found.IsLink && temp.Made is { } made && made.Id.Equals(found.Id);

    /// <summary>
    /// Opens the finished copy to set, flush and rename it. A copy of a read-only file is read-only and could not be
    /// opened to be written through, so that is cleared first; any other copy is opened at once.
    /// </summary>
    private void Open(Folder target, ItemStamp source, Temp temp)
    {
        var error = (source.Attributes & FileAttributes.ReadOnly) != 0
            ? new FsError(FsKind.AccessDenied) : OpenToFinish(target, temp);
        if (error.Kind == FsKind.AccessDenied)
        {
            ClearReadOnly(target, temp);
            error = OpenToFinish(target, temp);
        }
        if (!error.Ok) throw Fail(error, temp.Name, target.OnServer, Reason.TargetChanged);
        if (!Ours(temp, Read(temp.Held!, temp.Name, target.OnServer, Reason.TargetChanged))) throw Refuse(Reason.TargetChanged);
    }

    // A scanner for viruses can hold a new file for a moment.
    private FsError OpenToFinish(Folder target, Temp temp)
    {
        for (var tries = 1; ; tries++)
        {
            var error = _files.Open(target.Held, temp.Name, Use.Finish, out temp.Held);
            if (error.Kind != FsKind.InUse || tries == 20) return error;
            Thread.Sleep(100);
        }
    }

    private void ClearReadOnly(Folder target, Temp temp)
    {
        var error = _files.Open(target.Held, temp.Name, Use.Attributes, out var item);
        if (!error.Ok) throw Fail(error, temp.Name, target.OnServer, Reason.TargetChanged);
        using (item)
        {
            var found = Read(item!, temp.Name, target.OnServer, Reason.TargetChanged);
            if (!Ours(temp, found)) throw Refuse(Reason.TargetChanged);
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
        IReadOnlyList<NamedStream>? streams)
    {
        var copied = StreamsOf(temp.Held!, temp.Name, target.OnServer);
        Must(_files.SetBasic(temp.Held!, stamp.Attributes, stamp.Modified), temp.Name, target.OnServer);
        Must(_files.Flush(temp.Held!), temp.Name, target.OnServer);
        var written = Read(temp.Held!, temp.Name, target.OnServer, Reason.TargetChanged);
        // The source first: when it changed, that is why the copy does not fit.
        var now = Read(item, "", source.OnServer);
        // By the name too: a file that is open elsewhere could have given its name to another, which was then copied.
        if (!Unchanged(now, stamp) || now.Changed != stamp.Changed || Taken(source, name) is not { } named
            || !Unchanged(named, stamp)) throw new Halt(Outcome.Failed, Reason.SourceChanged);
        // Without knowing whether the volume keeps streams there is nothing to expect; the user has agreed to their loss.
        if (streams is not null
            && !copied.OrderBy(s => s.Name, StringComparer.Ordinal).SequenceEqual(streams.OrderBy(s => s.Name, StringComparer.Ordinal)))
            throw new Halt(Outcome.Failed, Reason.CannotKeepStreams);
        if (written.Size != stamp.Size || Math.Abs(written.Modified - stamp.Modified) > TwoSeconds)
            throw new Halt(Outcome.Failed, Reason.SystemError);
        StillThatFolder(source, Reason.SourceChanged);
        StillThatFolder(target);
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
        foreach (var use in (ReadOnlySpan<Use>)[Use.Attributes, Use.ChangeFile])
        {
            var error = _files.Open(target.Held, temp.Name, use, out var item);
            if (error.Kind == FsKind.NotFound) return null;
            if (!error.Ok) return temp.Name;
            using (item)
            {
                if (!_files.Stamp(item!, out var found).Ok || !Ours(temp, found!)) return temp.Name;
                // A read-only file cannot be deleted.
                if (use == Use.Attributes && (found!.Attributes & FileAttributes.ReadOnly) != 0
                    && !_files.SetBasic(item!, FileAttributes.Normal, 0).Ok) return temp.Name;
                if (use == Use.ChangeFile && !_files.Delete(item!).Ok) return temp.Name;
            }
        }
        return null;
    }
}

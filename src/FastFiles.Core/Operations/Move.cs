namespace FastFiles.Core.Operations;

// Moving within one volume, which is a rename into another folder. Across volumes is not built.
public sealed partial class FileOperations
{
    private static SelectedItem Listed(OperationRequest request, PlannedItem item) => request.Items!.Items[item.Number];

    private Conflict? InTheWay(Folder folder, string name, ItemStamp source)
    {
        if (Taken(folder, name, true, out var actual) is not { } other) return null;
        // Overwriting is not built. Without identities it is refused for good, and keeping both is what to offer.
        return new Conflict(other, false, source.Id.IsKnown && other.Id.IsKnown ? Reason.NotSupported : Reason.UnknownIdentity)
        { ExistingName = actual, DetailsUnavailable = ReferenceEquals(other, NoStamp) };
    }

    /// <summary>What a planned conflict comes to. Nothing is replaced, whatever was answered.</summary>
    private static ItemResult Answered(Run run, PlannedItem item) => run.Answers.For(item.Number) switch
    {
        ConflictChoice.Unanswered => new(item.Number, Outcome.Skipped, Reason.NoAnswer, 0, null),
        ConflictChoice.Skip => new(item.Number, Outcome.Skipped, Reason.None, 0, null),
        ConflictChoice.Overwrite => new(item.Number, Outcome.Refused, item.Conflict!.WhyNot, 0, null),
        _ => new(item.Number, Outcome.Refused, Reason.NotSupported, 0, null),
    };

    // Two different volumes by their numbers; a server can number one disk twice, so there Windows is left to say so.
    private static bool SurelyApart(Folder a, Folder b) =>
        a.Ref.Id.IsKnown && b.Ref.Id.IsKnown && !a.OnServer && !b.OnServer && a.Ref.Id.Volume != b.Ref.Id.Volume;

    private static bool Below(string path, string folder) =>
        path.StartsWith(folder.TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A folder into itself: the target is the folder, or lies below it by its path or by the identity of a folder on
    /// its way. Windows refuses the move too; this refuses before anything is tried.
    /// </summary>
    private bool IntoItself(IHeld item, ItemStamp stamp, Folder target)
    {
        if (!stamp.IsFolder || stamp.IsLink) return false;
        if (stamp.Id.IsSameAs(target.Ref.Id)) return true;
        var asked = _files.FinalPath(item, out var own);
        if (!asked.Ok) throw Fail(asked, "", target.OnServer);
        var path = target.Ref.FinalPath;
        if (path.Equals(own, StringComparison.OrdinalIgnoreCase) || Below(path, own)) return true;
        for (var at = path.TrimEnd('\\').LastIndexOf('\\'); at > 4; at = path.LastIndexOf('\\', at - 1))
        {
            // The separator stays, which the root of a volume needs. Above a share there is nothing to look at.
            if (_files.LookAt(path[..(at + 1)], out var above).Ok && stamp.Id.IsSameAs(above!.Id)) return true;
        }
        return false;
    }

    private void Movable(Folder source, Folder target)
    {
        if (source.Ref.Id.IsSameAs(target.Ref.Id)
            || source.Ref.FinalPath.Equals(target.Ref.FinalPath, StringComparison.OrdinalIgnoreCase))
            throw Refuse(Reason.SameFile);
        // A move across volumes, when it is built, copies and then removes: see MayRemoveSourceAfterCopy before it opens a source.
        if (SurelyApart(source, target)) throw Refuse(Reason.OtherVolume);
    }

    private bool KeepsOldPermissions(IHeld item, ItemStamp stamp, AccessList? target, Account? me) =>
        AccessList.MayKeepMore(_files.ReadAccess(item), target, stamp.IsFolder, me);

    // Many items inherit the same list, so two lists that were just judged are not judged again.
    private bool DueNow(Run run, IHeld item, ItemStamp stamp, AccessList? target)
    {
        var own = _files.ReadAccess(item);
        if (run.Judged is { } last && last.IsFolder == stamp.IsFolder && last.Target.SameAs(target) && last.Item.SameAs(own))
            return last.More;
        var more = AccessList.MayKeepMore(own, target, stamp.IsFolder, run.Rights.Me);
        if (own is not null && target is not null) run.Judged = (target, own, stamp.IsFolder, more);
        return more;
    }

    private void PlanMove(OperationRequest request, List<PlannedItem> items, List<Warning> warnings, ref FolderRef? sourceRef,
        ref FolderRef? targetRef, CancellationToken stop)
    {
        var chosen = request.Items?.Items ?? throw Refuse(Reason.NothingSelected);
        using var source = HoldSource(request.Items.Folder);
        using var target = Hold(request.TargetFolder);
        (sourceRef, targetRef) = (source.Ref, target.Ref);
        Movable(source, target);
        // Once for all items, which may be very many.
        var (there, me) = (_files.ReadAccess(target.Held), _files.CurrentUser());
        for (var number = 0; number < chosen.Count; number++)
        {
            stop.ThrowIfCancellationRequested();
            var listed = chosen[number];
            try
            {
                var (item, stamp) = Chosen(source, listed, Use.Look);
                using (item)
                {
                    if (IntoItself(item, stamp, target)) throw Refuse(Reason.IntoItself);
                    var conflict = InTheWay(target, listed.Name, stamp);
                    if (KeepsOldPermissions(item, stamp, there, me)) warnings.Add(new(WarningKind.KeepsOldPermissions, number));
                    items.Add(new PlannedItem(number, listed.Name, stamp, conflict, Reason.None));
                }
            }
            catch (Halt halt) { items.Add(new PlannedItem(number, listed.Name, NoStamp, null, halt.Reason)); }
        }
    }

    private ItemResult Move(Run run, PlannedItem planned)
    {
        if (planned.Conflict is not null && !KeepingBoth(run, planned)) return Answered(run, planned);
        var request = run.Plan.Request;
        var listed = Listed(request, planned);
        var source = SourceOf(run);
        var target = TargetOf(run);
        Movable(source, target);
        var (item, stamp) = Chosen(source, listed, ToChange(listed), planned.Source);
        using (item)
        {
            if (IntoItself(item, stamp, target)) throw Refuse(Reason.IntoItself);
            var destination = DestinationName(run, planned, target, listed.Name);
            // Looked at again, so that a warning that became due since the question is not passed over: the list of the
            // target before every item, because it can change while a long run goes on.
            var there = _files.ReadAccess(target.Held);
            if (!run.Rights.Asked) run.Rights = (there, _files.CurrentUser(), true);
            if ((run.KeptPermissions.Contains(planned.Number) || DueNow(run, item, stamp, there))
                && !run.Answers.ConfirmsFor(planned.Number, Confirmed.KeepsOldPermissions))
                throw Refuse(Reason.NotConfirmed);
            var record = Record(run.Plan.Id, planned.Number, source, target, listed.Name, destination, stamp);
            // The anchor keeps the empty target from becoming a junction between the look at it and the rename.
            Anchored(run, target);
            Log(run.Now, record, JournalStep.Intended);
            StillThatFolder(target);
            if (!Unchanged(Read(item, listed.Name, source.OnServer), stamp)) throw Refuse(Reason.SourceChanged);
            if (planned.Conflict is not null) MustBeFree(target, destination, stamp);
            Cancelled(run);
            Commit(run.Now, record, item, target, true, destination, stamp.Id);
            MovedThere(target);
            return Done(run.Now, planned.Number, record, OperationKind.Move, item);
        }
    }
}

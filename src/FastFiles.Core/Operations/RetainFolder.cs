namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private static string ChildPath(Folder parent, string name) =>
        parent.Ref.FinalPath.TrimEnd('\\') + '\\' + name;

    private static bool SameDirectory(ItemStamp current, ItemStamp expected) =>
        current.Id.IsSameAs(expected.Id) && current.IsFolder && current.Created == expected.Created
        && current.ReparseTag == 0 && !current.Attributes.HasFlag(FileAttributes.ReparsePoint);

    // Use the handle for the change. A displayed name is useful only when we can verify it too.
    private ItemStamp VerifyLocation(Folder parent, IHeld folder, string name, ItemStamp expected)
    {
        StillThatFolder(parent);
        if (!parent.Ref.Id.IsKnown || !expected.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
        var asked = _files.NormalizedPath(folder, out var actual);
        if (!asked.Ok) throw Fail(asked, name, parent.OnServer);
        var stamp = Read(folder, name, parent.OnServer);
        if (!SameDirectory(stamp, expected) || actual != ChildPath(parent, name)
            || stamp.Id.Volume != parent.Ref.Id.Volume || stamp.Id.OnServer != parent.OnServer)
            throw Refuse(Reason.SourceChanged);
        return stamp;
    }

    // The change handle stays open. Ask for listing rights only here, on the same object.
    private void CheckEmpty(Folder parent, IHeld item, string name, ItemStamp expected)
    {
        var opened = _files.Open(parent.Held, name, Use.ListFolder, out var list);
        if (!opened.Ok) throw Fail(opened, name, parent.OnServer);
        using (list)
        {
            var current = Read(list!, name, parent.OnServer);
            if (!SameDirectory(current, expected) || !Untouched(current, expected)
                || current.Id.OnServer != parent.OnServer) throw Refuse(Reason.SourceChanged);
            var empty = _files.CheckEmpty(list!);
            if (empty.Kind == FsKind.NotEmpty) throw Refuse(Reason.SourceChanged);
            if (!empty.Ok) throw Fail(empty, name, parent.OnServer);
        }
        var asked = _files.Streams(item, out var streams);
        if (!asked.Ok) throw Fail(asked, name, parent.OnServer);
        if (streams.Count != 0) throw Refuse(Reason.SourceChanged);
    }

    // Another writer could add data even after both checks. A relative, non-replacing rename keeps all of it.
    private ItemResult RetainFolder(Step at, Guid id, Folder parent, string name, IHeld item, ItemStamp stamp,
        CancellationToken stop, bool recovering)
    {
        if (!stamp.Id.IsKnown || !parent.Ref.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
        if (!HasFolderTimes(stamp) || !stamp.IsFolder || stamp.ReparseTag != 0
            || stamp.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw Refuse(Reason.SourceChanged);
        var keep = FolderRetention.NameFor(id);
        if (OnlyCase(name, keep)) throw Refuse(Reason.SameFile);
        MustBeFree(parent, keep, stamp);
        var record = Record(id, 0, parent, parent, name, keep, stamp) with { RetainsFolder = true };
        Log(at, record, recovering ? JournalStep.Retaining : JournalStep.Intended);
        if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
        if (!Untouched(VerifyLocation(parent, item, name, stamp), stamp)) throw Refuse(Reason.SourceChanged);
        CheckEmpty(parent, item, name, stamp);
        if (!Untouched(VerifyLocation(parent, item, name, stamp), stamp)) throw Refuse(Reason.SourceChanged);
        if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);

        // Bind the return to the verified original identity even if we cannot reread the stamp after renaming.
        var restore = new UndoRecord(OperationKind.Rename, parent.Ref, parent.Ref, name, keep, stamp)
        {
            Issued = new(OperationKind.Rename, record, stamp)
        };
        at.Retention = new(ChildPath(parent, name), ChildPath(parent, keep), null);
        try { Commit(at, record, item, parent, false, keep, stamp.Id); }
        catch (Halt failure) when (failure.Outcome != Outcome.Unknown)
        {
            // A definite refusal leaves our folder in place. The other name could belong to somebody else.
            at.Retention = at.Retention with { ProposedPath = null };
            throw;
        }
        at.Retention = at.Retention with { Restore = restore };
        var written = TryLog(at, record, recovering ? JournalStep.Retained : JournalStep.Finished);
        return new(0, Outcome.Done, written ? Reason.None : Reason.JournalFailed, 0, null);
    }

    private ItemResult RecoverCreation(Run run, JournalRecord record, Folder parent, IHeld made, Halt failure)
    {
        // No cleanup by path. Keep the original error and leave the intent open if the location is uncertain.
        var unknown = new ItemResult(record.Number, Outcome.Unknown, failure.Reason, failure.Code, null);
        run.Now.Retention = new(ChildPath(parent, record.TargetName), null, null);
        if (failure.Reason is Reason.TargetChanged or Reason.ConnectionLost || run.Stop.IsCancellationRequested) return unknown;
        try
        {
            StillThatFolder(parent);
            var stamp = Read(made, record.TargetName, parent.OnServer);
            _ = VerifyLocation(parent, made, record.TargetName, stamp);
            RetainFolder(run.Now, record.Operation, parent, record.TargetName, made, stamp, run.Stop, recovering: true);
            return unknown with { Outcome = failure.Outcome };
        }
        catch (Halt) { return unknown; }
    }
}

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    /// <summary>
    /// Takes back one rename, move or new folder. Everything in the record is compared with what is there; what does not
    /// match is refused, never guessed. The record is not trusted for a path: the folders must be the ones it names.
    /// </summary>
    public OperationResult Undo(UndoRecord record, CancellationToken stop) =>
        RunUndo(record, stop) with { SubmittedUndo = record };

    private OperationResult RunUndo(UndoRecord record, CancellationToken stop)
    {
        var id = Guid.NewGuid();
        if (stop.IsCancellationRequested)
            return new(id, [new(0, Outcome.Cancelled, Reason.Cancelled, 0, null)]);
        if (record.Issued?.TryTake(record) != true)
            return new(id, [new(0, Outcome.Refused, Reason.SourceChanged, 0, null)]);

        ItemResult result;
        var at = new Step();
        try
        {
            if (record.Issued.RestoresTransfer)
            {
                var plan = PrepareVerifiedUndo(record, stop);
                id = plan.Id;
                var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());
                at.Changing = true; // Execute handles individual failures and writes its own journal.
                return Execute(plan, answers, null, stop);
            }
            result = TakeBack(at, id, record, stop);
        }
        catch (OperationCanceledException) when (record.Issued.RestoresTransfer && !at.Changing && stop.IsCancellationRequested)
        {
            result = new(0, Outcome.Cancelled, Reason.Cancelled, 0, null);
        }
        catch (Halt halt) { result = new(0, halt.Outcome, halt.Reason, halt.Code, null); }
        catch (Exception e) { result = Faulted(at, 0, e); }
        result = End(at, result, DiagnosticStage.Restoring);
        // Never retry a possible change or forget evidence of use. A name conflict can be resolved before restoring.
        if (!record.Issued.RestoresTransfer && !at.Changing
            && (result.Outcome == Outcome.Cancelled || result.Reason is Reason.InUse or Reason.JournalFailed
                || (record.Kind is OperationKind.Move or OperationKind.Rename) && result.Reason == Reason.NameTaken))
            record.Issued.AllowRetry();
        return new OperationResult(id, [result]);
    }

    // Windows marks a renamed file for backup, which can show only after the handle that renamed it is closed, so that
    // bit says nothing here. "Normal" only stands for no attribute at all.
    private const FileAttributes SetByRenaming = FileAttributes.Archive | FileAttributes.Normal;

    private static bool HasFolderTimes(ItemStamp stamp) =>
        stamp.Created > ItemStamp.Ticks(0) && stamp.Modified > ItemStamp.Ticks(0) && stamp.Changed > ItemStamp.Ticks(0);

    // A new folder can be taken back only while nothing has happened to it at all.
    private static bool Untouched(ItemStamp now, ItemStamp left) =>
        now.Created == left.Created && now.Modified == left.Modified && now.Changed == left.Changed;

    // For a folder only which one it is: its size and time change with what is in it, and going back loses nothing.
    private static bool AsLeft(ItemStamp now, ItemStamp left) =>
        now.Id.IsSameAs(left.Id) && now.Id.OnServer == left.Id.OnServer
        && now.IsFolder == left.IsFolder && now.ReparseTag == left.ReparseTag
        && (now.IsFolder || now.Size == left.Size && now.Created == left.Created && now.Modified == left.Modified
            && (now.Attributes & ~SetByRenaming) == (left.Attributes & ~SetByRenaming) && now.Links == left.Links);

    // A name can resolve to the same object through a different route. The user confirmed the
    // recorded locations. Recheck both handles even when the file system reports full identities.
    private void UndoParent(Folder folder, FolderRef expected, Reason gone)
    {
        var now = Read(folder.Held, "", folder.OnServer, gone);
        var asked = _files.NormalizedPath(folder.Held, out var path);
        if (!asked.Ok) throw Fail(asked, "", folder.OnServer, gone);
        if (!now.IsFolder || !now.IsOrdinary || !now.Id.IsSameAs(expected.Id)
            || now.Id.OnServer != expected.Id.OnServer || folder.OnServer != expected.Id.OnServer
            || path != expected.FinalPath || folder.Ref.FinalPath != expected.FinalPath)
            throw Refuse(gone);
    }

    private void CheckReturn(UndoRecord undo, Folder now, IHeld item, Folder? back)
    {
        UndoParent(now, undo.TargetFolder, Reason.SourceChanged);
        var asked = _files.NormalizedPath(item, out var path);
        if (!asked.Ok) throw Fail(asked, undo.TargetName, now.OnServer);
        var stamp = Read(item, undo.TargetName, now.OnServer);
        if (path != ChildPath(now, undo.TargetName) || !AsLeft(stamp, undo.Result)
            || stamp.Id.OnServer != now.OnServer) throw Refuse(Reason.SourceChanged);
        if (back is null) return;
        UndoParent(back, undo.SourceFolder, Reason.TargetChanged);
        // Consent to the forward move is never consent to broader access in the reverse direction.
        if (KeepsOldPermissions(item, stamp, _files.ReadAccess(back.Held), _files.CurrentUser()))
            throw Refuse(Reason.CannotKeepPermissions);
    }

    private ItemResult TakeBack(Step at, Guid id, UndoRecord undo, CancellationToken stop)
    {
        if (undo.Kind is not (OperationKind.Rename or OperationKind.Move or OperationKind.CreateFolder))
            throw Refuse(Reason.NotSupported);
        if (!SafeNames.IsOneName(undo.SourceName) || !SafeNames.IsOneName(undo.TargetName)) throw Refuse(Reason.InvalidName);
        if (!undo.Result.Id.IsKnown || !undo.SourceFolder.Id.IsKnown || !undo.TargetFolder.Id.IsKnown)
            throw Refuse(Reason.UnknownIdentity);
        if (undo.Kind != OperationKind.Move && !undo.SourceFolder.Id.Equals(undo.TargetFolder.Id))
            throw Refuse(Reason.TargetChanged);

        using var now = Hold(undo.TargetFolder.FinalPath, undo.TargetFolder);
        if (now.Ref.FinalPath != undo.TargetFolder.FinalPath || now.OnServer != undo.TargetFolder.Id.OnServer)
            throw Refuse(Reason.SourceChanged);
        var folderItself = undo.Result.IsFolder && !undo.Result.IsLink;
        var error = _files.Open(now.Held, undo.TargetName, folderItself ? Use.ChangeFolder : Use.ChangeFile, out var item);
        if (!error.Ok) throw Fail(error, undo.TargetName, now.OnServer);
        using (item)
        {
            var stamp = Read(item!, undo.TargetName, now.OnServer);
            if (!AsLeft(stamp, undo.Result)) throw Refuse(Reason.SourceChanged);
            using var back = undo.Kind == OperationKind.Move ? Hold(undo.SourceFolder.FinalPath, undo.SourceFolder) : null;
            if (undo.Kind == OperationKind.CreateFolder)
            {
                if (!folderItself || !Untouched(stamp, undo.Result)) throw Refuse(Reason.SourceChanged);
                return RetainFolder(at, id, now, undo.TargetName, item!, stamp, stop, recovering: false);
            }

            var record = Record(id, 0, now, back ?? now, undo.TargetName, undo.SourceName, stamp);
            if (undo.Issued!.RestoresFolder) VerifyLocation(now, item!, undo.TargetName, undo.Result);
            else CheckReturn(undo, now, item!, back);
            if (back is not null || !OnlyCase(undo.TargetName, undo.SourceName)) MustBeFree(back ?? now, undo.SourceName, stamp);
            Log(at, record, JournalStep.Intended);
            if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
            using var anchor = back is null ? null : Anchor(back, out _);
            if (undo.Issued.RestoresFolder)
            {
                VerifyLocation(now, item!, undo.TargetName, undo.Result);
                if (!AsLeft(Read(item!, undo.TargetName, now.OnServer), undo.Result)) throw Refuse(Reason.SourceChanged);
            }
            else CheckReturn(undo, now, item!, back);
            if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
            try { Commit(at, record, item!, back ?? now, back is not null, undo.SourceName, stamp.Id); }
            catch (Halt failure) when (undo.Issued.RestoresFolder && !now.OnServer
                && failure.Outcome is Outcome.Refused or Outcome.Failed && failure.Reason is Reason.NameTaken or Reason.InUse)
            {
                // The local rename explicitly did nothing. Resolve the conflict and retry with the same record.
                at.Changing = false;
                throw;
            }
            if (back is not null) MovedThere(back);
            // Taking back is not itself offered to be taken back.
            return Done(at, 0, record, undo.Kind, item!) with { Undo = null };
        }
    }
}

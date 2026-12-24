namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    /// <summary>
    /// Takes back one rename, move or new folder. Everything in the record is compared with what is there; what does not
    /// match is refused, never guessed. The record is not trusted for a path: the folders must be the ones it names.
    /// </summary>
    public OperationResult Undo(UndoRecord record, CancellationToken stop)
    {
        var id = Guid.NewGuid();
        ItemResult result;
        var at = new Step();
        try
        {
            result = stop.IsCancellationRequested ? new(0, Outcome.Cancelled, Reason.Cancelled, 0, null) : TakeBack(at, id, record);
        }
        catch (Halt halt) { result = new(0, halt.Outcome, halt.Reason, halt.Code, null); }
        catch (Exception e) { result = Faulted(at, 0, e); }
        End(at, result.Outcome);
        return new OperationResult(id, [result]);
    }

    // Windows marks a renamed file for backup, which can show only after the handle that renamed it is closed, so that
    // bit says nothing here. "Normal" only stands for no attribute at all.
    private const FileAttributes SetByRenaming = FileAttributes.Archive | FileAttributes.Normal;

    // Removing a new folder is only right while nothing has happened to it at all.
    private static bool Untouched(ItemStamp now, ItemStamp left) => now.Created == left.Created && now.Changed == left.Changed;

    // For a folder only which one it is: its size and time change with what is in it, and going back loses nothing.
    private static bool AsLeft(ItemStamp now, ItemStamp left) =>
        now.Id.IsSameAs(left.Id) && now.IsFolder == left.IsFolder && now.ReparseTag == left.ReparseTag
        && (now.IsFolder || now.Size == left.Size && now.Modified == left.Modified
            && (now.Attributes & ~SetByRenaming) == (left.Attributes & ~SetByRenaming) && now.Links == left.Links);

    private ItemResult TakeBack(Step at, Guid id, UndoRecord undo)
    {
        if (undo.Kind is not (OperationKind.Rename or OperationKind.Move or OperationKind.CreateFolder))
            throw Refuse(Reason.NotSupported);
        if (!SafeNames.IsOneName(undo.SourceName) || !SafeNames.IsOneName(undo.TargetName)) throw Refuse(Reason.InvalidName);
        if (!undo.Result.Id.IsKnown || !undo.SourceFolder.Id.IsKnown || !undo.TargetFolder.Id.IsKnown)
            throw Refuse(Reason.UnknownIdentity);
        if (undo.Kind != OperationKind.Move && !undo.SourceFolder.Id.Equals(undo.TargetFolder.Id))
            throw Refuse(Reason.TargetChanged);

        using var now = Hold(undo.TargetFolder.FinalPath, undo.TargetFolder);
        var folderItself = undo.Result.IsFolder && !undo.Result.IsLink;
        var error = _files.Open(now.Held, undo.TargetName, folderItself ? Use.ChangeFolder : Use.ChangeFile, out var item);
        if (!error.Ok) throw Fail(error, undo.TargetName, now.OnServer);
        using (item)
        {
            var stamp = Read(item!, undo.TargetName, now.OnServer);
            if (!AsLeft(stamp, undo.Result)) throw Refuse(Reason.SourceChanged);
            using var back = undo.Kind == OperationKind.Move ? Hold(undo.SourceFolder.FinalPath, undo.SourceFolder) : null;
            var record = Record(id, 0, now, back ?? now, undo.TargetName, undo.SourceName, stamp);

            if (undo.Kind == OperationKind.CreateFolder)
            {
                if (!folderItself || !Untouched(stamp, undo.Result)) throw Refuse(Reason.SourceChanged);
                Log(at, record, JournalStep.Intended);
                at.Changing = true;
                // Windows refuses to delete a folder that has something in it.
                var refused = _files.Delete(item!);
                if (!refused.Ok)
                {
                    // Something was put in it since it was made. A share may not have shown that by the times yet, and
                    // the user is told the same either way.
                    if (refused.Kind == FsKind.NotEmpty) throw Refuse(Reason.SourceChanged);
                    if (MayHaveHappened(refused, now.OnServer))
                        throw new Halt(Outcome.Unknown, Why(refused, undo.TargetName, now.OnServer), refused.Code);
                    throw Fail(refused, undo.TargetName, now.OnServer);
                }
                return new(0, Outcome.Done, TryLog(at, record, JournalStep.Finished) ? Reason.None : Reason.JournalFailed, 0, null);
            }

            if (back is not null || !OnlyCase(undo.TargetName, undo.SourceName)) MustBeFree(back ?? now, undo.SourceName, stamp);
            Log(at, record, JournalStep.Intended);
            using var anchor = back is null ? null : Anchor(back, out _);
            if (back is not null) StillThatFolder(back);
            if (!AsLeft(Read(item!, undo.TargetName, now.OnServer), undo.Result)) throw Refuse(Reason.SourceChanged);
            Commit(at, record, item!, back ?? now, back is not null, undo.SourceName, stamp.Id);
            if (back is not null) MovedThere(back);
            // Taking back is not itself offered to be taken back.
            return Done(at, 0, record, undo.Kind, item!) with { Undo = null };
        }
    }
}

namespace FastFiles.Core.Operations;

// Rename and new folder.
public sealed partial class FileOperations
{
    private static SelectedItem OneItem(OperationRequest request) =>
        request.Items is { Items.Count: 1 } chosen ? chosen.Items[0] : throw Refuse(Reason.NothingSelected);

    private static string NewName(OperationRequest request) =>
        request.NewName is { } name && SafeNames.IsNewName(name) ? name : throw Refuse(Reason.InvalidName);

    // Only the case of the letters differs, so what has the name is the item itself.
    private static bool OnlyCase(string from, string to) => string.Equals(from, to, StringComparison.OrdinalIgnoreCase);

    // Also when the name belongs to another link of the same file: renaming onto that would take a name away, even
    // without replace.
    private void MustBeFree(Folder folder, string name, ItemStamp mine)
    {
        if (Taken(folder, name) is { } other)
            throw Refuse(other.Id.IsSameAs(mine.Id) ? Reason.SameFile : Reason.NameTaken);
    }

    private void PlanRename(OperationRequest request, List<PlannedItem> items, ref FolderRef? source)
    {
        var listed = OneItem(request);
        var name = NewName(request);
        using var folder = HoldSource(request.Items!.Folder);
        source = folder.Ref;
        var (item, stamp) = Chosen(folder, listed, Use.Look);
        using (item)
        {
            if (!OnlyCase(listed.Name, name)) MustBeFree(folder, name, stamp);
            items.Add(new PlannedItem(0, listed.Name, stamp, null, Reason.None));
        }
    }

    private ItemResult Rename(Run run, PlannedItem planned, HeldRenames? batch)
    {
        if (batch is not null)
        {
            var target = planned.RenameTo!;
            CheckRename(batch, planned, changing: true);
            Cancelled(run);
            run.Now.AlternateName = target;
            return RenameHeld(run, planned, batch.Parent, batch.Files[planned.Number], planned.Source, target, batch);
        }
        var request = run.Plan.Request;
        var listed = OneItem(request);
        var name = NewName(request);
        using var folder = HoldSource(request.Items!.Folder, run.Plan.SourceFolder);
        var (item, stamp) = Chosen(folder, listed, ToChange(listed), planned.Source);
        using (item)
        {
            if (listed.Name == name) return new ItemResult(planned.Number, Outcome.Skipped, Reason.None, 0, null);
            if (!OnlyCase(listed.Name, name)) MustBeFree(folder, name, stamp);
            return RenameHeld(run, planned, folder, item, stamp, name, null);
        }
    }

    private ItemResult RenameHeld(Run run, PlannedItem planned, Folder folder, IHeld item, ItemStamp stamp,
        string name, HeldRenames? batch)
    {
        var record = Record(run.Plan.Id, planned.Number, folder, folder, planned.RelativePath, name, stamp);
        Log(run.Now, record, JournalStep.Intended);
        if (batch is not null)
        {
            Cancelled(run);
            CheckRename(batch, planned, changing: true);
        }
        else if (!Unchanged(Read(item, planned.RelativePath, folder.OnServer), stamp)) throw Refuse(Reason.SourceChanged);
        Cancelled(run);
        Commit(run.Now, record, item, folder, false, name, stamp.Id);
        return Done(run.Now, planned.Number, record, OperationKind.Rename, item,
            after: batch is null ? null : AfterRename(batch, planned));
    }

    private void PlanCreate(OperationRequest request, List<PlannedItem> items, ref FolderRef? target)
    {
        var name = NewName(request);
        using var parent = Hold(request.TargetFolder);
        target = parent.Ref;
        if (Taken(parent, name) is not null) throw Refuse(Reason.NameTaken);
        items.Add(new PlannedItem(0, name, NoStamp with { Attributes = FileAttributes.Directory }, null, Reason.None));
    }

    private ItemResult Create(Run run, PlannedItem planned)
    {
        var name = NewName(run.Plan.Request);
        using var parent = Hold(run.Plan.Request.TargetFolder, run.Plan.TargetFolder);
        var record = Record(run.Plan.Id, planned.Number, parent, parent, name, name, planned.Source);
        Log(run.Now, record, JournalStep.Intended);
        StillThatFolder(parent);
        Cancelled(run);
        run.Now.Changing = true;
        var error = _files.CreateFolder(parent.Held, name, out var made);
        if (!error.Ok)
        {
            // A new folder has no identity to know it by, so a server that finds the name taken may have made it itself.
            if (MayHaveHappened(error, parent.OnServer) || error.Kind == FsKind.NameTaken && parent.OnServer)
                throw new Halt(Outcome.Unknown, Why(error, name, parent.OnServer, Reason.TargetChanged), error.Code);
            throw Fail(error, name, parent.OnServer, Reason.TargetChanged);
        }
        using (made)
        {
            try
            {
                // Now it is not empty and stays what it is; this tells whether the new folder is where it was meant.
                StillThatFolder(parent);
            }
            catch (Halt halt)
            {
                return RecoverCreation(run, record, parent, made!, halt);
            }
            return Done(run.Now, planned.Number, record, OperationKind.CreateFolder, made!);
        }
    }
}

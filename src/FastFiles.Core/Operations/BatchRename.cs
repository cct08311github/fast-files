using System.Collections.Immutable;

namespace FastFiles.Core.Operations;

/// <summary>One explicit choice in selection order. A rule or a suggested name is never an answer.</summary>
public readonly record struct RenamePair(string SourceName, string TargetName);

// Only the source spelling may appear, exactly once. Keep no unrelated names, even in a large directory.
internal sealed class RenameNames
{
    private readonly Dictionary<string, (string? Source, bool Seen)> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private int _remaining;

    internal RenameNames(ImmutableArray<PlannedItem> items)
    {
        _remaining = items.Length;
        foreach (var item in items)
        {
            _reserved.Add(item.RelativePath, (item.RelativePath, false));
            _reserved.TryAdd(item.RenameTo!, default); // A case-only target already has the source slot.
        }
    }

    internal Reason Problem { get; private set; }
    internal bool Complete => _remaining == 0 && Problem == Reason.None;

    internal bool Observe(ReadOnlySpan<char> name)
    {
        if (!_reserved.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out var slot)) return true;
        if (slot.Source is not { } source) { Problem = Reason.NameTaken; return false; }
        if (slot.Seen || !name.SequenceEqual(source)) { Problem = Reason.CaseTwin; return false; }
        _reserved[source] = (source, true);
        _remaining--;
        return true;
    }
}

public sealed partial class FileOperations
{
    public const int BatchRenameLimit = 1024;

    /// <summary>Read only. Confirm the exact pairs in the returned plan once with Answers.ForPlan.</summary>
    public OperationPlan PrepareBatchRename(Selection selection, IReadOnlyList<RenamePair> names, CancellationToken stop)
    {
        var request = new OperationRequest(OperationKind.Rename, selection, null, null);
        var restored = true;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (selection is null) throw Refuse(Reason.NothingSelected);
            if (selection.Drop is not null || selection.RestoreName is not null || _drop is not null)
                throw Refuse(Reason.NotSupported);
            if (selection.Items.Count < 2) throw Refuse(Reason.NothingSelected);
            if (selection.Items.Count > BatchRenameLimit || !PreviewFile.LocalPath(selection.Folder))
                throw Refuse(Reason.NotSupported);
            if (!selection.FullListing || selection.SaysLeftOut is not null) throw Refuse(Reason.IncompleteListing);
            var targets = RenameTargets(selection, names, stop);
            var plan = _files.WithRenameFolder(selection.Folder, stop, files =>
            {
                var engine = new FileOperations(files, _journal, _clock, _reports);
                using var batch = engine.OpenRenames(selection, targets, null, stop);
                // Renames transfer no bytes. Report rows, without summing the logical sizes of sparse files.
                return new OperationPlan(Guid.NewGuid(), request, batch.Items, batch.Items.Length, 0,
                    ImmutableArray<Warning>.Empty)
                {
                    SourceFolder = batch.Parent.Ref, RenameOwner = this,
                }.Issue();
            }, out restored);
            stop.ThrowIfCancellationRequested();
            return restored && plan is not null ? plan : Refused(Reason.NotSupported);
        }
        catch (Halt halt)
        {
            stop.ThrowIfCancellationRequested();
            if (halt.Code != 0) _reports?.Report(DiagnosticStage.Planning, code: halt.Code);
            return Refused(halt.Reason);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            stop.ThrowIfCancellationRequested();
            _reports?.Report(DiagnosticStage.Planning, error);
            return Refused(Reason.SystemError);
        }
        finally
        {
            if (!restored) _reports?.Report(DiagnosticStage.Planning);
        }

        OperationPlan Refused(Reason reason)
        {
            var items = selection is { Items.Count: > 0 }
                ? selection.Items.Select((i, n) => new PlannedItem(n, i.Name, NoStamp, null, reason)).ToImmutableArray()
                : [new PlannedItem(0, "", NoStamp, null, reason)];
            return new OperationPlan(Guid.NewGuid(), request, items, 0, 0, ImmutableArray<Warning>.Empty)
                { RenameOwner = this }.Issue();
        }
    }

    private static string[] RenameTargets(Selection selection, IReadOnlyList<RenamePair> names, CancellationToken stop)
    {
        var count = selection.Items.Count;
        if (names is null || names.Count != count) throw Refuse(Reason.NothingSelected);
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new string[count];
        for (var i = 0; i < count; i++)
        {
            stop.ThrowIfCancellationRequested();
            var listed = selection.Items[i];
            if (listed.HasCaseTwin || !sources.Add(listed.Name)) throw Refuse(Reason.CaseTwin);
            if ((listed.Attributes & FileAttributes.Directory) != 0 || !PreviewFile.Ordinary(listed.Attributes))
                throw Refuse(Reason.NotSupported);
            var (source, target) = names[i]; // Read each caller-owned row only once.
            if (source != listed.Name) throw Refuse(Reason.SourceChanged);
            if (target is null || source == target || !SafeNames.IsNewName(source) || !SafeNames.IsNewName(target)
                || SafeNames.IsProgram(target) && !SafeNames.IsProgram(source)) throw Refuse(Reason.InvalidName);
            if (!destinations.Add(target)) throw Refuse(Reason.NameTaken);
            targets[i] = target;
        }
        // Never use another selected name, even if its owner would already have moved away.
        for (var i = 0; i < count; i++)
            if (sources.Contains(targets[i]) && !OnlyCase(selection.Items[i].Name, targets[i])) throw Refuse(Reason.NameTaken);
        return targets;
    }

    private sealed class HeldRenames(Folder parent, int count) : IDisposable
    {
        internal Folder Parent { get; } = parent;
        internal IHeld[] Files { get; } = new IHeld[count];
        internal ImmutableArray<PlannedItem> Items { get; set; }
        public void Dispose()
        {
            foreach (var file in Files) file?.Dispose();
            Parent.Dispose();
        }
    }

    // Hold every source first. No intent can be written before the second pass succeeds for the whole set.
    private HeldRenames OpenRenames(Selection selection, string[] targets, OperationPlan? plan, CancellationToken stop)
    {
        var parent = HoldSource(selection.Folder, plan?.SourceFolder);
        var held = new HeldRenames(parent, targets.Length);
        try
        {
            if (!parent.Ref.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
            var error = _files.FileSystem(parent.Held, out var system);
            if (!error.Ok) throw Fail(error, "", false);
            if (parent.OnServer || !string.Equals(system, "NTFS", StringComparison.OrdinalIgnoreCase))
                throw Refuse(Reason.NotSupported);
            UndoParent(parent, plan?.SourceFolder ?? parent.Ref, Reason.SourceChanged);
            var items = ImmutableArray.CreateBuilder<PlannedItem>(targets.Length);
            var identities = new HashSet<FileIdentity>();
            for (var i = 0; i < targets.Length; i++)
            {
                stop.ThrowIfCancellationRequested();
                var listed = selection.Items[i];
                var expected = plan?.Items[i];
                var (file, stamp) = Chosen(parent, listed, expected is null ? Use.Look : Use.ReadForMove, expected?.Source);
                held.Files[i] = file;
                if (!stamp.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
                if (!HasFolderTimes(stamp)) throw Refuse(Reason.NoValidTime);
                if (!TransferFile(parent, stamp) || !PreviewFile.Ordinary(stamp.Attributes)) throw Refuse(Reason.NotSupported);
                if (stamp.Created != listed.Created || stamp.Attributes != listed.Attributes
                    || expected is not null && !SameTransferStamp(expected.Source, stamp)) throw Refuse(Reason.SourceChanged);
                if (!identities.Add(stamp.Id) || stamp.Id.IsSameAs(parent.Ref.Id)) throw Refuse(Reason.SameFile);
                items.Add(expected ?? new PlannedItem(i, listed.Name, stamp, null, Reason.None) { RenameTo = targets[i] });
            }
            held.Items = items.MoveToImmutable();
            // An exact open alone cannot exclude another spelling in a case-sensitive directory.
            var names = new RenameNames(held.Items);
            var scanned = _files.ScanRenameNames(parent.Held, names, stop);
            stop.ThrowIfCancellationRequested();
            if (names.Problem != Reason.None) throw Refuse(names.Problem);
            if (!scanned || !names.Complete) throw Refuse(Reason.IncompleteListing);
            // Recheck after the directory scan, which may have taken much longer than opening the files.
            foreach (var item in held.Items)
            {
                stop.ThrowIfCancellationRequested();
                CheckRename(held, item, plan is not null);
            }
            stop.ThrowIfCancellationRequested();
            return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    private void CheckRename(HeldRenames batch, PlannedItem item, bool changing)
    {
        var parent = batch.Parent;
        var file = batch.Files[item.Number];
        var source = item.RelativePath;
        var target = item.RenameTo!;
        if (changing && !file.KeepsWritersOut) throw Refuse(Reason.InUse);
        UndoParent(parent, parent.Ref, Reason.SourceChanged);
        CheckRenamePath(parent, file, source);
        if (!SameTransferStamp(item.Source, Read(file, source, false))
            || !SameTransferStamp(item.Source, Taken(parent, source, true, out var actual, Reason.SourceChanged))
            || actual != source) throw Refuse(Reason.SourceChanged);
        if (!OnlyCase(source, target)) MustBeFree(parent, target, item.Source);
        else if (!SameTransferStamp(item.Source, Taken(parent, target, true, out var original, Reason.TargetChanged))
            || original != source) throw Refuse(Reason.NameTaken);
    }

    private void CheckRenamePath(Folder parent, IHeld file, string name)
    {
        var error = _files.NormalizedPath(file, out var path);
        if (!error.Ok) throw Fail(error, name, false);
        if (path != ChildPath(parent, name)) throw Refuse(Reason.SourceChanged);
    }

    private OperationResult RunBatchRename(OperationPlan plan, Answers answers, IProgress<OperationProgress>? progress,
        CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return Rejected(plan, Reason.Cancelled);
        if (plan.Items.FirstOrDefault(i => i.Refused != Reason.None) is { } refused) return Rejected(plan, refused.Refused);
        if (plan.Items.Count < 2) return Rejected(plan, Reason.NothingSelected);
        var selected = plan.Request.Items!;
        var targets = plan.Items.Select(i => i.RenameTo!).ToArray();
        var running = false;
        var restored = true;
        OperationResult? completed = null;
        OperationResult result;
        try
        {
            result = _files.WithRenameFolder(selected.Folder, stop, files =>
            {
                var engine = new FileOperations(files, _journal, _clock, _reports);
                using var batch = engine.OpenRenames(selected, targets, plan, stop);
                running = true;
                return completed = engine.RunAccepted(plan, answers, progress, stop, batch);
            }, out restored) ?? Rejected(plan, stop.IsCancellationRequested ? Reason.Cancelled : Reason.SourceChanged);
        }
        catch (Halt halt) when (!running)
        {
            if (halt.Code != 0) _reports?.Report(DiagnosticStage.Renaming, code: halt.Code);
            result = Rejected(plan, stop.IsCancellationRequested ? Reason.Cancelled : halt.Reason);
        }
        catch (Exception error) when (!running)
        {
            if (!stop.IsCancellationRequested) _reports?.Report(DiagnosticStage.Renaming, error);
            result = Rejected(plan, stop.IsCancellationRequested ? Reason.Cancelled : Reason.SystemError);
        }
        catch (Exception error)
        {
            // Cleanup cannot turn completed changes into an invitation to retry. Once execution starts,
            // never describe an unexpected loss of the result as a preflight refusal.
            _reports?.Report(DiagnosticStage.Renaming, error);
            result = completed ?? new OperationResult(plan.Id, plan.Items.Select(i =>
                new ItemResult(i.Number, Outcome.Unknown, Reason.SystemError, 0, null) { AlternateName = i.RenameTo }).ToArray());
        }
        if (restored) return result;
        _reports?.Report(DiagnosticStage.Renaming);
        return result with { WorkerRestoreFailed = true };
    }

    // A successful rename can still be uncertain if the held object or the spelling cannot be verified.
    private ItemStamp AfterRename(HeldRenames batch, PlannedItem item)
    {
        try
        {
            var file = batch.Files[item.Number];
            var name = item.RenameTo!;
            UndoParent(batch.Parent, batch.Parent.Ref, Reason.SourceChanged);
            CheckRenamePath(batch.Parent, file, name);
            var after = Read(file, name, false);
            if (!AsLeft(after, item.Source) || !HasFolderTimes(after)
                || !SameTransferStamp(after, Taken(batch.Parent, name, true, out var exact, Reason.TargetChanged))
                || exact != name) throw Refuse(Reason.TargetChanged);
            return after;
        }
        catch (Halt halt) { throw new Halt(Outcome.Unknown, halt.Reason, halt.Code); }
    }
}

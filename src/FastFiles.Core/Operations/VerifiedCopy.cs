namespace FastFiles.Core.Operations;

// Keep the original open from before CopyFile2 through readback. A verified copy alone
// never authorizes removal. That also takes a single live transaction protecting both files.
public sealed partial class FileOperations
{
    private void RequireTransferVolumes(Folder source, Folder target)
    {
        if (!source.Ref.Id.IsKnown || !target.Ref.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
        if (!SurelyApart(source, target)) throw Refuse(Reason.NotSupported);
        RequireLocalNtfs(source, target);
    }

    private void RequireLocalNtfs(Folder source, Folder target)
    {
        if (source.OnServer || target.OnServer || source.Ref.Id.OnServer || target.Ref.Id.OnServer)
            throw Refuse(Reason.NotSupported);
        foreach (var folder in new[] { source, target }) RequireLocalNtfs(folder);
    }

    private void RequireLocalNtfs(Folder folder)
    {
        if (folder.OnServer || folder.Ref.Id.OnServer) throw Refuse(Reason.NotSupported);
        var error = _files.FileSystem(folder.Held, out var name);
        if (!error.Ok) throw Fail(error, "", folder.OnServer);
        if (!name.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) throw Refuse(Reason.NotSupported);
        if (KeepsStreams(folder) != true) throw Refuse(Reason.CannotKeepStreams);
    }

    private static bool TransferFile(Folder folder, ItemStamp stamp) =>
        stamp.Id.IsKnown && stamp.Id.Volume == folder.Ref.Id.Volume && !stamp.Id.OnServer
        && stamp.Links == 1 && stamp.ReparseTag == 0 && stamp.Size >= 0
        && (stamp.Attributes & (FileAttributes.ReadOnly | FileAttributes.Directory | FileAttributes.ReparsePoint
            | FileAttributes.Encrypted | OnlineOnly)) == 0;

    private static bool SameTransferStamp(ItemStamp expected, ItemStamp? actual) =>
        actual is not null && actual == expected && actual.Id.OnServer == expected.Id.OnServer;

    private static void RequireTransferSource(Folder source, IHeld item, ItemStamp stamp, SelectedItem listed)
    {
        if (!item.KeepsWritersOut) throw Refuse(Reason.InUse);
        if (!stamp.Id.IsKnown) throw Refuse(Reason.UnknownIdentity);
        if (!TransferFile(source, stamp)) throw Refuse(Reason.NotSupported);
        if (stamp.Created <= ItemStamp.Ticks(0) || stamp.Modified <= ItemStamp.Ticks(0) || stamp.Changed <= ItemStamp.Ticks(0))
            throw Refuse(Reason.NoValidTime);
        if (listed.Created != stamp.Created || listed.Attributes != stamp.Attributes) throw Refuse(Reason.SourceChanged);
    }

    private ItemStamp RequireTransferCopy(Folder target, IHeld copy, FileIdentity id, ItemStamp source, string name, bool moving = true)
    {
        var stamp = Read(copy, name, target.OnServer, Reason.TargetChanged);
        // Rename may set Archive. Normal is only the absence of other attributes.
        const FileAttributes required = FileAttributes.Hidden | FileAttributes.System
            | FileAttributes.NotContentIndexed | FileAttributes.Temporary;
        if (((stamp.Attributes ^ source.Attributes) & required) != 0
            || !copy.KeepsWritersOut || !TransferFile(target, stamp) || !stamp.Id.IsSameAs(id)
            || id.OnServer || source.Id.MayBeSameAs(stamp.Id) || stamp.Size != source.Size
            || stamp.Modified != source.Modified || moving && stamp.Created != source.Created || stamp.Changed <= ItemStamp.Ticks(0))
            throw Refuse(Reason.TargetChanged);
        return stamp;
    }

    private sealed class Compared(Run run) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            // The run already has a single cancellation notification for all its phases.
            if (value.Phase != OperationPhase.Comparing) return;
            run.Bytes = value.Bytes;
            run.Report(value.Bytes, value.Number, value.Phase);
        }
    }

    private static ItemResult UncertainTransfer(Run run, int number, Exception error)
    {
        if (error is Halt halt) return new(number, Outcome.Unknown, halt.Reason, halt.Code, null);
        run.Now.Fault = error;
        return new(number, Outcome.Unknown, Reason.SystemError, error.HResult, null);
    }

    private ItemResult ReadBack(Run run, Folder source, Folder target, IHeld item, JournalRecord record,
        Temp temp, long bytes, Writers writers, ITransferTransaction? transfer)
    {
        var number = record.Number;
        var name = record.TargetName;
        var before = record.Source;
        var placed = temp.Held!;
        var id = temp.Made!.Id;
        run.Bytes += bytes;
        Must(_files.Flush(placed), name, target.OnServer);
        var after = RequireTransferCopy(target, placed, id, before, name);
        record = record with { Result = after };
        Log(run.Now, record, JournalStep.Committed);
        placed.Dispose();
        temp.Held = null;
        StillThatFolder(target);
        var error = transfer is null ? _files.Open(target.Held, name, Use.Finish, out var final)
            : transfer.OpenCopy(target.Held, name, out final);
        if (!error.Ok) throw Fail(error, name, target.OnServer, Reason.TargetChanged);

        // On success the proof takes ownership of final. On every refusal it stays with this method.
        ReplaceProof.RemovalProof? proof = null;
        try
        {
            // NTFS can set Archive and clear Normal when the rename handle closes. Allow only
            // that transition, only here. Every subsequent check uses the full reopened stamp.
            var reopened = RequireTransferCopy(target, final!, id, before, name);
            var archived = (after.Attributes & ~FileAttributes.Normal) | FileAttributes.Archive;
            if (!SameTransferStamp(after, reopened)
                && !SameTransferStamp(after with { Attributes = archived }, reopened))
                throw Refuse(Reason.TargetChanged);
            after = reopened;
            record = record with { Result = after };
            CheckNames();
            run.Report(run.Bytes, number, OperationPhase.Comparing);
            var start = new OperationProgress(run.Bytes, run.Files, number);
            var (check, reason) = ReplaceProof.RemovalProof.Compare(_files, item, before, final!, true,
                start, new Compared(run), run.Stop, _clock, rememberContents: transfer is not null);
            proof = check;
            if (proof is null)
            {
                if (reason == Reason.Cancelled) return Keep(Reason.ComparisonCancelled);
                throw Refuse(reason);
            }
            CheckNames();
            if (run.Stop.IsCancellationRequested) return Keep(Reason.ComparisonCancelled);
            if (run.Bytes != start.Bytes + bytes || !MayRemoveSourceAfterCopy(writers, proof, item, final!))
            {
                if (run.Stop.IsCancellationRequested) return Keep(Reason.ComparisonCancelled);
                throw Refuse(Reason.ContentsDiffer);
            }
            if (transfer is not null)
                return FinishTransfer(run, transfer, record, source, target, item, final!, proof);
            run.Files++;
            return Keep(Reason.SourceRemovalUnavailable);
        }
        finally
        {
            if (proof is null) final?.Dispose();
            else proof.Dispose();
        }

        void CheckNames()
        {
            StillThatFolder(source, Reason.SourceChanged);
            StillThatFolder(target);
            if (!SameTransferStamp(after, Taken(target, name))) throw Refuse(Reason.TargetChanged);
            if (!SameTransferStamp(before, Taken(source, record.SourceName))) throw Refuse(Reason.SourceChanged);
        }

        ItemResult Keep(Reason why)
        {
            if (transfer is not null)
            {
                if (proof is null) final!.Dispose();
                else proof.Dispose();
                item.Dispose();
                return AbortTransfer(run, transfer, record, source, target, default);
            }
            TryLog(run.Now, record with { ContentsVerified = why == Reason.SourceRemovalUnavailable }, JournalStep.SourceKept);
            return new(number, Outcome.CopiedSourceKept, why, 0, null);
        }
    }
}

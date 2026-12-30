namespace FastFiles.Core.Operations;

// What is asked of a source and its copy before one may replace a file or the other may be removed. The source stays
// open from before CopyFile2 through the comparison. A copy that was not compared never authorises either.
public sealed partial class FileOperations
{
    // The file systems on which replacing and moving were measured.
    private static readonly string[] Measured = ["NTFS", "ReFS", "exFAT", "FAT32"];

    private string FileSystemOf(Folder folder)
    {
        if (!_files.FileSystem(folder.Held, out var name).Ok) throw Refuse(Reason.NotSupported);
        return Measured.FirstOrDefault(known => known.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw Refuse(Reason.NotSupported);
    }

    /// <summary>
    /// Which rename replaces a file in the folder: false for the plain one, true for the posix one, which alone keeps
    /// the old file on local ReFS when the disk goes away. ReFS on a server takes neither safely.
    /// </summary>
    private bool NeedsPosix(Folder target)
    {
        if (FileSystemOf(target) != "ReFS") return false;
        return target.OnServer ? throw Refuse(Reason.NotSupported) : true;
    }

    private void RequireTransferVolumes(Folder source, Folder target)
    {
        if (!Apart(source, target)) throw Refuse(Reason.NotSupported);
        FileSystemOf(source);
        FileSystemOf(target);
    }

    // Only a volume that says it keeps no access lists has nothing to keep. No answer is not that.
    private bool KeepsNoPermissions(Folder folder) => _files.KeepsPermissions(folder.Held, out var keeps).Ok && !keeps;

    private void RequireLocalNtfs(Folder source, Folder target)
    {
        if (source.OnServer || target.OnServer) throw Refuse(Reason.NotSupported);
        foreach (var folder in new[] { source, target }) RequireLocalNtfs(folder);
    }

    private void RequireLocalNtfs(Folder folder)
    {
        if (folder.OnServer) throw Refuse(Reason.NotSupported);
        var error = _files.FileSystem(folder.Held, out var name);
        if (!error.Ok) throw Fail(error, "", folder.OnServer);
        if (!name.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) throw Refuse(Reason.NotSupported);
        if (KeepsStreams(folder) != true) throw Refuse(Reason.CannotKeepStreams);
    }

    // Equal numbers, reached the same way. Without ids this says only that nothing speaks against one file; the
    // handle that stayed open is the proof.
    private static bool SameForm(FileIdentity a, FileIdentity b) => a == b && a.OnServer == b.OnServer;

    private static bool TransferFile(Folder folder, ItemStamp stamp) =>
        stamp.Id.Volume == folder.Ref.Id.Volume && stamp.Id.OnServer == folder.OnServer
        && stamp.Links == 1 && stamp.ReparseTag == 0 && stamp.Size >= 0
        && (stamp.Attributes & (FileAttributes.ReadOnly | FileAttributes.Directory | FileAttributes.ReparsePoint
            | FileAttributes.Encrypted | OnlineOnly)) == 0;

    private static bool SameTransferStamp(ItemStamp expected, ItemStamp? actual) =>
        actual is not null && actual == expected && actual.Id.OnServer == expected.Id.OnServer;

    // Rename and closing may set Archive; Normal is only the absence of other attributes. A rename changes the change
    // time. A volume without streams is one of FAT, which can round the other times when the file is read again.
    private static bool SameCopy(ItemStamp before, ItemStamp after, bool renamed, bool? keeps)
    {
        if (renamed) before = before with { Changed = after.Changed };
        if (keeps == false && Math.Abs(before.Modified - after.Modified) <= TwoSeconds
            && Math.Abs(before.Created - after.Created) <= TwoSeconds)
            before = before with { Modified = after.Modified, Created = after.Created };
        var archived = (before.Attributes & ~FileAttributes.Normal) | FileAttributes.Archive;
        return SameTransferStamp(before, after) || SameTransferStamp(before with { Attributes = archived }, after);
    }

    // Some file systems have no change time; only where a file has no id may it be missing.
    private static bool HasChangeTime(ItemStamp stamp) => !stamp.Id.IsKnown || stamp.Changed > ItemStamp.Ticks(0);

    private static void RequireTransferSource(Folder source, IHeld item, ItemStamp stamp, SelectedItem listed)
    {
        if (!item.KeepsWritersOut) throw Refuse(Reason.InUse);
        if (!TransferFile(source, stamp)) throw Refuse(Reason.NotSupported);
        if (stamp.Created <= ItemStamp.Ticks(0) || stamp.Modified <= ItemStamp.Ticks(0) || !HasChangeTime(stamp))
            throw Refuse(Reason.NoValidTime);
        if (listed.Created != stamp.Created || listed.Attributes != stamp.Attributes) throw Refuse(Reason.SourceChanged);
    }

    private ItemStamp RequireTransferCopy(Folder target, IHeld copy, FileIdentity id, ItemStamp source, string name,
        bool? keeps, bool moving)
    {
        var stamp = Read(copy, name, target.OnServer, Reason.TargetChanged);
        // exFAT and FAT keep neither of the last two, and write times in coarse steps.
        var coarse = keeps == false;
        var required = FileAttributes.Hidden | FileAttributes.System
            | (coarse ? 0 : FileAttributes.NotContentIndexed | FileAttributes.Temporary);
        var slack = coarse ? TwoSeconds : 0;
        if (((stamp.Attributes ^ source.Attributes) & required) != 0
            || !copy.KeepsWritersOut || !TransferFile(target, stamp) || !SameForm(stamp.Id, id)
            || source.Id.IsKnown && stamp.Id.IsKnown && source.Id.MayBeSameAs(stamp.Id) || stamp.Size != source.Size
            || Math.Abs(stamp.Modified - source.Modified) > slack
            || moving && Math.Abs(stamp.Created - source.Created) > slack || !HasChangeTime(stamp))
            throw Refuse(Reason.TargetChanged);
        return stamp;
    }

    // Windows can give a renamed file the creation time of the one that had the name shortly before.
    private void KeepCreated(IHeld file, string name, ItemStamp prepared, bool onServer)
    {
        var now = Read(file, name, onServer, Reason.TargetChanged);
        if (now.Created == prepared.Created) return;
        // Once. The checks that follow judge what is there then.
        Must(_files.SetBasic(file, now.Attributes, now.Modified, prepared.Created), name, onServer);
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

    // A proof that is given owns the copy handle until it is disposed or its readers are released.
    private (ReplaceProof.RemovalProof? Proof, Reason Why) CompareCopy(Run run, OperationProgress start, IHeld item,
        ItemStamp before, IHeld copy, bool rememberContents)
    {
        if (run.Stop.IsCancellationRequested) return (null, Reason.Cancelled);
        run.Report(start.Bytes, start.Number, OperationPhase.Comparing);
        return ReplaceProof.RemovalProof.Compare(_files, item, before, copy, true, start, new Compared(run), run.Stop,
            _clock, rememberContents);
    }

    private static ItemResult UncertainTransfer(Run run, int number, Exception error)
    {
        if (error is Halt halt) return new(number, Outcome.Unknown, halt.Reason, halt.Code, null);
        run.Now.Fault = error;
        return new(number, Outcome.Unknown, Reason.SystemError, error.HResult, null);
    }

    // The copy of a move to another volume has just been given its name by the handle that is still open.
    private ItemResult ReadBack(Run run, Folder source, Folder target, IHeld item, JournalRecord record,
        Temp temp, long bytes, Writers writers, bool? keeps, ItemStamp prepared, bool losesRights)
    {
        run.Bytes += bytes;
        KeepCreated(temp.Held!, record.TargetName, prepared, target.OnServer);
        Must(_files.Flush(temp.Held!), record.TargetName, target.OnServer);
        var after = RequireTransferCopy(target, temp.Held!, temp.Made!.Id, record.Source, record.TargetName, keeps, moving: true);
        record = record with { Result = after };
        Log(run.Now, record, JournalStep.Committed);
        return RemoveSource(run, record, source, target, item, temp, bytes, writers, keeps, losesRights: losesRights);
    }
}

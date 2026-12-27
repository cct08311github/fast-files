using System.Collections.Immutable;
using System.Security.Cryptography;

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    // Called only after commitment, both postconditions and the two final durable records.
    private static UndoRecord? VerifiedUndo(JournalRecord record, PlannedItem item, ImmutableArray<byte> digest)
    {
        if (digest.IsDefaultOrEmpty || digest.Length != SHA256.HashSizeInBytes || record.DidReplace || record.Replaced is not null || record.SameVolume || record.RetainsFolder
            || record.Result is not { } left || !record.SourceFolder.Id.IsKnown || !record.TargetFolder.Id.IsKnown
            || record.SourceFolder.Id.OnServer || record.TargetFolder.Id.OnServer
            || !record.Source.Id.IsKnown || record.Source.Id.OnServer || !left.Id.IsKnown || left.Id.OnServer
            || record.Source.Id.Volume != record.SourceFolder.Id.Volume || left.Id.Volume != record.TargetFolder.Id.Volume
            || !SameTransferStamp(item.Source, record.Source) || item.TransferStreams.IsDefault)
            return null;

        return new UndoRecord(OperationKind.Move, record.SourceFolder, record.TargetFolder,
            record.SourceName, record.TargetName, left)
        {
            Issued = new(OperationKind.Move, record, left, item.TransferStreams, digest)
        };
    }

    // The reverse is another fully verified move. The caller has consumed the original ticket.
    // Nothing may be substituted for an occupied name, and no question is answered on the user's behalf.
    private OperationPlan PrepareVerifiedUndo(UndoRecord undo, CancellationToken stop)
    {
        if (!SafeNames.IsReachable(undo.SourceName) || !SafeNames.IsReachable(undo.TargetName))
            throw Refuse(Reason.InvalidName);
        var request = new OperationRequest(OperationKind.Move, Selection.ForVerifiedUndo(undo),
            undo.SourceFolder.FinalPath, null);
        var plan = PrepareVerifiedMove(request, stop);
        if (plan.Items.Count != 1) throw Refuse(Reason.SourceChanged);
        var item = plan.Items[0];
        if (item.Refused != Reason.None) throw Refuse(item.Refused);
        if (plan.SourceFolder is null || plan.SourceFolder != undo.TargetFolder || plan.SourceFolder.Id.OnServer
            || !SameTransferStamp(undo.Result, item.Source)
            || !SameStreams(undo.Issued!.VerifiedStreams, item.TransferStreams))
            throw Refuse(Reason.SourceChanged);
        if (plan.TargetFolder is null || plan.TargetFolder != undo.SourceFolder || plan.TargetFolder.Id.OnServer)
            throw Refuse(Reason.TargetChanged);
        if (item.Conflict is not null) throw Refuse(Reason.NameTaken);
        if (plan.Warnings.Count != 0) throw Refuse(Reason.NotConfirmed);
        return plan;
    }

    // A mapped edit may preserve every timestamp. Before the first write, read the moved object
    // through the current transaction. The reverse move still has to compare every byte again.
    private void CheckUndoContents(IHeld item, PlannedItem planned, ImmutableArray<byte> expected, CancellationToken stop)
    {
        if (expected.IsDefaultOrEmpty || expected.Length != SHA256.HashSizeInBytes || !item.KeepsWritersOut)
            throw Refuse(Reason.SourceChanged);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        Append("", planned.Source.Size);
        foreach (var stream in ReplaceProof.Sorted(planned.TransferStreams))
            Append(stream.Name, stream.Size);
        CheckStop();
        if (!hash.GetHashAndReset().AsSpan().SequenceEqual(expected.AsSpan())) throw Refuse(Reason.SourceChanged);

        void Append(string name, long expectedLength)
        {
            CheckStop();
            var opened = _files.OpenContent(item, name, false, true, out var content);
            using (content)
            {
                if (!opened.Ok) throw Fail(opened, planned.RelativePath, false, Reason.SourceChanged);
                if (content is null || expectedLength < 0) throw Refuse(Reason.SourceChanged);
                for (long at = 0; at < expectedLength;)
                {
                    CheckStop();
                    var want = (int)Math.Min(buffer.Length, expectedLength - at);
                    var status = content.Read(at, buffer.AsSpan(0, want), out var n);
                    if (!status.Ok) throw Fail(status, planned.RelativePath, false, Reason.SourceChanged);
                    if (n < 1 || n > want) throw Refuse(Reason.SourceChanged);
                    hash.AppendData(buffer, 0, n);
                    at += n;
                }
                CheckStop();
                if (!content.CheckHandle(out var size).Ok || size != expectedLength
                    || !content.Read(size, buffer.AsSpan(0, 1), out var tail).Ok || tail != 0)
                    throw Refuse(Reason.SourceChanged);
            }
        }

        void CheckStop()
        {
            if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
        }
    }

    // Check the opened file's actual spelling, even on a case-insensitive volume.
    private void VerifyUndoLocation(Run run, Folder source, Folder target, IHeld item, string name)
    {
        if (!run.Plan.RemoveVerifiedSource) throw Refuse(Reason.NotConfirmed);
        CheckParent(source, run.Plan.SourceFolder, Reason.SourceChanged);
        CheckParent(target, run.Plan.TargetFolder, Reason.TargetChanged);
        CheckPath(item, ChildPath(source, name), Reason.SourceChanged);

        void CheckParent(Folder folder, FolderRef? expected, Reason changed)
        {
            var stamp = Read(folder.Held, "", folder.OnServer, changed);
            if (folder.Ref != expected || folder.OnServer || stamp.Id.OnServer
                || !stamp.IsFolder || !stamp.IsOrdinary || !stamp.Id.IsSameAs(folder.Ref.Id))
                throw Refuse(changed);
            CheckPath(folder.Held, folder.Ref.FinalPath, changed);
        }

        void CheckPath(IHeld held, string expected, Reason changed)
        {
            var error = _files.FinalPath(held, out var actual);
            if (!error.Ok) throw Fail(error, name, false, changed);
            if (actual != expected) throw Refuse(changed);
        }
    }
}

using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

// Moves to another volume, and what stays when an overwrite or a move cannot go on.
public sealed partial class OperationFacts
{
    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("refs", false)]
    [InlineData("refs", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    [InlineData("fat32", false)]
    [InlineData("fat32", true)]
    [InlineData("smb-ntfs", false)]
    [InlineData("smb-ntfs", true)]
    [InlineData("smb-exfat", false)]
    [InlineData("smb-exfat", true)]
    [InlineData("smb-refs", false)]
    [InlineData("smb-refs", true)]
    public void F72_AMoveToANewNameOnAnotherVolume(string kind, bool fromThere)
    {
        var host = Box.Folder("host");
        var (local, seen) = Storage(kind);
        var (from, to) = fromThere ? (local, host) : (host, local);
        var (data, extra) = (Payload(72), Payload(73, 5001));
        var streams = KeepsNamedStreams(kind);
        NewStream(Path.Combine(from, Alder), data);
        if (streams) NewStream(Path.Combine(from, Alder) + ":bud", extra);
        var (_, item) = Transfer(fromThere ? Moving(seen, host, Alder) : Moving(host, seen, Alder));
        if (kind == "smb-exfat")
        {
            ExpectResult(item, Outcome.CopiedSourceKept, Reason.UnknownIdentity);
            Assert.False(item.NotRecorded);
            Assert.Null(item.Undo);
            Assert.Null(item.TempLeft);
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceKept],
                _journal.Records.Select(r => r.Step));
            var kept = _journal.Records[^1];
            Assert.False(kept.ContentsVerified);
            Assert.NotNull(kept.Result);
            Assert.False((fromThere ? kept.Source : kept.Result).Id.IsKnown);
            ExpectNames("source kept", from, Alder);
            ExpectNames("target without a temporary file", to, Alder);
            ExpectContent("source", Path.Combine(from, Alder), data);
            ExpectContent("copy", Path.Combine(to, Alder), data);
            return;
        }
        ExpectResult(item, Outcome.Done, Reason.None);
        ExpectContent("moved file", Path.Combine(to, Alder), data);
        if (streams) ExpectContent("named stream", Path.Combine(to, Alder) + ":bud", extra);
        ExpectNames("source", from);
        ExpectNames("target", to, Alder);
    }

    // Windows gives a file the creation time of the one that had its name a moment before (tunnelling).
    [Theory]
    [InlineData("ntfs")]
    [InlineData("fat32")]
    [InlineData("smb-ntfs")]
    public void F158_AMoveToANameJustFreedKeepsItsCreationTime(string kind)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var data = Payload(158);
        var source = Path.Combine(from, Alder);
        var target = Path.Combine(local, Alder);
        NewStream(source, data);
        // Whole seconds, which every file system here keeps.
        var created = new DateTime(2015, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        File.SetCreationTimeUtc(source, created);
        NewStream(target, [3, 5, 7]);
        File.SetCreationTimeUtc(target, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        File.Delete(target);
        var (_, item) = Transfer(Moving(from, seen, Alder));
        ExpectResult(item, Outcome.Done, Reason.None);
        ExpectContent("moved file", target, data);
        ExpectNames("source removed", from);
        var found = File.GetCreationTimeUtc(target);
        Expect("creation time", $"{created:O}", $"{found:O}", (found - created).Duration() < TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData("exfat")]
    [InlineData("fat32")]
    [InlineData("smb-exfat")]
    public void F75_NamedStreamsAreNotLostToAVolumeWithoutThem(string kind)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var data = Payload(75);
        var source = Path.Combine(from, Alder);
        NewStream(source, data);
        NewStream(source + ":bud", [2, 3, 5]);

        var (move, moved) = Transfer(Moving(from, seen, Alder));
        Assert.Equal(Reason.CannotKeepStreams, move.Refused);
        Assert.Null(move.Conflict);
        ExpectResult(moved, Outcome.Refused, Reason.CannotKeepStreams);
        Assert.Null(moved.TempLeft);
        Assert.Null(moved.Undo);
        ExpectNames("nothing made", local);

        File.WriteAllBytes(Path.Combine(local, Alder), [3, 5, 7]);
        var (planned, copied) = Transfer(Copying(from, seen, Alder), ConflictChoice.Overwrite);
        Expect("overwrite", "not offered", $"{planned.Conflict?.WhyNot}",
            planned.Conflict is { MayOverwrite: false, WhyNot: Reason.CannotKeepStreams });
        Assert.Equal(Reason.None, planned.Refused);
        ExpectResult(copied, Outcome.Refused, Reason.CannotKeepStreams);
        Assert.Null(copied.TempLeft);
        Assert.Null(copied.Undo);
        Assert.Empty(_journal.Records);
        ExpectNames("only the old file", local, Alder);
        ExpectContent("old file", Path.Combine(local, Alder), [3, 5, 7]);
        ExpectContent("source", source, data);
        ExpectContent("named stream of the source", source + ":bud", [2, 3, 5]);
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("refs", false)]
    [InlineData("refs", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    [InlineData("smb-ntfs", false)]
    [InlineData("smb-ntfs", true)]
    public void F77_CancellingBeforeTheRenameLeavesBothFiles(string kind, bool move)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var data = Payload(78);
        var source = Path.Combine(from, Alder);
        var old = Path.Combine(local, Alder);
        File.WriteAllBytes(source, data);
        File.WriteAllBytes(old, [3, 5, 7]);
        if (KeepsNamedStreams(kind))
        {
            NewStream(source + ":bud", [2, 3, 5]);
            NewStream(old + ":leaf", [7, 11]);
        }
        using var stop = new CancellationTokenSource();
        var reports = new List<OperationProgress>();
        var progress = new Heard(p =>
        {
            reports.Add(p);
            if (p.Phase == OperationPhase.Comparing) stop.Cancel();
        });
        var (_, item) = Transfer(move ? Moving(from, seen, Alder) : Copying(from, seen, Alder),
            ConflictChoice.Overwrite, progress: progress, stop: stop.Token);
        ExpectResult(item, Outcome.Cancelled, Reason.Cancelled);
        Assert.True(stop.IsCancellationRequested);
        Assert.Single(reports, p => p.Phase == OperationPhase.Cancelling);
        Assert.Equal(OperationPhase.Cancelling, reports[^1].Phase);
        Assert.Equal(reports.Select(p => p.Bytes).Order(), reports.Select(p => p.Bytes));
        Assert.DoesNotContain(reports, p => p.Phase == OperationPhase.RemovingSource);
        Assert.False(item.NotRecorded);
        Assert.Null(item.Undo);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete], _journal.Records.Select(r => r.Step));
        Assert.NotNull(item.TempLeft);
        Assert.Equal(_journal.Records[^1].TempName, item.TempLeft);
        var copy = Path.Combine(local, item.TempLeft);
        ExpectContent("old file", old, [3, 5, 7]);
        ExpectContent("source", source, data);
        ExpectContent("prepared copy", copy, data);
        if (KeepsNamedStreams(kind))
        {
            ExpectContent("source stream", source + ":bud", [2, 3, 5]);
            ExpectContent("old stream", old + ":leaf", [7, 11]);
            ExpectContent("prepared stream", copy + ":bud", [2, 3, 5]);
            Assert.Equal(NamedStreams(from, Alder), NamedStreams(local, item.TempLeft));
        }
        ExpectNames("old and prepared copies", local, Alder, item.TempLeft);
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    [InlineData("smb-ntfs", false)]
    [InlineData("smb-ntfs", true)]
    public void F78_AMappedSourceStays(string kind, bool writable)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var data = Payload(79);
        var source = Path.Combine(from, Alder);
        File.WriteAllBytes(source, data);
        if (KeepsNamedStreams(kind)) NewStream(source + ":bud", [3, 5]);
        Mapping? view = null;
        try
        {
            // With a writable view left Windows does not open the file at all; with one that only reads, it opens
            // it and does not delete it.
            var (_, item) = Transfer(Moving(from, seen, Alder),
                between: () => view = new Mapping(source, readOnly: !writable));
            if (writable) ExpectResult(item, Outcome.Refused, Reason.InUse);
            else ExpectResult(item, Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable);
            Assert.Null(item.TempLeft);
            Assert.Null(item.Undo);
            Assert.False(item.NotRecorded);
        }
        finally { view?.Dispose(); }
        ExpectContent("source", source, data);
        if (KeepsNamedStreams(kind)) ExpectContent("source stream", source + ":bud", [3, 5]);
        if (writable)
        {
            ExpectNames("nothing made", local);
            Assert.Empty(_journal.Records);
        }
        else
        {
            ExpectContent("copy", Path.Combine(local, Alder), data);
            if (KeepsNamedStreams(kind)) ExpectContent("copy stream", Path.Combine(local, Alder) + ":bud", [3, 5]);
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceKept],
                _journal.Records.Select(r => r.Step));
            Assert.True(_journal.Records[^1].ContentsVerified);
            ExpectNames("no temporary file", local, Alder);
        }
    }

    [Theory]
    [InlineData("ntfs", false, false)]
    [InlineData("ntfs", true, false)]
    [InlineData("exfat", false, false)]
    [InlineData("exfat", true, false)]
    [InlineData("ntfs", true, true)]
    public void F80_AnotherReaderOfTheSourceDelaysItsRemoval(string kind, bool closes, bool named)
    {
        var (local, seen) = Storage(kind);
        var to = Box.Folder("to");
        var data = Payload(80);
        var source = Path.Combine(local, Alder);
        File.WriteAllBytes(source, data);
        if (named) NewStream(source + ":bud", [5, 7, 11]);
        FileStream? reader = null;
        var waits = 0;
        var read = -1;
        try
        {
            _operations = new FileOperations(Files, _journal)
            {
                Pause = _ =>
                {
                    waits++;
                    if (closes) reader?.Dispose();
                },
            };
            var (_, item) = Transfer(Moving(seen, to, Alder),
                between: () => reader = new(named ? source + ":bud" : source, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete),
                progress: new Heard(p =>
                {
                    if (p.Phase == OperationPhase.RemovingSource) read = reader!.ReadByte();
                }));
            Assert.Equal(named ? 5 : data[0], read);
            if (closes) ExpectResult(item, Outcome.Done, Reason.None);
            else ExpectResult(item, Outcome.Unknown, Reason.InUse);
            if (!named) Assert.Equal(closes ? 1 : 19, waits);
            Assert.Null(item.TempLeft);
            Assert.False(item.NotRecorded);
            if (!closes) Assert.Null(item.Undo);
            Assert.Equal(closes ? JournalStep.Finished : JournalStep.Committed, _journal.Records[^1].Step);
        }
        finally { reader?.Dispose(); }
        // The delete was accepted, so the file goes with its last reader.
        ExpectNames("source", local);
        ExpectContent("moved file", Path.Combine(to, Alder), data);
        ExpectNames("no temporary file", to, Alder);
        if (named) ExpectContent("named stream", Path.Combine(to, Alder) + ":bud", [5, 7, 11]);
    }

    [Theory]
    [InlineData("ntfs")]
    [InlineData("exfat")]
    [InlineData("smb-ntfs")]
    public void F82_ATargetChangedAfterTheQuestionIsNotOverwritten(string kind)
        => RefuseChangedTarget(kind, vhdx: false);

    [Theory]
    [InlineData("ntfs")]
    [InlineData("exfat")]
    [InlineData("fat32")]
    [InlineData("smb-ntfs")]
    public void F167_ChangingTheConfirmedDestinationOnAVhdxKeepsBothFiles(string kind)
        => RefuseChangedTarget(kind, vhdx: true);

    private void RefuseChangedTarget(string kind, bool vhdx)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind, vhdx);
        var data = Payload(82);
        var target = Path.Combine(local, Alder);
        File.WriteAllBytes(Path.Combine(from, Alder), data);
        File.WriteAllBytes(target, [3, 5, 7]);
        if (kind == "ntfs")
        {
            // R7 measures the underlying calls. Also check the actual move after a same-size edit.
            var (_, changed) = Transfer(Moving(from, seen, Alder), ConflictChoice.Overwrite,
                between: () => File.WriteAllBytes(target, [4, 6, 8]));
            ExpectResult(changed, Outcome.Refused, Reason.TargetChanged);
            ExpectContent("same-size edit", target, [4, 6, 8]);
            ExpectContent("source after same-size edit", Path.Combine(from, Alder), data);
            ExpectNames("no temporary file after same-size edit", local, Alder);
        }
        var (_, item) = Transfer(Moving(from, seen, Alder), ConflictChoice.Overwrite,
            between: () => File.WriteAllBytes(target, [9, 9, 9, 9, 9]));
        ExpectResult(item, Outcome.Refused, Reason.TargetChanged);
        ExpectContent("what the other program wrote", target, [9, 9, 9, 9, 9]);
        ExpectContent("source", Path.Combine(from, Alder), data);
        ExpectNames("no temporary file", local, Alder);
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("exfat", false)]
    [InlineData("smb-ntfs", false)]
    [InlineData("ntfs", true)]
    public void F83_ASourceThatIsOpenForWritingIsNotMoved(string kind, bool named)
    {
        var (local, seen) = Storage(kind);
        var to = Box.Folder("to");
        var data = Payload(83);
        var source = Path.Combine(local, Alder);
        File.WriteAllBytes(source, data);
        if (named) NewStream(source + ":bud", [2, 3, 5]);
        File.WriteAllBytes(Path.Combine(to, Alder), [3, 5, 7]);
        FileStream? writer = null;
        try
        {
            var (_, item) = Transfer(Moving(seen, to, Alder), ConflictChoice.Overwrite,
                between: () =>
                {
                    if (!named) writer = new(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                },
                progress: new Heard(p =>
                {
                    if (named && writer is null && p.Phase == OperationPhase.Comparing)
                        writer = new(source + ":bud", FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                }));
            Assert.NotNull(writer);
            ExpectResult(item, Outcome.Refused, Reason.InUse);
            Assert.Null(item.Undo);
            Assert.False(item.NotRecorded);
            if (named)
            {
                Assert.Equal([JournalStep.Intended, JournalStep.TempComplete], _journal.Records.Select(r => r.Step));
                Assert.NotNull(item.TempLeft);
                Assert.Equal(_journal.Records[^1].TempName, item.TempLeft);
                var temp = Path.Combine(to, item.TempLeft);
                ExpectNames("old file and prepared copy", to, Alder, item.TempLeft);
                ExpectContent("prepared copy", temp, data);
                ExpectContent("prepared stream", temp + ":bud", [2, 3, 5]);
                writer.WriteByte(13);
            }
            else
            {
                Assert.Null(item.TempLeft);
                Assert.Empty(_journal.Records);
                ExpectNames("no temporary file", to, Alder);
            }
        }
        finally { writer?.Dispose(); }
        ExpectContent("source", source, data);
        if (named) ExpectContent("writer's change", source + ":bud", [13, 3, 5]);
        ExpectContent("old file", Path.Combine(to, Alder), [3, 5, 7]);
    }
}

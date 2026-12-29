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

        var (_, moved) = Transfer(Moving(from, seen, Alder));
        ExpectResult(moved, Outcome.Refused, Reason.CannotKeepStreams);
        ExpectNames("nothing made", local);

        File.WriteAllBytes(Path.Combine(local, Alder), [3, 5, 7]);
        var (planned, copied) = Transfer(Copying(from, seen, Alder), ConflictChoice.Overwrite);
        Expect("overwrite", "not offered", $"{planned.Conflict?.WhyNot}",
            planned.Conflict is { MayOverwrite: false, WhyNot: Reason.CannotKeepStreams });
        Expect("nothing done", "not done", $"{copied.Outcome}", copied.Outcome != Outcome.Done);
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
        File.WriteAllBytes(Path.Combine(from, Alder), data);
        File.WriteAllBytes(Path.Combine(local, Alder), [3, 5, 7]);
        using var stop = new CancellationTokenSource();
        var progress = new Heard(p => { if (p.Phase == OperationPhase.Comparing) stop.Cancel(); });
        var (_, item) = Transfer(move ? Moving(from, seen, Alder) : Copying(from, seen, Alder),
            ConflictChoice.Overwrite, progress: progress, stop: stop.Token);
        ExpectResult(item, Outcome.Cancelled, Reason.Cancelled);
        ExpectContent("old file", Path.Combine(local, Alder), [3, 5, 7]);
        ExpectContent("source", Path.Combine(from, Alder), data);
        ExpectNames("no temporary file", local, Alder);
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
        Mapping? view = null;
        try
        {
            // With a writable view left Windows does not open the file at all; with one that only reads, it opens
            // it and does not delete it.
            var (_, item) = Transfer(Moving(from, seen, Alder),
                between: () => view = new Mapping(source, readOnly: !writable));
            if (writable) ExpectResult(item, Outcome.Refused, Reason.InUse);
            else ExpectResult(item, Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable);
        }
        finally { view?.Dispose(); }
        ExpectContent("source", source, data);
        if (writable) ExpectNames("nothing made", local);
        else
        {
            ExpectContent("copy", Path.Combine(local, Alder), data);
            ExpectNames("no temporary file", local, Alder);
        }
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("ntfs", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    public void F80_AnotherReaderOfTheSourceDelaysItsRemoval(string kind, bool closes)
    {
        var (local, seen) = Storage(kind);
        var to = Box.Folder("to");
        var data = Payload(80);
        var source = Path.Combine(local, Alder);
        File.WriteAllBytes(source, data);
        FileStream? reader = null;
        try
        {
            if (closes) _operations = new FileOperations(Files, _journal) { Pause = _ => reader?.Dispose() };
            var (_, item) = Transfer(Moving(seen, to, Alder),
                between: () => reader = new(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            if (closes) ExpectResult(item, Outcome.Done, Reason.None);
            else ExpectResult(item, Outcome.Unknown, Reason.InUse);
        }
        finally { reader?.Dispose(); }
        // The delete was accepted, so the file goes with its last reader.
        ExpectNames("source", local);
        ExpectContent("moved file", Path.Combine(to, Alder), data);
    }

    [Theory]
    [InlineData("ntfs")]
    [InlineData("exfat")]
    [InlineData("smb-ntfs")]
    public void F82_ATargetChangedAfterTheQuestionIsNotOverwritten(string kind)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var data = Payload(82);
        var target = Path.Combine(local, Alder);
        File.WriteAllBytes(Path.Combine(from, Alder), data);
        File.WriteAllBytes(target, [3, 5, 7]);
        var (_, item) = Transfer(Moving(from, seen, Alder), ConflictChoice.Overwrite,
            between: () => File.WriteAllBytes(target, [9, 9, 9, 9, 9]));
        ExpectResult(item, Outcome.Refused, Reason.TargetChanged);
        ExpectContent("what the other program wrote", target, [9, 9, 9, 9, 9]);
        ExpectContent("source", Path.Combine(from, Alder), data);
        ExpectNames("no temporary file", local, Alder);
    }

    [Theory]
    [InlineData("ntfs")]
    [InlineData("exfat")]
    [InlineData("smb-ntfs")]
    public void F83_ASourceThatIsOpenForWritingIsNotMoved(string kind)
    {
        var (local, seen) = Storage(kind);
        var to = Box.Folder("to");
        var data = Payload(83);
        var source = Path.Combine(local, Alder);
        File.WriteAllBytes(source, data);
        File.WriteAllBytes(Path.Combine(to, Alder), [3, 5, 7]);
        FileStream? writer = null;
        try
        {
            var (_, item) = Transfer(Moving(seen, to, Alder), ConflictChoice.Overwrite,
                between: () => writer = new(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete));
            ExpectResult(item, Outcome.Refused, Reason.InUse);
        }
        finally { writer?.Dispose(); }
        ExpectContent("source", source, data);
        ExpectContent("old file", Path.Combine(to, Alder), [3, 5, 7]);
        ExpectNames("no temporary file", to, Alder);
    }
}

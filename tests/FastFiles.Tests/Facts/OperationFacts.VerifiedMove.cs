using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum AtMove
    {
        Complete, DuringComparison, BeforeRemoval, KeepBoth, MappedStream, WrongMain, WrongNamed,
        EditSourceStream, EditCopyStream, AddSourceStream, AddCopyStream,
    }

    // Exercise the engine, not a test reimplementation of the sequence of Windows calls.
    [Theory]
    [InlineData(false, AtMove.Complete)]
    [InlineData(true, AtMove.Complete)]
    [InlineData(false, AtMove.DuringComparison)]
    [InlineData(true, AtMove.DuringComparison)]
    [InlineData(false, AtMove.BeforeRemoval)]
    [InlineData(true, AtMove.BeforeRemoval)]
    [InlineData(false, AtMove.KeepBoth)]
    [InlineData(true, AtMove.KeepBoth)]
    [InlineData(false, AtMove.MappedStream)]
    [InlineData(true, AtMove.MappedStream)]
    [InlineData(false, AtMove.WrongMain)]
    [InlineData(true, AtMove.WrongMain)]
    [InlineData(false, AtMove.WrongNamed)]
    [InlineData(true, AtMove.WrongNamed)]
    [InlineData(false, AtMove.EditSourceStream)]
    [InlineData(true, AtMove.EditSourceStream)]
    [InlineData(false, AtMove.EditCopyStream)]
    [InlineData(true, AtMove.EditCopyStream)]
    [InlineData(false, AtMove.AddSourceStream)]
    [InlineData(true, AtMove.AddSourceStream)]
    [InlineData(false, AtMove.AddCopyStream)]
    [InlineData(true, AtMove.AddCopyStream)]
    public void F79_OnlyACompleteAndVerifiedTransferRemovesTheSource(bool fromDisk, AtMove when)
    {
        const string name = "pear.bin", alternate = "pear (2).bin";
        var disk = Keep(new TestDisk(Box, "ntfs", 512));
        var mounted = Directory.CreateDirectory(Path.Combine(disk.Root, "files")).FullName;
        var host = Box.Folder("host");
        var (from, to) = fromDisk ? (mounted, host) : (host, mounted);
        using var start = HeldFolder(from);
        using var target = HeldFolder(to);
        var a = Stamp(start, Files).Id;
        var b = Stamp(target, Files).Id;
        Assert.True(a.IsKnown && b.IsKnown && !a.OnServer && !b.OnServer && a.Volume != b.Volume);

        var source = Path.Combine(from, name);
        var same = Path.Combine(to, name);
        var keepBoth = when == AtMove.KeepBoth;
        var placedName = keepBoth ? alternate : name;
        var placed = Path.Combine(to, placedName);
        var data = new byte[(1 << 20) + 111];
        var extra = new byte[5001];
        var random = new Random(79);
        random.NextBytes(data);
        random.NextBytes(extra);
        NewStream(source, data);
        NewStream(source + ":bud", extra);
        if (keepBoth) NewStream(same, [5, 9, 17]);
        var original = Verify(start, name, a);
        var wrong = when is AtMove.WrongMain or AtMove.WrongNamed;
        var edit = when is AtMove.EditSourceStream or AtMove.EditCopyStream;
        var add = when is AtMove.AddSourceStream or AtMove.AddCopyStream;
        var onSource = when is AtMove.EditSourceStream or AtMove.AddSourceStream;
        var injected = 0;
        var engine = Operations;
        var trace = new Faulty(Files, _journal);
        if (edit || add || when == AtMove.MappedStream) engine = new FileOperations(trace, _journal);
        if (wrong)
        {
            var faults = new Faulty(Files, _journal)
            {
                WrongFirstBit = (file, stream) =>
                {
                    if (stream != (when == AtMove.WrongMain ? "" : ":bud:$DATA")
                        || Stamp(file, Files).Id.Volume != b.Volume) return false;
                    injected++;
                    return true;
                },
            };
            engine = new FileOperations(faults, _journal);
        }
        var plan = engine.PrepareVerifiedMove(Moving(from, to, name), default);
        var planned = Assert.Single(plan.Items);
        Assert.Equal(Reason.None, planned.Refused);
        Assert.Equal(keepBoth, planned.Conflict is not null);
        Assert.True(original == planned.Source && !planned.Source.Id.OnServer);
        var bytes = data.LongLength + extra.LongLength;
        Assert.Equal(2 * bytes, plan.Bytes);
        var choices = new Dictionary<int, ConflictChoice>();
        if (keepBoth) choices.Add(planned.Number, ConflictChoice.KeepBoth);
        var answers = Answers.ForPlan(plan, choices);

        var comparing = new List<long>();
        var removing = new List<long>();
        var attempts = new List<int>();
        var reports = new List<OperationProgress>();
        var edited = extra.ToArray();
        edited[0] ^= 1;
        byte[] later = [19, 23, 29];
        ItemStamp? changed = null;
        var cancel = when is AtMove.DuringComparison or AtMove.BeforeRemoval;
        using var stop = new CancellationTokenSource();
        var progress = new Heard(p =>
        {
            reports.Add(p);
            if (p.Phase == OperationPhase.Comparing)
            {
                if (comparing.Count == 0)
                {
                    attempts.Add(Other.TryOpen(source, Native.FileWriteData));
                    attempts.Add(Other.TryOpen(placed, Native.Delete));
                }
                comparing.Add(p.Bytes);
                // Main stream data has been compared, but :bud has not yet been opened for comparison.
                if (edit && comparing.Count == 2)
                {
                    using var writer = new FileStream((onSource ? source : placed) + ":bud", FileMode.Open,
                        FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    writer.WriteByte(edited[0]);
                    writer.Flush(true);
                    injected++;
                }
                if (when == AtMove.DuringComparison && p.Bytes > bytes && p.Bytes < 2 * bytes) stop.Cancel();
            }
            if (p.Phase != OperationPhase.RemovingSource) return;
            removing.Add(p.Bytes);
            attempts.Add(Other.TryOpen(source, Native.Delete));
            attempts.Add(Other.TryOpen(source + ":bud", Native.FileWriteData));
            attempts.Add(Other.TryOpen(placed + ":bud", Native.FileWriteData));
            if (add)
            {
                using (var writer = new FileStream((onSource ? source : placed) + ":later", FileMode.CreateNew,
                    FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    writer.Write(later);
                using var look = Item(onSource ? start : target, name, Use.Look);
                changed = Stamp(look, Files);
                injected++;
            }
            if (when == AtMove.BeforeRemoval) stop.Cancel();
        });

        OperationResult result;
        using (var view = when == AtMove.MappedStream ? new Mapping(source + ":bud") : null)
            result = engine.Execute(plan, answers, progress, stop.Token);

        var item = Assert.Single(result.Items);
        Note("move outcome", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}, " +
            $"last step {_journal.Records.LastOrDefault()?.Step}, compared {comparing.Count}, removing {removing.Count}");
        Assert.False(item.NotRecorded);
        Assert.Null(item.TempLeft);
        Assert.Equal(reports.Select(p => p.Bytes).Order(), reports.Select(p => p.Bytes));
        Assert.Equal(cancel, stop.IsCancellationRequested);
        if (cancel)
        {
            Assert.Single(reports, p => p.Phase == OperationPhase.Cancelling);
            Assert.Equal(OperationPhase.Cancelling, reports[^1].Phase);
        }
        Assert.Equal(bytes, comparing[0]);
        Assert.All(attempts, error => Assert.True(error == 32, $"Unexpected writer error {error}"));
        if (when is AtMove.Complete or AtMove.KeepBoth)
        {
            Assert.NotNull(item.Undo);
            Assert.Equal((name, placedName), (item.Undo.SourceName, item.Undo.TargetName));
            Assert.True(a.IsSameAs(item.Undo.SourceFolder.Id) && b.IsSameAs(item.Undo.TargetFolder.Id)
                && !item.Undo.SourceFolder.Id.OnServer && !item.Undo.TargetFolder.Id.OnServer);
            Assert.True(_journal.Records[^1].Result == item.Undo.Result && !item.Undo.Result.Id.OnServer);
        }
        else Assert.Null(item.Undo);
        var records = _journal.Records;
        if (edit || add || when == AtMove.MappedStream)
        {
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed], records.Select(r => r.Step));
            Assert.False(records[^1].ContentsVerified);
            Assert.DoesNotContain("Delete", trace.Names);
            Assert.Equal(Outcome.Unknown, item.Outcome);
            Assert.Equal(0, item.WindowsError);
            Assert.Equal(add || edit ? 1 : 0, injected);
            var made = records[^1].Result;
            Assert.NotNull(made);
            if (add)
            {
                Assert.Equal(2 * bytes, Assert.Single(removing));
                Assert.Equal(5, attempts.Count);
                Assert.NotNull(changed);
                // Closing the new stream may already have changed the file stamp. Even if the
                // stamp still agrees, the final list of streams must invalidate the proof.
                var expected = onSource ? original : made;
                Assert.Equal(changed == expected ? Reason.VerificationLost :
                    onSource ? Reason.SourceChanged : Reason.TargetChanged, item.Reason);
            }
            else
            {
                Assert.Empty(removing);
                Assert.Equal(2, attempts.Count);
                Assert.Equal(3, comparing.Count);
                Assert.Equal(bytes + data.LongLength, comparing[^1]);
                Assert.Equal(edit ? Reason.ContentsDiffer : Reason.InUse, item.Reason);
            }
            ExpectNames("source kept", from, name);
            ExpectNames("copy without a temporary name", to, name);
            foreach (var isSource in new[] { true, false })
            {
                var path = isSource ? source : placed;
                var modified = isSource == onSource;
                var stamp = Verify(isSource ? start : target, name, isSource ? a : b,
                    edit && modified ? edited : extra, add && modified ? later : null);
                var expected = isSource ? original : made;
                Assert.True(expected.Id.IsSameAs(stamp.Id));
                if (!modified || !edit && !add) Assert.True(expected == stamp);
                ExpectError("stream released", 0, Other.TryOpen(path + ":bud", Native.FileWriteData, 0));
            }
            return;
        }

        var after = Verify(target, placedName, b);
        Assert.False(original.Id.MayBeSameAs(after.Id));
        Assert.Equal(original.Created, after.Created);
        Assert.Equal(original.Modified, after.Modified);
        if (wrong)
        {
            Assert.Equal(1, injected);
            ExpectItem("readback mismatch", Outcome.Unknown, Reason.ContentsDiffer, result);
            Assert.True(original == Verify(start, name, a));
            Assert.Empty(removing);
            Assert.Equal(2, attempts.Count);
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed],
                records.Select(r => r.Step).ToArray());
            Assert.False(records[^1].ContentsVerified);
            ExpectNames("unverified destination", to, name);
            return;
        }
        if (when == AtMove.DuringComparison)
        {
            Assert.InRange(comparing[^1], bytes + 1, 2 * bytes - 1);
            Assert.Empty(removing);
            Assert.Equal(2, attempts.Count);
        }
        else
        {
            Assert.Equal(2 * bytes, comparing[^1]);
            Assert.Equal(2 * bytes, Assert.Single(removing));
            Assert.Equal(5, attempts.Count);
        }

        ExpectNames("destination names", to, keepBoth ? [name, alternate] : [name]);
        if (keepBoth)
        {
            Assert.Equal(alternate, item.AlternateName);
            Assert.Equal(new byte[] { 5, 9, 17 }, File.ReadAllBytes(same));
        }
        Assert.All(records, r =>
        {
            Assert.Equal(plan.Id, r.Operation);
            Assert.Equal(name, r.SourceName);
            Assert.Equal(placedName, r.TargetName);
            Assert.True(original.Id.IsSameAs(r.Source.Id));
            Assert.False(r.DidReplace || r.SameVolume);
            Assert.NotEqual(Guid.Empty, r.Attempt);
            Assert.Equal(records[0].Attempt, r.Attempt);
        });
        Assert.True(after.Id.IsSameAs(records[^1].Result!.Id));
        if (cancel)
        {
            ExpectItem("cancelled", Outcome.CopiedSourceKept, Reason.ComparisonCancelled, result);
            Assert.True(original == Verify(start, name, a));
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceKept],
                records.Select(r => r.Step).ToArray());
            Assert.False(records[^1].ContentsVerified);
        }
        else
        {
            ExpectItem("completed", Outcome.Done, Reason.None, result);
            ExpectNames("source removed after comparison", from);
            ExpectError("original name gone", 2, Other.TryOpen(source, Native.FileReadAttributes));
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed,
                JournalStep.SourceRemoved, JournalStep.Finished], records.Select(r => r.Step).ToArray());
        }

        ItemStamp Verify(IHeld parent, string leaf, FileIdentity folder, byte[]? expectedBud = null, byte[]? added = null)
        {
            using var file = Item(parent, leaf, Use.Read);
            var stamp = Stamp(file, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Id.Volume == folder.Volume);
            Assert.Equal(1u, stamp.Links);
            Assert.True(Files.Streams(file, out var streams).Ok);
            Assert.Equal(added is null ? 1 : 2, streams.Count);
            Assert.Contains(new NamedStream(":bud:$DATA", extra.LongLength), streams);
            if (added is not null)
            {
                Assert.Contains(new NamedStream(":later:$DATA", added.LongLength), streams);
                var (written, error) = PastCache(file, ":later:$DATA");
                Assert.Equal(0, error);
                Assert.Equal(added, written);
            }
            var (main, first) = PastCache(file);
            var (bud, second) = PastCache(file, ":bud:$DATA");
            Assert.Equal(0, first);
            Assert.Equal(0, second);
            Assert.Equal(data, main);
            Assert.Equal(expectedBud ?? extra, bud);
            return stamp;
        }
    }
}

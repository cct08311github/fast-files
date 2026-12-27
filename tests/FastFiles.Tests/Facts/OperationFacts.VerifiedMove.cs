using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum AtMove { Complete, DuringComparison, BeforeRemoval, KeepBoth, MappedStream, WrongMain, WrongNamed }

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
        var injected = 0;
        var engine = Operations;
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
        var cancel = when is AtMove.DuringComparison or AtMove.BeforeRemoval;
        using var stop = new CancellationTokenSource();
        var progress = new Heard(p =>
        {
            if (p.Phase == OperationPhase.Comparing)
            {
                if (comparing.Count == 0)
                {
                    attempts.Add(Other.TryOpen(source + ":bud", Native.FileWriteData));
                    attempts.Add(Other.TryOpen(placed, Native.Delete));
                }
                comparing.Add(p.Bytes);
                if (when == AtMove.DuringComparison && p.Bytes > bytes && p.Bytes < 2 * bytes) stop.Cancel();
            }
            if (p.Phase != OperationPhase.RemovingSource) return;
            removing.Add(p.Bytes);
            attempts.Add(Other.TryOpen(source, Native.Delete));
            attempts.Add(Other.TryOpen(placed + ":bud", Native.FileWriteData));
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
        if (when == AtMove.MappedStream)
        {
            ExpectItem("active writable view", Outcome.Refused, Reason.InUse, result);
            ExpectNames("no copy while the source is in use", to);
            Assert.Empty(records);
            Assert.Empty(comparing);
            Assert.Empty(removing);
            Assert.True(original == Verify(start, name, a));
            return;
        }

        Assert.Equal(cancel, stop.IsCancellationRequested);
        var after = Verify(target, placedName, b);
        Assert.False(original.Id.MayBeSameAs(after.Id));
        Assert.Equal(original.Created, after.Created);
        Assert.Equal(original.Modified, after.Modified);
        Assert.Equal(bytes, comparing[0]);
        Assert.All(attempts, error => Assert.True(error is 32 or 6800, $"Unexpected writer error {error}"));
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
            Assert.Equal(4, attempts.Count);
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

        ItemStamp Verify(IHeld parent, string leaf, FileIdentity folder)
        {
            using var file = Item(parent, leaf, Use.Read);
            var stamp = Stamp(file, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Id.Volume == folder.Volume);
            Assert.Equal(1u, stamp.Links);
            Assert.True(Files.Streams(file, out var streams).Ok);
            Assert.Equal(new NamedStream(":bud:$DATA", extra.LongLength), Assert.Single(streams));
            var (main, first) = PastCache(file);
            var (bud, second) = PastCache(file, ":bud:$DATA");
            Assert.Equal(0, first);
            Assert.Equal(0, second);
            Assert.Equal(data, main);
            Assert.Equal(extra, bud);
            return stamp;
        }
    }
}

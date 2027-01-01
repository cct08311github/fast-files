using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;
using Held = FastFiles.Core.Operations.WindowsFileSystem.Held;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum AtReplacement
    {
        Copy, Move, CancelPreparedCopy, CancelAtSecondStart, CancelAfterRename, CancelBeforeRemoval, WrongMain, WrongNamed
    }

    // Interrupt the copy only after the complete temporary file has been recorded.
    private sealed class CancelPreparedCopy(MemoryJournal journal, CancellationTokenSource stop) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            journal.Write(record);
            if (record.Step == JournalStep.TempComplete) stop.Cancel();
        }
    }

    // Exercise the interactive plan and the production engine. A null direction uses one volume.
    // The wrong main bytes are read before the rename, those of the named stream of a move only after it.
    [Theory]
    [InlineData(null, AtReplacement.Copy)]
    [InlineData(false, AtReplacement.Copy)]
    [InlineData(true, AtReplacement.Copy)]
    [InlineData(null, AtReplacement.Move)]
    [InlineData(false, AtReplacement.Move)]
    [InlineData(true, AtReplacement.Move)]
    [InlineData(null, AtReplacement.CancelPreparedCopy)]
    [InlineData(false, AtReplacement.CancelPreparedCopy)]
    [InlineData(true, AtReplacement.CancelPreparedCopy)]
    [InlineData(null, AtReplacement.CancelAtSecondStart)]
    [InlineData(false, AtReplacement.CancelAtSecondStart)]
    [InlineData(true, AtReplacement.CancelAtSecondStart)]
    [InlineData(null, AtReplacement.CancelAfterRename)]
    [InlineData(false, AtReplacement.CancelAfterRename)]
    [InlineData(true, AtReplacement.CancelAfterRename)]
    [InlineData(null, AtReplacement.CancelBeforeRemoval)]
    [InlineData(false, AtReplacement.CancelBeforeRemoval)]
    [InlineData(true, AtReplacement.CancelBeforeRemoval)]
    [InlineData(null, AtReplacement.WrongMain)]
    [InlineData(false, AtReplacement.WrongMain)]
    [InlineData(true, AtReplacement.WrongMain)]
    [InlineData(null, AtReplacement.WrongNamed)]
    [InlineData(false, AtReplacement.WrongNamed)]
    [InlineData(true, AtReplacement.WrongNamed)]
    public void F88_OnlyACompletedReplacementPublishesThePreparedFile(bool? fromDisk, AtReplacement when)
    {
        const string name = "ash.bin", existing = "Ash.bin", bud = ":bud:$DATA", leaf = ":leaf:$DATA";
        var local = Box.Folder("local");
        var second = fromDisk is null ? Box.Folder("second")
            : Directory.CreateDirectory(Path.Combine(Keep(new TestDisk(Box, "ntfs", 512)).Root, "files")).FullName;
        var (from, to) = fromDisk == true ? (second, local) : (local, second);
        using var start = HeldFolder(from);
        using var target = HeldFolder(to);
        var a = Stamp(start, Files).Id;
        var b = Stamp(target, Files).Id;
        Assert.True(a.IsKnown && b.IsKnown && !a.OnServer && !b.OnServer && !a.MayBeSameAs(b));
        Assert.Equal(fromDisk is null, a.Volume == b.Volume);

        var data = new byte[(1 << 20) + 17];
        var extra = new byte[5001];
        var random = new Random(88);
        random.NextBytes(data);
        random.NextBytes(extra);
        var bytes = data.LongLength + extra.LongLength;
        var source = Make(start, name, data, extra);
        var old = Make(target, existing, [3, 5, 7], [11, 13], [17, 19]);
        Assert.False(source.Stamp.Id.MayBeSameAs(old.Stamp.Id));
        Assert.True(old.Permissions.Protected);
        Assert.False(old.Permissions.Matches(source.Permissions));

        var moving = when is not (AtReplacement.Copy or AtReplacement.CancelPreparedCopy);
        var done = when is AtReplacement.Copy or AtReplacement.Move;
        var wrong = when is AtReplacement.WrongMain or AtReplacement.WrongNamed;
        var request = moving ? Moving(from, to, name) : Copying(from, to, name);
        var plan = Operations.PrepareInteractive(request, default);
        var planned = Assert.Single(plan.Items);
        var conflict = planned.Conflict;
        Note("replacement plan", $"{planned.Refused}, overwrite {conflict?.MayOverwrite}, reason {conflict?.WhyNot}");
        Assert.Equal(Reason.None, planned.Refused);
        Assert.NotNull(conflict);
        Assert.True(conflict.MayOverwrite);
        Assert.Equal(existing, conflict.ExistingName);
        SameStamp(source.Stamp, planned.Source);
        SameStamp(old.Stamp, conflict.Target);
        Assert.Equal(bytes, planned.TransferBytes);
        Assert.Equal(new NamedStream(bud, extra.LongLength), Assert.Single(planned.TransferStreams));
        Assert.Equal(2, planned.ReplacedStreams.Length);
        Assert.Contains(new NamedStream(bud, old.Bud.LongLength), planned.ReplacedStreams);
        Assert.Contains(new NamedStream(leaf, old.Leaf!.LongLength), planned.ReplacedStreams);
        Assert.Equal((moving ? 3 : 2) * bytes, plan.Bytes);
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [planned.Number] = ConflictChoice.Overwrite },
            Confirmed.KeepsOldPermissions);

        using var stop = new CancellationTokenSource();
        var engine = Operations;
        var injected = 0;
        if (when == AtReplacement.CancelPreparedCopy)
            engine = new FileOperations(Files, new CancelPreparedCopy(_journal, stop));
        if (wrong)
        {
            var faults = new Faulty(Files, _journal)
            {
                // The copy carries the existing spelling only once it has been renamed.
                WrongFirstBit = (file, stream) =>
                {
                    var renamed = Files.FinalPath(file, out var at).Ok
                        && _journal.Records.LastOrDefault()?.Step == JournalStep.Committed
                        && at.EndsWith(@"\" + existing, StringComparison.Ordinal);
                    var now = when == AtReplacement.WrongMain
                        ? stream.Length == 0 && at.EndsWith(".tmp", StringComparison.Ordinal) : stream == bud && renamed;
                    if (!now) return false;
                    injected++;
                    return true;
                }
            };
            engine = new FileOperations(faults, _journal);
        }
        var reports = new List<OperationProgress>();
        var beforeRename = new List<long>();
        var afterRename = new List<long>();
        var progress = new Heard(p =>
        {
            reports.Add(p);
            if (p.Phase == OperationPhase.Comparing)
            {
                var committed = _journal.Records[^1].Step == JournalStep.Committed;
                (committed ? afterRename : beforeRename).Add(p.Bytes);
                if (when == AtReplacement.CancelAtSecondStart && committed) stop.Cancel();
            }
            if (when == AtReplacement.CancelAfterRename && p.Phase == OperationPhase.Comparing
                && p.Bytes > 2 * bytes && p.Bytes < 3 * bytes) stop.Cancel();
            if (when == AtReplacement.CancelBeforeRemoval && p.Phase == OperationPhase.RemovingSource) stop.Cancel();
        });
        var result = engine.Execute(plan, answers, progress, stop.Token);
        var item = Assert.Single(result.Items);
        var records = _journal.Records;
        var compared = reports.Where(p => p.Phase == OperationPhase.Comparing).Select(p => p.Bytes).ToArray();
        var removing = reports.Where(p => p.Phase == OperationPhase.RemovingSource).ToArray();
        // After the rename the new file has the name, whatever happens to the source.
        var late = wrong && when == AtReplacement.WrongNamed;
        var published = done || late || when is AtReplacement.CancelAtSecondStart or AtReplacement.CancelAfterRename
            or AtReplacement.CancelBeforeRemoval;
        var (outcome, reason) = done ? (Outcome.Done, Reason.None)
            : late ? (Outcome.Unknown, Reason.ContentsDiffer)
            : wrong ? (Outcome.Refused, Reason.ContentsDiffer)
            : published ? (Outcome.CopiedSourceKept, Reason.ComparisonCancelled) : (Outcome.Cancelled, Reason.Cancelled);
        ExpectItem("replacement", outcome, reason, result);
        Note("last step", $"{records.LastOrDefault()?.Step}, compared through {compared.LastOrDefault()}, " +
            $"injections {injected}, removing {removing.Length}, temporary file reported {item.TempLeft is not null}");
        Assert.Equal((plan.Id, planned.Number), (result.Id, item.Number));
        Assert.Equal((outcome, reason, 0), (item.Outcome, item.Reason, item.WindowsError));
        Assert.False(item.NotRecorded);
        Assert.Null(item.Undo);
        Assert.Null(item.AlternateName);
        Assert.Equal(wrong ? 1 : 0, injected);
        Assert.Equal(!done && !wrong, stop.IsCancellationRequested);
        Assert.Equal(reports.Select(p => p.Bytes).Order(), reports.Select(p => p.Bytes));
        if (stop.IsCancellationRequested)
        {
            Assert.Single(reports, p => p.Phase == OperationPhase.Cancelling);
            Assert.Equal(OperationPhase.Cancelling, reports[^1].Phase);
        }
        if (when == AtReplacement.CancelPreparedCopy) Assert.Empty(compared);
        else
        {
            // One comparison before the rename and, for a move, another after it.
            Assert.Equal(bytes, compared[0]);
            if (published) Assert.Equal(2 * bytes, beforeRename[^1]);
            if (published && moving) Assert.Equal(2 * bytes, afterRename[0]);
            else Assert.Empty(afterRename);
            if (wrong) Assert.Equal(late ? 2 * bytes + data.LongLength : bytes, compared[^1]);
            else if (when == AtReplacement.CancelAtSecondStart) Assert.Equal(2 * bytes, Assert.Single(afterRename));
            else if (when == AtReplacement.CancelAfterRename) Assert.InRange(compared[^1], 2 * bytes + 1, 3 * bytes - 1);
            else Assert.Equal(plan.Bytes, compared[^1]);
        }
        if (when is AtReplacement.Move or AtReplacement.CancelBeforeRemoval)
            Assert.Equal(plan.Bytes, Assert.Single(removing).Bytes);
        else Assert.Empty(removing);
        if (done) Assert.Equal(plan.Bytes, reports[^1].Bytes);

        // A prepared file that was not published stays recorded for inspection.
        JournalStep[] steps = !published ? [JournalStep.Intended, JournalStep.TempComplete]
            : late ? [JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed]
            : !done ? [JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceKept]
            : moving ? [JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed,
                JournalStep.SourceRemoved, JournalStep.Finished]
            : [JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.Finished];
        Assert.Equal(steps, records.Select(r => r.Step).ToArray());
        var temp = records[1].TempName;
        Assert.NotNull(temp);
        Assert.True(temp.Length == 40 && temp.StartsWith("~ff-", StringComparison.Ordinal)
            && temp.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(temp.AsSpan(4, 32), "N", out _));
        var prepared = records[1].Result;
        Assert.NotNull(prepared);
        Assert.True(prepared.Id.IsKnown && !prepared.Id.OnServer && prepared.Id.Volume == b.Volume);
        Assert.False(prepared.Id.MayBeSameAs(source.Stamp.Id) || prepared.Id.MayBeSameAs(old.Stamp.Id));
        Assert.Equal(source.Stamp.Modified, prepared.Modified);
        if (moving) Assert.Equal(source.Stamp.Created, prepared.Created);
        else Assert.NotEqual(source.Stamp.Created, prepared.Created);
        Assert.Null(records[0].Result);
        Assert.NotEqual(Guid.Empty, records[0].Attempt);
        Assert.All(records, r =>
        {
            Assert.Equal((plan.Id, planned.Number, records[0].Attempt), (r.Operation, r.Number, r.Attempt));
            Assert.True(r.SourceFolder.Id.IsSameAs(a) && r.TargetFolder.Id.IsSameAs(b)
                && !r.SourceFolder.Id.OnServer && !r.TargetFolder.Id.OnServer);
            Assert.Equal((name, existing, temp), (r.SourceName, r.TargetName, r.TempName));
            Assert.Equal(fromDisk is null, r.SameVolume);
            SameStamp(source.Stamp, r.Source);
            SameStamp(old.Stamp, r.Replaced);
            Assert.Equal(r.Step is not (JournalStep.Intended or JournalStep.TempComplete),
                r.DidReplace);
            if (r.DidReplace) SameStamp(records[^1].Result!, r.Result);
        });

        if (when == AtReplacement.Move)
        {
            ExpectNames("source removed after comparison", from);
            ExpectError("source absent", 2, Other.TryOpen(LocalName(start, name), Native.FileReadAttributes));
        }
        else
        {
            ExpectNames("source retained", from, name);
            Check(start, name, source);
        }
        if (!done) Assert.False(records[^1].ContentsVerified);
        if (published)
        {
            Assert.Null(item.TempLeft);
            ExpectNames("names in the target", to, existing);
            ExpectError("temporary name absent", 2, Other.TryOpen(LocalName(target, temp), Native.FileReadAttributes));
            var placed = records[^1].Result;
            Assert.NotNull(placed);
            SameStamp(prepared with { Changed = placed.Changed }, placed);
            Check(target, existing, new MoveFixture(placed, old.Permissions, data, extra));
        }
        else
        {
            Assert.Equal(temp, item.TempLeft);
            ExpectNames("original and prepared copy", to, existing, temp);
            Check(target, existing, old);
            Check(target, temp, new MoveFixture(prepared, old.Permissions, data, extra));
        }

        MoveFixture Make(IHeld parent, string spelling, byte[] main, byte[] named, byte[]? previous = null)
        {
            var path = LocalName(parent, spelling);
            NewStream(path, main);
            NewStream(path + ":bud", named);
            if (previous is not null) NewStream(path + ":leaf", previous);
            var created = new DateTime(2024, 8, previous is null ? 1 : 2, 9, 10, 11, DateTimeKind.Utc).AddTicks(17);
            File.SetCreationTimeUtc(path, created);
            File.SetLastWriteTimeUtc(path, created.AddDays(7));
            if (previous is not null) RestrictFixture(Path.Combine(to, spelling), true);
            using var file = (Held)Item(parent, spelling, Use.Read);
            var sample = new MoveFixture(Stamp(file, Files), ReadDacl(file.Handle), main, named, previous);
            Assert.Equal(created.Ticks, sample.Stamp.Created);
            Assert.Equal(created.AddDays(7).Ticks, sample.Stamp.Modified);
            Verify(file, sample);
            return sample;
        }

        void Check(IHeld parent, string spelling, MoveFixture expected)
        {
            using var file = (Held)Item(parent, spelling, Use.Read);
            Verify(file, expected);
        }

        static void SameStamp(ItemStamp expected, ItemStamp? actual) =>
            Assert.True(actual is { Id.OnServer: false } && actual == expected);

        static void Verify(Held file, MoveFixture expected)
        {
            var stamp = Stamp(file, Files);
            Assert.True(PermissionPair.PlainFile(stamp) && !stamp.Id.OnServer);
            Assert.Equal(expected.Main.LongLength, stamp.Size);
            SameStamp(expected.Stamp, stamp);
            Assert.True(expected.Permissions.Matches(ReadDacl(file.Handle)));
            Assert.True(Files.Streams(file, out var streams).Ok);
            Assert.Equal(expected.Leaf is null ? 1 : 2, streams.Count);
            Read("", expected.Main);
            Read(bud, expected.Bud);
            if (expected.Leaf is { } previous) Read(leaf, previous);

            void Read(string stream, byte[] wanted)
            {
                if (stream.Length > 0) Assert.Contains(new NamedStream(stream, wanted.LongLength), streams);
                var (actual, error) = PastCache(file, stream);
                Assert.Equal(0, error);
                Assert.Equal(wanted, actual);
            }
        }
    }
}

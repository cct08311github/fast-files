using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class VerifiedCopyTests
{
    private const string From = @"C:\trees", To = @"D:\acorns", Name = "fir.bin", Extra = ":twig:$DATA";
    private const string Start = From + @"\" + Name, Final = To + @"\" + Name;
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();

    public VerifiedCopyTests()
    {
        _disk.AddFolder(@"C:\", "trees");
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "acorns");
        _disk.AddFile(From, Name, "winter").Streams[Extra] = [1, 2, 3];
        // A source that cannot be removed: everything up to the removal runs, and both files stay to be looked at.
        _disk.AtChange = point => point == ChangePoint.Delete ? new(FsKind.AccessDenied, 5) : default;
    }

    private OperationRequest Move(params string[] names) =>
        new(OperationKind.Move, _disk.Choose(From, names.Length == 0 ? [Name] : names), To, null);
    private static Answers Answer(OperationPlan plan) => Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());
    private OperationPlan Plan(FileOperations ops) => ops.PrepareVerifiedMove(Move(), default);

    private sealed class Observe(Action<OperationProgress> receive) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => receive(value);
    }

    private ItemResult Run(Action<OperationProgress>? observe = null, CancellationToken stop = default)
    {
        var ops = new FileOperations(_disk, _journal);
        var plan = Plan(ops);
        return Assert.Single(ops.Execute(plan, Answer(plan), observe is null ? null : new Observe(observe), stop).Items);
    }

    [Theory]
    [InlineData("added")]
    [InlineData("longer")]
    [InlineData("unreadable")]
    [InlineData("after attributes")]
    [InlineData("unchanged")]
    [InlineData("same length")]
    [InlineData("same length stream")]
    [InlineData("attribute")]
    [InlineData("zone")]
    public void AnInterruptedCopyNeverDeletesAFileOnTheStrengthOfItsNameOrStreamSizes(string change)
    {
        var calls = new Faulty(_disk, _journal);
        var engine = new FileOperations(calls, calls);
        var plan = Plan(engine);
        using var stop = new CancellationTokenSource();
        var acted = false;
        const string other = ":added:$DATA";
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] == "Journal TempComplete") stop.Cancel();
            if (acted || !stop.IsCancellationRequested) return;
            // A change as late as the last lookup, after the copy's attributes were set.
            if (change == "after attributes" && calls.Names[^1] != "Open Look") return;
            var copy = _disk.Find(To + @"\" + _journal.Records[0].TempName)!;
            switch (change)
            {
                case "added" or "after attributes": copy.Streams[other] = [8]; break;
                case "longer": copy.Streams[Extra] = [1, 2, 3, 4]; break;
                case "unreadable": calls.Busy = name => name is "Streams" or "Open Look"; break;
                case "same length": copy.Data[0] = 0; break;
                case "same length stream": copy.Streams[Extra][1] = 99; break;
                case "attribute": copy.Attributes |= FileAttributes.Hidden; break;
                case "zone": copy.Streams[":Zone.Identifier:$DATA"] = [9]; break;
            }
            acted = true;
        };
        var result = Assert.Single(engine.Execute(plan, Answer(plan), null, stop.Token).Items);
        Assert.True(acted);
        Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
        Assert.Null(result.Undo);
        Assert.False(result.NotRecorded);
        Assert.Null(_disk.Find(Final));
        Assert.Equal("winter", _disk.Text(_disk.Find(Start)!));
        Assert.Equal(new byte[] { 1, 2, 3 }, _disk.Find(Start)!.Streams[Extra]);
        Assert.Equal(0, _disk.OpenHandles);
        var name = _journal.Records[0].TempName;
        var left = _disk.Find(To + @"\" + name);
        Assert.Equal(name, result.TempLeft);
        Assert.NotNull(left);
        Assert.Same(left, Assert.Single(_disk.Find(To)!.Children));
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete], _journal.Records.Select(r => r.Step));
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.DoesNotContain("Open ChangeFile", calls.Names);
        Assert.Equal(["Open Look"], calls.Names.Skip(calls.Names.IndexOf("Journal TempComplete") + 1));
        Assert.Equal(change == "same length" ? "\0inter" : "winter", _disk.Text(left));
        Assert.Equal(change == "attribute", left.Attributes.HasFlag(FileAttributes.Hidden));
        Assert.Equal(change is "added" or "after attributes" or "zone" ? 2 : 1, left.Streams.Count);
        if (change is "added" or "after attributes") Assert.Equal(new byte[] { 8 }, left.Streams[other]);
        if (change == "zone") Assert.Equal(new byte[] { 9 }, left.Streams[":Zone.Identifier:$DATA"]);
        Assert.Equal<byte>(change switch
        {
            "longer" => [1, 2, 3, 4],
            "same length stream" => [1, 99, 3],
            _ => [1, 2, 3],
        }, left.Streams[Extra]);
    }

    private FakeFiles.Node CheckTemporaryCopy(string? recorded, string? reported)
    {
        Assert.NotNull(reported);
        Assert.Equal(recorded, reported);
        var left = Assert.Single(_disk.Find(To)!.Children, c => c.Name != Name);
        Assert.Equal(reported, left.Name);
        Assert.Equal("winter", _disk.Text(left));
        Assert.Single(left.Streams);
        Assert.Equal(new byte[] { 1, 2, 3 }, left.Streams[Extra]);
        Assert.Equal(0, _disk.OpenHandles);
        return left;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 9)]
    [InlineData(1, 0)]
    [InlineData(313, 67)]
    [InlineData(1048593, 5001)]
    public void ReadBackChecksEveryByteOfBothStreams(int size, int more)
    {
        var source = _disk.Find(Start)!;
        var random = new Random(70);
        source.Data = new byte[size];
        random.NextBytes(source.Data);
        source.Streams[Extra] = new byte[more];
        random.NextBytes(source.Streams[Extra]);
        var progress = new List<OperationProgress>();
        var result = Run(progress.Add);
        Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable), (result.Outcome, result.Reason));
        Assert.False(result.NotRecorded);
        Assert.Null(result.Undo);
        Assert.Null(result.TempLeft);
        Assert.Same(source, _disk.Find(Start));
        var copy = _disk.Find(Final)!;
        Assert.NotSame(copy.Body, source.Body);
        Assert.Equal((source.Created, source.Modified), (copy.Created, copy.Modified));
        Assert.Equal(source.Data, copy.Data);
        if (more > 0) Assert.NotSame(source.Streams[Extra], copy.Streams[Extra]);
        Assert.Equal(source.Streams[Extra], copy.Streams[Extra]);
        Assert.Equal([Name], _disk.Find(To)!.Children.Select(c => c.Name));
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceKept],
            _journal.Records.Select(row => row.Step));
        Assert.All(_journal.Records, row => Assert.False(row.SameVolume || row.DidReplace));
        Assert.All(_journal.Records.TakeLast(2), row => Assert.NotNull(row.Result));
        var compared = progress.Where(p => p.Phase == OperationPhase.Comparing).ToArray();
        Assert.NotEmpty(compared);
        Assert.Equal(size + more, compared[0].Bytes);
        Assert.Equal(2L * (size + more), compared[^1].Bytes);
        Assert.Equal(0, progress[^1].Files);
        Assert.DoesNotContain(source.Open, h => !h.Dead);
        Assert.DoesNotContain(copy.Open, h => !h.Dead);
    }

    [Theory]
    [InlineData("source", false)]
    [InlineData("source", true)]
    [InlineData("target", false)]
    [InlineData("target", true)]
    public void AChangeWithIdenticalLengthAndTimestampsIsDetected(string which, bool named)
    {
        var acted = false;
        var result = Run(p =>
        {
            if (acted || p.Phase != OperationPhase.Comparing) return;
            var node = _disk.Find(which == "source" ? Start : Final)!;
            var data = named ? node.Streams[Extra] : node.Data;
            data[^1] ^= 1;
            acted = true;
        });
        Assert.True(acted);
        Assert.Equal((Outcome.Unknown, Reason.ContentsDiffer), (result.Outcome, result.Reason));
        Assert.Null(result.Undo);
        Assert.NotNull(_disk.Find(Start));
        Assert.NotNull(_disk.Find(Final));
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANewStreamDuringTheLastProgressUpdateInvalidatesTheComparison(bool onSource)
    {
        var acted = false;
        var result = Run(p =>
        {
            if (p.Phase != OperationPhase.Comparing || p.Bytes != 18 || acted) return;
            _disk.Find(onSource ? Start : Final)!.Streams[":later:$DATA"] = [7];
            acted = true;
        });
        Assert.True(acted);
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.Equal(onSource ? Reason.SourceChanged : Reason.ContentsDiffer, result.Reason);
        Assert.NotNull(_disk.Find(Start));
        Assert.NotNull(_disk.Find(Final));
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancellationDuringComparisonKeepsBothNamesAndStops(bool atStart)
    {
        using var stop = new CancellationTokenSource();
        var seen = new List<OperationProgress>();
        var result = Run(p =>
        {
            seen.Add(p);
            if (p.Phase == OperationPhase.Comparing && (atStart || p.Bytes == 18)) stop.Cancel();
        }, stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((Outcome.CopiedSourceKept, Reason.ComparisonCancelled), (result.Outcome, result.Reason));
        Assert.NotNull(_disk.Find(Start));
        Assert.NotNull(_disk.Find(Final));
        Assert.Equal(JournalStep.SourceKept, _journal.Records[^1].Step);
        Assert.Equal(OperationPhase.Cancelling, seen[^1].Phase);
        Assert.Single(seen, p => p.Phase == OperationPhase.Cancelling);
    }

    [Fact]
    public void NoImplicitMoveOrTransferRights()
    {
        var engine = new FileOperations(_disk, _journal);
        var before = _disk.Snapshot();
        var plan = Plan(engine);
        Assert.Equal(Reason.OtherVolume, Assert.Single(engine.Prepare(Move(), default).Items).Refused);
        Assert.Throws<ArgumentException>(() => engine.PrepareVerifiedMove(Move() with { Kind = OperationKind.Copy }, default));
        var plain = new Answers(new Dictionary<int, ConflictChoice>());
        Assert.Equal(Reason.NotConfirmed, Assert.Single(engine.Execute(plan, plain, null, default).Items).Reason);
        var answer = Answer(plan);
        Assert.Equal(Reason.NotConfirmed, Assert.Single(engine.Execute(plan with { }, answer, null, default).Items).Reason);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }


    [Fact]
    public void PlanIncludesBothPassesOverAllStreams()
    {
        _disk.AddFile(From, "oak.bin", "oak").Streams[":bough:$DATA"] = [10, 20];
        var engine = new FileOperations(_disk, _journal);
        var plan = engine.PrepareVerifiedMove(Move(Name, "oak.bin"), default);
        var progress = new List<OperationProgress>();
        var results = engine.Execute(plan, Answer(plan), new Observe(progress.Add), default);
        Assert.All(results.Items, r => Assert.Equal(Reason.SourceRemovalUnavailable, r.Reason));
        Assert.Equal(2 * (6 + 3 + 3 + 2), plan.Bytes);
        Assert.Equal(plan.Bytes, progress[^1].Bytes);
        Assert.Equal(0, progress[^1].Files);
        Assert.True(progress.Select(p => p.Bytes).SequenceEqual(progress.Select(p => p.Bytes).Order()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangesToTheListAfterPlanningStopBeforeWriting(bool sameLength)
    {
        var engine = new FileOperations(_disk, _journal);
        var plan = Plan(engine);
        var streams = _disk.Find(Start)!.Streams;
        if (sameLength) streams.Remove(Extra);
        streams[":replacement:$DATA"] = [1, 2, 3];
        var before = _disk.Snapshot();
        var result = Assert.Single(engine.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(Reason.SourceChanged, result.Reason);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }


    [Theory]
    [InlineData("Flush")]
    [InlineData("Journal Intended")]
    [InlineData("Journal TempComplete")]
    [InlineData("Journal Committed")]
    [InlineData("Journal SourceKept")]
    public void InterruptedBatchesReportWhichFileAndWhichRecordSurvived(string location)
    {
        var calls = ReferenceCalls();
        var at = calls.LastIndexOf(location) + 1;
        Assert.True(at > 0);
        var log = location.StartsWith("Journal ", StringComparison.Ordinal);
        var published = at > calls.IndexOf("Rename") + 1;
        _disk.AddFile(From, "oak.bin", "autumn");
        // Count execution only. Planning has no side effects and can use the unfaulted disk.
        var plan = new FileOperations(_disk, _journal).PrepareVerifiedMove(Move(Name, "oak.bin"), default);
        var faults = new Faulty(_disk, _journal, at, Fault.Refused);
        var ops = new FileOperations(faults, faults);
        var results = ops.Execute(plan, Answer(plan), null, default).Items;
        Assert.Equal(location, faults.Names[at - 1]);
        Assert.Equal(2, results.Count);
        var first = results[0];
        Assert.Equal(log, first.NotRecorded);
        Assert.Null(first.Undo);
        Assert.Equal(published, _disk.Find(Final) is not null);
        if (published)
        {
            Assert.Equal("winter"u8.ToArray(), _disk.Find(Final)!.Data);
            Assert.Equal(_disk.Find(Start)!.Streams[Extra], _disk.Find(Final)!.Streams[Extra]);
            Assert.Null(first.TempLeft);
            Assert.Equal(location == "Journal SourceKept" ? Outcome.CopiedSourceKept : Outcome.Unknown, first.Outcome);
            Assert.Equal(location switch
            {
                "Journal SourceKept" => Reason.SourceRemovalUnavailable,
                "Journal Committed" => Reason.JournalFailed,
                _ => Reason.SystemError,
            }, first.Reason);
        }
        else
        {
            Assert.Equal((Outcome.Failed, Reason.JournalFailed), (first.Outcome, first.Reason));
            if (location == "Journal TempComplete")
            {
                var record = Assert.Single(_journal.Records);
                Assert.Equal(JournalStep.Intended, record.Step);
                CheckTemporaryCopy(record.TempName, first.TempLeft);
            }
            else
            {
                Assert.Null(first.TempLeft);
                Assert.Empty(_journal.Records);
                Assert.Empty(_disk.Find(To)!.Children);
            }
        }
        Assert.Equal(0, _disk.OpenHandles);
        if (log)
        {
            Assert.Equal(Reason.JournalFailed, results[1].Reason);
            Assert.Null(_disk.Find(To + @"\oak.bin"));
            Assert.DoesNotContain(_journal.Records, r => r.Number != 0);
        }
        else if (first.Outcome == Outcome.Unknown)
        {
            // After an unknown result nothing further is touched.
            Assert.Equal((Outcome.Failed, first.Reason), (results[1].Outcome, results[1].Reason));
            Assert.Null(_disk.Find(To + @"\oak.bin"));
        }
        else
        {
            Assert.Equal(Reason.SourceRemovalUnavailable, results[1].Reason);
            Assert.Equal("autumn"u8.ToArray(), _disk.Find(To + @"\oak.bin")!.Data);
        }
        Assert.Equal("winter"u8.ToArray(), _disk.Find(Start)!.Data);
        Assert.Equal("autumn"u8.ToArray(), _disk.Find(From + @"\oak.bin")!.Data);
    }

    private static List<string> ReferenceCalls()
    {
        var trial = new VerifiedCopyTests();
        var trace = new Faulty(trial._disk, trial._journal);
        var ops = new FileOperations(trace, trace);
        var plan = trial.Plan(new FileOperations(trial._disk, trial._journal));
        var result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(Reason.SourceRemovalUnavailable, result.Reason);
        Assert.Single(trace.Names, "Delete");
        Assert.DoesNotContain("Open ReadShared", trace.Names);
        Assert.Contains("Open ReadForMove", trace.Names);
        return trace.Names;
    }

    [Fact]
    public void FailureAtEveryCallNeverRemovesTheSourceOrAnnouncesAMove()
    {
        var calls = ReferenceCalls();
        var checks = new TransferFaultChecks(calls);
        foreach (var fault in new[] { Fault.Refused, Fault.CrashBefore, Fault.CrashAfter })
        for (var at = 1; at <= calls.Count; at++)
        {
            var trial = new VerifiedCopyTests();
            var source = trial._disk.Find(Start)!;
            var plan = trial.Plan(new FileOperations(trial._disk, trial._journal));
            var faults = new Faulty(trial._disk, trial._journal, at, fault);
            var ops = new FileOperations(faults, faults);
            ItemResult? result = null;
            try
            {
                result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
                Assert.NotEqual(Outcome.Done, result.Outcome);
                Assert.Null(result.Undo);
                if (fault == Fault.Refused)
                {
                    var name = calls[at - 1];
                    Assert.Equal(name.StartsWith("Journal ", StringComparison.Ordinal), result.NotRecorded);
                }
            }
            catch (Crash) when (faults.Crashed) { }
            checks.Check(at, fault, faults, trial._journal, result, source, trial._disk.Find(To)!, Name,
                trial._disk.Find(Final) is not null, trial._disk.Find(Start) is null);
            Assert.Equal(0, trial._disk.OpenHandles);
            Assert.Same(source, trial._disk.Find(Start));
            Assert.Equal("winter"u8.ToArray(), source.Data);
            Assert.Equal(new byte[] { 1, 2, 3 }, source.Streams[Extra]);
            Assert.DoesNotContain(trial._journal.Records, r => r.Step is JournalStep.SourceRemoved or JournalStep.Finished);
            if (trial._disk.Find(Final) is { } copy)
            {
                Assert.Equal(source.Data, copy.Data);
                Assert.Equal(source.Streams[Extra], copy.Streams[Extra]);
            }
        }
    }

    [Fact]
    public void FileJournalClosesAnAttemptAsCopiedWithSourceRetained()
    {
        using var box = Sandbox.Create();
        FileJournalTests.CreateSettings(box.Root);
        using var journal = new FileJournal(box.Root);
        var ops = new FileOperations(_disk, journal);
        var plan = Plan(ops);
        var item = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(Outcome.CopiedSourceKept, item.Outcome);
        Assert.False(item.NotRecorded);
        var history = FileJournal.Read(box.Root, journal.Id);
        Assert.Equal(JournalProblem.None, history.Problem);
        Assert.Empty(history.Unfinished);
        Assert.True(history.Records[^1].ContentsVerified);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceKept],
            history.Records.Select(r => r.Step));
        Assert.NotEqual(Guid.Empty, Assert.Single(history.Records.Select(r => r.Attempt).Distinct()));
    }


    [Theory]
    [InlineData("link")]
    [InlineData("hard link")]
    [InlineData("locked")]
    [InlineData("created")]
    [InlineData("changed")]
    [InlineData("modified")]
    [InlineData("encrypted")]
    [InlineData("offline")]
    [InlineData("readonly")]
    public void SourceIsCheckedAgainWhenExecutionStarts(string change)
    {
        var ops = new FileOperations(_disk, _journal);
        var plan = Plan(ops);
        var source = _disk.Find(Start)!;
        using var writer = change == "locked" ? new FakeFiles.Handle(source, FakeFiles.Right.Write, FakeFiles.Right.All) : null;
        switch (change)
        {
            case "link": source.Tag = 0xA000000C; source.Attributes |= FileAttributes.ReparsePoint; break;
            case "hard link": _disk.HardLink(From, "oak.bin", source); break;
            case "created": source.Created = 0; break;
            case "changed": source.Changed = 0; break;
            case "modified": source.Modified = 0; break;
            case "encrypted": source.Attributes |= FileAttributes.Encrypted; break;
            case "offline": source.Attributes |= FileAttributes.Offline; break;
            case "readonly": source.Attributes |= FileAttributes.ReadOnly; break;
        }
        var before = _disk.Snapshot();
        var result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
        Assert.True(result.Outcome is Outcome.Refused or Outcome.Failed);
        Assert.Equal(change switch
        {
            "locked" => Reason.InUse,
            "link" or "modified" => Reason.SourceChanged,
            "created" or "changed" => Reason.NoValidTime,
            "offline" => Reason.OnlineOnly,
            _ => Reason.NotSupported,
        }, result.Reason);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
        Assert.Null(_disk.Find(Final));
        Assert.Equal(writer is null ? 0 : 1, _disk.OpenHandles);
    }

    [Fact]
    public void ANameTakenAfterPlanningLeavesTheNewcomerAlone()
    {
        var engine = new FileOperations(_disk, _journal);
        var plan = Plan(engine);
        var other = _disk.AddFile(To, Name, "oak");
        var before = _disk.Snapshot();
        var result = Assert.Single(engine.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(Reason.NameTaken, result.Reason);
        Assert.Same(other, _disk.Find(Final));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public void KeepingBothVerifiesTheAlternateNameOnly()
    {
        var other = _disk.AddFile(To, Name, "oak");
        var engine = new FileOperations(_disk, _journal);
        var plan = Plan(engine);
        var answer = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.KeepBoth });
        var result = Assert.Single(engine.Execute(plan, answer, null, default).Items);
        Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable), (result.Outcome, result.Reason));
        Assert.Equal("fir (2).bin", result.AlternateName);
        Assert.Same(other, _disk.Find(Final));
        Assert.Equal("oak", _disk.Text(other));
        Assert.Equal("winter", _disk.Text(_disk.Find(To + @"\fir (2).bin")!));
        Assert.All(_journal.Records, r => Assert.Equal(result.AlternateName, r.TargetName));
        Assert.NotNull(_disk.Find(Start));
    }

    [Theory]
    [InlineData("Flush")]
    [InlineData("Journal TempComplete")]
    public void ACancelledCopyReportsTheTemporaryFileAndLeavesTheLastRecordPending(string phase)
    {
        using var box = Sandbox.Create();
        FileJournalTests.CreateSettings(box.Root);
        using var stop = new CancellationTokenSource();
        Guid id;
        string? reported;
        using (var journal = new FileJournal(box.Root))
        {
            id = journal.Id;
            var disk = new Faulty(_disk, journal);
            var ops = new FileOperations(disk, disk);
            var plan = Plan(ops);
            disk.Meanwhile = _ =>
            {
                if (disk.Names[^1] == phase) stop.Cancel();
            };
            var result = Assert.Single(ops.Execute(plan, Answer(plan), null, stop.Token).Items);
            Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
            Assert.False(result.NotRecorded);
            Assert.Null(result.Undo);
            Assert.DoesNotContain("Delete", disk.Names);
            reported = result.TempLeft;
        }
        var history = FileJournal.Read(box.Root, id);
        Assert.Equal(JournalProblem.None, history.Problem);
        var pending = Assert.Single(history.Unfinished);
        Assert.Equal(phase == "Flush" ? JournalStep.Intended : JournalStep.TempComplete, pending.Step);
        Assert.False(pending.ContentsVerified);
        CheckTemporaryCopy(pending.TempName, reported);
        Assert.Equal("winter", _disk.Text(_disk.Find(Start)!));
        Assert.Equal(new byte[] { 1, 2, 3 }, _disk.Find(Start)!.Streams[Extra]);
        Assert.Null(_disk.Find(Final));
    }

    [Fact]
    public void AFailedCopyWithNoTemporaryFileCanCloseItsAttempt()
    {
        _disk.Find(To)!.Volume.Free = 0;
        var result = Run();
        Assert.Equal(Reason.DiskFull, result.Reason);
        Assert.Null(result.TempLeft);
        Assert.Empty(_disk.Find(To)!.Children);
        Assert.Equal(JournalStep.Failed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 700001)]
    [InlineData(false, 1048575)]
    [InlineData(false, 1048576)]
    [InlineData(true, 0)]
    [InlineData(true, 700001)]
    [InlineData(true, 1048575)]
    [InlineData(true, 1048576)]
    public void DetectAnEarlierMismatchOnEitherSideOfTheReadBoundary(bool named, int index)
    {
        var source = _disk.Find(Start)!;
        if (named) source.Streams[Extra] = new byte[1048603];
        else source.Data = new byte[1048603];
        var changed = false;
        var result = Run(p =>
        {
            if (changed || p.Phase != OperationPhase.Comparing) return;
            var final = _disk.Find(Final)!;
            var data = named ? final.Streams[Extra] : final.Data;
            data[index] = 42;
            changed = true;
        });
        Assert.True(changed);
        Assert.Equal((Outcome.Unknown, Reason.ContentsDiffer), (result.Outcome, result.Reason));
        Assert.Same(source, _disk.Find(Start));
        Assert.Equal(0, (named ? source.Streams[Extra] : source.Data)[index]);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Fact]
    public void EvenAnExplicitOverwriteCannotReplaceTheExistingFile()
    {
        var old = _disk.AddFile(To, Name, "oak");
        var before = _disk.Snapshot();
        var engine = new FileOperations(_disk, _journal);
        var plan = Plan(engine);
        var answer = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Overwrite });
        var result = Assert.Single(engine.Execute(plan, answer, null, default).Items);
        Assert.Equal((Outcome.Refused, Reason.NotSupported), (result.Outcome, result.Reason));
        Assert.Same(old, _disk.Find(Final));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }

    [Theory]
    [InlineData("cancel", JournalStep.SourceKept)]
    [InlineData("collision", JournalStep.TempComplete)]
    [InlineData("temp flush", JournalStep.Intended)]
    [InlineData("placed flush", JournalStep.TempComplete)]
    [InlineData("committed crash", JournalStep.Committed)]
    [InlineData("different", JournalStep.Committed)]
    public void UnverifiedCopiesSurviveARestartForInspection(string when, JournalStep expected)
    {
        using var box = Sandbox.Create();
        FileJournalTests.CreateSettings(box.Root);
        using var stop = new CancellationTokenSource();
        var calls = ReferenceCalls();
        var interrupt = when switch
        {
            "temp flush" => calls.IndexOf("Flush") + 1,
            "placed flush" => calls.LastIndexOf("Flush") + 1,
            "committed crash" => calls.IndexOf("Journal Committed") + 1,
            _ => 0,
        };
        Guid id;
        var source = _disk.Find(Start)!;
        string? reported;
        using (var journal = new FileJournal(box.Root))
        {
            id = journal.Id;
            var fault = when == "committed crash" ? Fault.CrashAfter : Fault.Refused;
            var disk = new Faulty(_disk, journal, interrupt, fault);
            var plan = Plan(new FileOperations(_disk, journal));
            var ops = new FileOperations(disk, disk);
            disk.Meanwhile = _ =>
            {
                if (when == "collision" && disk.Names[^1] == "Rename") _disk.AddFile(To, Name, "later");
            };
            var observe = new Observe(p =>
            {
                if (p.Phase != OperationPhase.Comparing) return;
                if (when == "cancel") stop.Cancel();
                if (when == "different") _disk.Find(Final)!.Streams[Extra][0] = 77;
            });
            var item = Assert.Single(ops.Execute(plan, Answer(plan), observe, stop.Token).Items);
            Assert.Equal(when switch
            {
                "collision" => Reason.NameTaken,
                "different" => Reason.ContentsDiffer,
                "cancel" => Reason.ComparisonCancelled,
                "committed crash" => Reason.JournalFailed,
                _ => Reason.SystemError,
            }, item.Reason);
            reported = item.TempLeft;
            Assert.Null(item.Undo);
            Assert.DoesNotContain("Delete", disk.Names);
            Assert.Equal(when == "committed crash", item.NotRecorded);
            Assert.Equal(when switch
            {
                "collision" or "temp flush" => Outcome.Failed,
                "cancel" => Outcome.CopiedSourceKept,
                _ => Outcome.Unknown,
            }, item.Outcome);
        }
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Same(source, _disk.Find(Start));
        Assert.Equal("winter", _disk.Text(source));
        Assert.Equal(new byte[] { 1, 2, 3 }, source.Streams[Extra]);
        var history = FileJournal.Read(box.Root, id);
        Assert.Equal(JournalProblem.None, history.Problem);
        var pending = Assert.Single(history.Unfinished);
        Assert.Equal(expected, pending.Step);
        Assert.False(pending.ContentsVerified);
        Assert.Equal(Name, pending.TargetName);
        if (when is "temp flush" or "collision")
        {
            CheckTemporaryCopy(pending.TempName, reported);
            if (when == "collision") Assert.Equal("later", _disk.Text(_disk.Find(Final)!));
            else Assert.Null(_disk.Find(Final));
            return;
        }
        Assert.Null(reported);
        var placed = Assert.Single(_disk.Find(To)!.Children);
        Assert.Same(placed, _disk.Find(Final));
        Assert.Equal(source.Data, placed.Data);
        Assert.Equal(when == "different" ? new byte[] { 77, 2, 3 } : source.Streams[Extra], placed.Streams[Extra]);
    }

    [Fact]
    public void ATemporaryFileThatBecameReadOnlyIsLeftWithItsAttributes()
    {
        var disk = new Faulty(_disk, _journal);
        var ops = new FileOperations(disk, disk);
        var source = _disk.Find(Start)!;
        var plan = Plan(ops);
        FakeFiles.Node? temp = null;
        disk.Meanwhile = _ =>
        {
            if (disk.Names[^1] != "Open Finish" || temp is not null) return;
            temp = _disk.Find(To + @"\" + _journal.Records[0].TempName)!;
            temp.Attributes |= FileAttributes.ReadOnly;
        };
        var result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal((Outcome.Failed, Reason.SystemError), (result.Outcome, result.Reason));
        Assert.NotNull(temp);
        var record = Assert.Single(_journal.Records);
        Assert.Equal(JournalStep.Intended, record.Step);
        Assert.Same(temp, CheckTemporaryCopy(record.TempName, result.TempLeft));
        Assert.True(temp.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.DoesNotContain("Delete", disk.Names);
        Assert.DoesNotContain("Open ChangeFile", disk.Names);
        Assert.Null(_disk.Find(Final));
        Assert.Same(source, _disk.Find(Start));
        Assert.Equal("winter", _disk.Text(source));
        Assert.Equal(new byte[] { 1, 2, 3 }, source.Streams[Extra]);
    }
}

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
    }

    private OperationRequest Move(params string[] names) =>
        new(OperationKind.Move, _disk.Choose(From, names.Length == 0 ? [Name] : names), To, null);
    private static Answers Answer(OperationPlan plan) => Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());
    private OperationPlan Plan(FileOperations ops) => ops.PrepareCrossVolume(Move(), default);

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
        Assert.DoesNotContain(progress, p => p.Phase == OperationPhase.RemovingSource);
        var compared = progress.Where(p => p.Phase == OperationPhase.Comparing).ToArray();
        Assert.NotEmpty(compared);
        Assert.Equal(size + more, compared[0].Bytes);
        Assert.Equal(2L * (size + more), compared[^1].Bytes);
        Assert.Equal(1, progress[^1].Files);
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
        Assert.Throws<ArgumentException>(() => engine.PrepareCrossVolume(Move() with { Kind = OperationKind.Copy }, default));
        var plain = new Answers(new Dictionary<int, ConflictChoice>());
        Assert.Equal(Reason.NotConfirmed, Assert.Single(engine.Execute(plan, plain, null, default).Items).Reason);
        var answer = Answer(plan);
        Assert.Equal(Reason.NotConfirmed, Assert.Single(engine.Execute(plan with { }, answer, null, default).Items).Reason);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }


    [Theory]
    [InlineData(FileAttributes.Normal)]
    [InlineData(FileAttributes.Hidden)]
    public void ClosingTheRenameHandleCanSetArchive(FileAttributes original)
    {
        _disk.Find(Start)!.Attributes = original;
        var result = Run();
        Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable), (result.Outcome, result.Reason));
        Assert.Equal((original & ~FileAttributes.Normal) | FileAttributes.Archive, _disk.Find(Final)!.Attributes);
        Assert.Equal(_disk.Find(Final)!.Attributes, _journal.Records[^1].Result!.Attributes);
        Assert.Equal(original, _disk.Find(Start)!.Attributes);
    }

    [Fact]
    public void PlanIncludesBothPassesOverAllStreams()
    {
        _disk.AddFile(From, "oak.bin", "oak").Streams[":bough:$DATA"] = [10, 20];
        var engine = new FileOperations(_disk, _journal);
        var plan = engine.PrepareCrossVolume(Move(Name, "oak.bin"), default);
        var progress = new List<OperationProgress>();
        var results = engine.Execute(plan, Answer(plan), new Observe(progress.Add), default);
        Assert.All(results.Items, r => Assert.Equal(Reason.SourceRemovalUnavailable, r.Reason));
        Assert.Equal(2 * (6 + 3 + 3 + 2), plan.Bytes);
        Assert.Equal(plan.Bytes, progress[^1].Bytes);
        Assert.Equal(2, progress[^1].Files);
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
    [InlineData("Open Finish")]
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
        var plan = new FileOperations(_disk, _journal).PrepareCrossVolume(Move(Name, "oak.bin"), default);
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
            if (location == "Journal Intended")
            {
                Assert.Null(first.TempLeft);
                Assert.Empty(_disk.Find(To)!.Children);
            }
            else
            {
                Assert.NotNull(first.TempLeft);
                Assert.Equal(first.TempLeft, Assert.Single(_disk.Find(To)!.Children).Name);
                Assert.Equal(_journal.Records[0].TempName, first.TempLeft);
            }
        }
        Assert.Equal(0, _disk.OpenHandles);
        if (log)
        {
            Assert.Equal(Reason.JournalFailed, results[1].Reason);
            Assert.Null(_disk.Find(To + @"\oak.bin"));
            Assert.DoesNotContain(_journal.Records, r => r.Number != 0);
        }
        else
        {
            Assert.Equal(Reason.SourceRemovalUnavailable, results[1].Reason);
            Assert.Equal("autumn"u8.ToArray(), _disk.Find(To + @"\oak.bin")!.Data);
        }
        Assert.Equal("winter"u8.ToArray(), _disk.Find(Start)!.Data);
        Assert.Equal("autumn"u8.ToArray(), _disk.Find(From + @"\oak.bin")!.Data);
        Assert.DoesNotContain("Delete", faults.Names);
    }

    private static List<string> ReferenceCalls()
    {
        var trial = new VerifiedCopyTests();
        var trace = new Faulty(trial._disk, trial._journal);
        var ops = new FileOperations(trace, trace);
        var plan = trial.Plan(new FileOperations(trial._disk, trial._journal));
        var result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(Reason.SourceRemovalUnavailable, result.Reason);
        Assert.DoesNotContain("Delete", trace.Names);
        Assert.DoesNotContain("Open ReadShared", trace.Names);
        Assert.Contains("Open ReadForMove", trace.Names);
        return trace.Names;
    }

    [Fact]
    public void FailureAtEveryCallNeverRemovesTheSourceOrAnnouncesAMove()
    {
        var calls = ReferenceCalls();
        // The last proof recheck follows the last name check. Its boolean result deliberately
        // reports the loss of a valid proof rather than authorising a later retry.
        var recheck = calls.IndexOf("CheckHandle", calls.LastIndexOf("Open Look")) + 1;
        Assert.True(recheck > 0);
        foreach (var fault in new[] { Fault.Refused, Fault.CrashBefore, Fault.CrashAfter })
        for (var at = 1; at <= calls.Count; at++)
        {
            var trial = new VerifiedCopyTests();
            var source = trial._disk.Find(Start)!;
            var plan = trial.Plan(new FileOperations(trial._disk, trial._journal));
            var faults = new Faulty(trial._disk, trial._journal, at, fault);
            var ops = new FileOperations(faults, faults);
            try
            {
                var result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
                Assert.NotEqual(Outcome.Done, result.Outcome);
                Assert.Null(result.Undo);
                if (fault == Fault.Refused)
                {
                    var name = calls[at - 1];
                    var published = at > calls.IndexOf("Rename") + 1;
                    var expected = name switch
                    {
                        "Journal SourceKept" => (Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable),
                        "Journal Committed" => (Outcome.Unknown, Reason.JournalFailed),
                        "Journal Intended" or "Journal TempComplete" => (Outcome.Failed, Reason.JournalFailed),
                        "KeepsStreams" => (Outcome.Refused, Reason.CannotKeepStreams),
                        "CreateAnchor" => (Outcome.Refused, Reason.TargetTakesNoFiles),
                        "Copy started" or "Copy stream" or "Copy progress" => (Outcome.Failed, Reason.Cancelled),
                        _ when !published => (Outcome.Failed, Reason.SystemError),
                        _ when at >= recheck => (Outcome.Unknown, Reason.ContentsDiffer),
                        _ => (Outcome.Unknown, Reason.SystemError),
                    };
                    Assert.Equal((at, name, expected), (at, name, (result.Outcome, result.Reason)));
                    Assert.Equal(name.StartsWith("Journal ", StringComparison.Ordinal), result.NotRecorded);
                    var temporary = Assert.Single(trial._disk.Find(To)!.Children.Select(c => c.Name)
                        .Where(n => n != Name).DefaultIfEmpty());
                    Assert.Equal(temporary, result.TempLeft);
                }
            }
            catch (Crash) when (faults.Crashed) { }
            Assert.Equal(calls[at - 1], faults.Names[at - 1]);
            Assert.DoesNotContain("Delete", faults.Names);
            if (fault == Fault.Refused) Assert.Equal(0, trial._disk.OpenHandles);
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
    [InlineData("fat", false)]
    [InlineData("fat", true)]
    [InlineData("exfat", false)]
    [InlineData("exfat", true)]
    [InlineData("no streams", false)]
    [InlineData("no streams", true)]
    [InlineData("server", false)]
    [InlineData("server", true)]
    [InlineData("unknown", false)]
    [InlineData("unknown", true)]
    public void BothVolumesMustBeLocalAndSupportTheChecks(string gap, bool onSource)
    {
        var volume = _disk.Find(onSource ? From : To)!.Volume;
        switch (gap)
        {
            case "fat": volume.FileSystem = "FAT32"; break;
            case "exfat": volume.FileSystem = "exFAT"; break;
            case "no streams": volume.KeepsStreams = false; break;
            case "server": volume.OnServer = true; break;
            case "unknown": volume.GivesIds = false; break;
        }
        var before = _disk.Snapshot();
        var ops = new FileOperations(_disk, _journal);
        var plan = Plan(ops);
        var refused = Assert.Single(plan.Items).Refused;
        Assert.Equal(gap switch
        {
            "no streams" => Reason.CannotKeepStreams,
            "unknown" => Reason.UnknownIdentity,
            _ => Reason.NotSupported,
        }, refused);
        Assert.Equal(0, plan.Bytes);
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), Confirmed.LosesStreams);
        var result = Assert.Single(ops.Execute(plan, answers, null, default).Items);
        Assert.Equal((Outcome.Refused, refused), (result.Outcome, result.Reason));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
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
    [InlineData("attributes")]
    [InlineData("identity")]
    [InlineData("changed")]
    [InlineData("links")]
    public void NoOtherChangeMayPassTheReopenCheck(string change)
    {
        var disk = new Faulty(_disk, _journal);
        var ops = new FileOperations(disk, disk);
        var acted = false;
        disk.Meanwhile = _ =>
        {
            if (disk.Names[^1] != "Open Finish" || _disk.Find(Final) is not { } copy) return;
            acted = true;
            switch (change)
            {
                case "attributes": copy.Attributes |= FileAttributes.Hidden; break;
                case "identity": copy.Id++; break;
                case "changed": copy.Changed++; break;
                case "links": _disk.HardLink(To, "oak.bin", copy); break;
            }
        };
        var plan = Plan(ops);
        var result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
        Assert.True(acted);
        Assert.Equal((Outcome.Unknown, Reason.TargetChanged), (result.Outcome, result.Reason));
        Assert.NotNull(_disk.Find(Start));
        Assert.NotNull(_disk.Find(Final));
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void LeaveUnexpectedDataOnAnInterruptedTemporaryCopy()
    {
        var disk = new Faulty(_disk, _journal);
        var ops = new FileOperations(disk, disk);
        var plan = Plan(ops);
        using var stop = new CancellationTokenSource();
        disk.Meanwhile = _ =>
        {
            if (disk.Names[^1] != "Journal TempComplete") return;
            var temp = _disk.Find(To + @"\" + _journal.Records[0].TempName)!;
            temp.Streams[":added:$DATA"] = [8];
            stop.Cancel();
        };
        var result = Assert.Single(ops.Execute(plan, Answer(plan), null, stop.Token).Items);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(Outcome.Cancelled, result.Outcome);
        Assert.NotNull(result.TempLeft);
        Assert.Equal(_journal.Records[0].TempName, result.TempLeft);
        Assert.Equal(new byte[] { 8 }, _disk.Find(To + @"\" + result.TempLeft)!.Streams[":added:$DATA"]);
        Assert.Null(_disk.Find(Final));
        Assert.NotNull(_disk.Find(Start));
        Assert.DoesNotContain("Delete", disk.Names);
    }

    [Theory]
    [InlineData("Flush", JournalStep.Intended)]
    [InlineData("Journal TempComplete", JournalStep.TempComplete)]
    public void ACancelledTemporaryFileStaysVisibleOnReload(string phase, JournalStep expected)
    {
        using var box = Sandbox.Create();
        FileJournalTests.CreateSettings(box.Root);
        using var stop = new CancellationTokenSource();
        Guid id;
        string? temp;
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
            Assert.Equal(Outcome.Cancelled, result.Outcome);
            Assert.NotNull(result.TempLeft);
            temp = result.TempLeft;
        }
        var history = FileJournal.Read(box.Root, id);
        Assert.Equal(JournalProblem.None, history.Problem);
        var pending = Assert.Single(history.Unfinished);
        Assert.Equal((expected, temp), (pending.Step, pending.TempName));
        Assert.NotNull(_disk.Find(To + @"\" + temp));
        Assert.NotNull(_disk.Find(Start));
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
            Assert.DoesNotContain("Delete", disk.Names);
            Assert.Equal(when switch
            {
                "collision" => Reason.NameTaken,
                "different" => Reason.ContentsDiffer,
                "cancel" => Reason.ComparisonCancelled,
                "committed crash" => Reason.JournalFailed,
                _ => Reason.SystemError,
            }, item.Reason);
            Assert.Equal(when is "temp flush" or "collision", item.TempLeft is not null);
            Assert.Equal(when == "committed crash", item.NotRecorded);
            Assert.NotEqual(Outcome.Done, item.Outcome);
        }
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Same(source, _disk.Find(Start));
        Assert.Equal("winter", _disk.Text(source));
        var history = FileJournal.Read(box.Root, id);
        Assert.Equal(JournalProblem.None, history.Problem);
        var pending = Assert.Single(history.Unfinished);
        Assert.Equal(expected, pending.Step);
        Assert.False(pending.ContentsVerified);
        Assert.Equal(Name, pending.TargetName);
        if (when is "temp flush" or "collision")
        {
            var temp = _disk.Find(To + @"\" + pending.TempName);
            Assert.NotNull(temp);
            Assert.Equal(source.Data, temp.Data);
            Assert.Equal(source.Streams[Extra], temp.Streams[Extra]);
            if (when == "collision") Assert.Equal("later", _disk.Text(_disk.Find(Final)!));
            else Assert.Null(_disk.Find(Final));
        }
        else Assert.NotNull(_disk.Find(Final));
    }

    [Fact]
    public void NewlyReadOnlyTemporaryFileIsPreservedWithItsRestriction()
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
        Assert.Equal(temp.Name, result.TempLeft);
        Assert.Same(temp, _disk.Find(To + @"\" + result.TempLeft));
        Assert.True(temp.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(source.Data, temp.Data);
        Assert.Equal(source.Streams[Extra], temp.Streams[Extra]);
        Assert.DoesNotContain("SetBasic", disk.Names);
        Assert.Null(_disk.Find(Final));
        Assert.Same(source, _disk.Find(Start));
        Assert.Equal("winter", _disk.Text(source));
        Assert.Equal(new byte[] { 1, 2, 3 }, source.Streams[Extra]);
    }
}

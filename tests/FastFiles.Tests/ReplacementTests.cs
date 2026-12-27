using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class ReplacementTests
{
    private const string Name = "fir.bin", Existing = "Fir.bin", From = @"C:\grove", Start = From + @"\" + Name;
    private const string Bud = ":bud:$DATA", Previous = ":previous:$DATA";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly FakeFiles.Node _source, _old;
    private readonly string _to, _final;
    private readonly FileOperations _engine;

    public ReplacementTests() : this(true) { }

    private ReplacementTests(bool across)
    {
        _disk.AddFolder(@"C:\", "grove");
        if (across) _disk.AddVolume(@"D:\", 2);
        _to = _disk.AddFolder(across ? @"D:\" : @"C:\", "woods").Path;
        _final = _to + @"\" + Existing;
        _source = _disk.AddFile(From, Name, "spring");
        _old = _disk.AddFile(_to, Existing, "winter");
        _source.Streams[Bud] = [2, 3, 5];
        _old.Streams[Previous] = [7, 11];
        _old.Protected = true;
        _old.Access = FakeFiles.Everyone(0, 7);
        _engine = new(_disk, _journal);
    }

    private OperationPlan Plan(bool moving = true) => _engine.PrepareInteractive(new(
        moving ? OperationKind.Move : OperationKind.Copy, _disk.Choose(From, Name), _to, null), default);

    private static Answers Answer(OperationPlan plan) =>
        Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Overwrite }, Confirmed.KeepsOldPermissions);

    private sealed class Receive(Action<OperationProgress> action) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => action(value);
    }

    private ItemResult Run(OperationPlan plan, CancellationToken stop = default, Action<OperationProgress>? progress = null,
        FileOperations? engine = null)
    {
        Assert.True(Assert.Single(plan.Items).Conflict!.MayOverwrite);
        var result = (engine ?? _engine).Execute(plan, Answer(plan), progress is null ? null : new Receive(progress), stop);
        Assert.Equal(plan.Id, result.Id);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal(0, _disk.ReservedFiles);
        var one = Assert.Single(result.Items);
        Assert.Null(one.Undo);
        return one;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void AConfirmedReplacementChangesOnlyTheRequestedNames(bool across, bool moving)
    {
        var e = new ReplacementTests(across);
        var plan = e.Plan(moving);
        var reports = new List<OperationProgress>();
        var result = e.Run(plan, progress: reports.Add);
        Assert.Equal((Outcome.Done, Reason.None, false, null as string),
            (result.Outcome, result.Reason, result.NotRecorded, result.TempLeft));
        Assert.False(result.SourceChangedAfterCopy);
        Assert.Single(e._disk.TransferCalls, p => p == TransferPoint.Replace);
        Assert.Single(e._disk.TransferCalls, p => p == TransferPoint.VerifyReplacement);
        Assert.Equal(moving ? 1 : 0, e._disk.TransferCalls.Count(p => p == TransferPoint.Mark));
        Assert.Equal(moving ? 1 : 0, e._disk.TransferCalls.Count(p => p == TransferPoint.VerifyAbsent));
        Assert.Equal(plan.Bytes, reports[^1].Bytes);
        Assert.True(reports.Select(p => p.Bytes).SequenceEqual(reports.Select(p => p.Bytes).Order()));
        Assert.Equal(moving, reports.Any(p => p.Phase == OperationPhase.Comparing));
        var placed = Assert.Single(e._disk.Find(e._to)!.Children);
        Assert.Equal(Existing, placed.Name);
        Assert.NotSame(e._old, placed);
        Assert.Equal(e._source.Data, placed.Data);
        Assert.Equal(e._source.Streams[Bud], placed.Streams[Bud]);
        Assert.DoesNotContain(Previous, placed.Streams.Keys);
        Assert.True(placed.Protected);
        Assert.Equal(e._old.Access!.Aces, placed.Access!.Aces);
        Assert.Equal(e._source.Modified, placed.Modified);
        if (moving)
        {
            Assert.Null(e._disk.Find(Start));
            Assert.Equal(e._source.Created, placed.Created);
        }
        else
        {
            Assert.Same(e._source, e._disk.Find(Start));
            Assert.NotEqual(e._source.Created, placed.Created);
        }
        Assert.Equal(moving
            ? new[] { JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceRemoved, JournalStep.Finished }
            : [JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.Finished],
            e._journal.Records.Select(r => r.Step));
        Assert.All(e._journal.Records, r =>
        {
            Assert.Equal(Existing, r.TargetName);
            Assert.Equal((UInt128)e._old.Id, r.Replaced!.Id.File);
            Assert.Equal(r.Step is JournalStep.Committed or JournalStep.SourceRemoved or JournalStep.Finished, r.DidReplace);
        });
    }

    private void Originals()
    {
        Assert.Same(_source, _disk.Find(Start));
        Assert.Same(_old, _disk.Find(_final));
        Assert.Equal("spring", _disk.Text(_source));
        Assert.Equal("winter", _disk.Text(_old));
        Assert.Equal(new byte[] { 2, 3, 5 }, _source.Streams[Bud]);
        Assert.Equal(new byte[] { 7, 11 }, _old.Streams[Previous]);
        Assert.True(_old.Protected);
        Assert.Equal(FakeFiles.Everyone(0, 7).Aces, _old.Access!.Aces);
        Assert.DoesNotContain(_journal.Records, row => row.DidReplace ||
            row.Step is JournalStep.Committed or JournalStep.SourceRemoved or JournalStep.Finished);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OneWrongBitInEitherComparisonPreventsAllPublication(bool afterRename, bool namedStream)
    {
        var plan = Plan();
        var injected = 0;
        var files = new Faulty(_disk, _journal)
        {
            WrongFirstBit = (file, stream) =>
            {
                if (file is not FakeFiles.Handle handle || handle.Node == _source
                    || stream != (namedStream ? Bud : "") || (file.ComparisonVersion != 0) != afterRename) return false;
                injected++;
                return true;
            }
        };
        var result = Run(plan, engine: new(files, files));
        Assert.Equal(1, injected);
        Assert.Equal((Outcome.Refused, Reason.ContentsDiffer), (result.Outcome, result.Reason));
        Assert.Equal(afterRename, _disk.TransferCalls.Contains(TransferPoint.Replace));
        Assert.NotNull(result.TempLeft);
        Assert.Equal(_journal.Records[^1].TempName, result.TempLeft);
        Assert.Equal(JournalStep.TempComplete, _journal.Records[^1].Step);
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Single(_disk.TransferCalls, call => call == TransferPoint.RolledBack);
        Originals();
    }

    [Theory]
    [InlineData(TransferPoint.OpenOriginal, false)]
    [InlineData(TransferPoint.OpenOriginal, true)]
    [InlineData(TransferPoint.Replaced, false)]
    [InlineData(TransferPoint.Replaced, true)]
    [InlineData(TransferPoint.Marked, true)]
    public void CancellationBeforeCommitRollsBackAllStagedChanges(TransferPoint point, bool moving)
    {
        using var cancel = new CancellationTokenSource();
        _disk.AtTransfer = at =>
        {
            if (at == point) cancel.Cancel();
            return default;
        };
        var result = Run(Plan(moving), cancel.Token);
        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
        Assert.Equal(point == TransferPoint.Marked, _disk.TransferCalls.Contains(TransferPoint.Mark));
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Single(_disk.TransferCalls, call => call == TransferPoint.RolledBack);
        Assert.NotNull(result.TempLeft);
        Assert.Equal(_journal.Records[^1].TempName, result.TempLeft);
        Originals();
    }

    [Theory]
    [InlineData("before comparison")]
    [InlineData("after rename")]
    [InlineData("before marking")]
    public void CancellationDuringAReportCannotAuthorizeRemoval(string moment)
    {
        using var cancel = new CancellationTokenSource();
        var reports = new List<OperationProgress>();
        var result = Run(Plan(), cancel.Token, p =>
        {
            reports.Add(p);
            var after = _disk.TransferCalls.Contains(TransferPoint.Replaced);
            var interrupt = moment == "before marking" ? p.Phase == OperationPhase.RemovingSource
                : p.Phase == OperationPhase.Comparing && (moment == "after rename") == after;
            if (interrupt) cancel.Cancel();
        });
        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal(Outcome.Cancelled, result.Outcome);
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Equal(OperationPhase.Cancelling, reports[^1].Phase);
        Assert.Single(reports, p => p.Phase == OperationPhase.Cancelling);
        Originals();
    }

    [Theory]
    [InlineData(TransferPoint.Begin)]
    [InlineData(TransferPoint.OpenSource)]
    [InlineData(TransferPoint.OpenCopy)]
    [InlineData(TransferPoint.OpenOriginal)]
    [InlineData(TransferPoint.Replace)]
    [InlineData(TransferPoint.Replaced)]
    [InlineData(TransferPoint.Mark)]
    [InlineData(TransferPoint.Marked)]
    [InlineData(TransferPoint.Commit)]
    [InlineData(TransferPoint.Committed)]
    [InlineData(TransferPoint.VerifyReplacement)]
    [InlineData(TransferPoint.VerifyAbsent)]
    public void ATransactionErrorMustNeverRetryOrReportSuccess(TransferPoint fail)
    {
        _disk.AtTransfer = at => at == fail ? new(FsKind.ConnectionLost, 59) : default;
        var result = Run(Plan());
        Assert.Single(_disk.TransferCalls, at => at == fail);
        Assert.Equal(59, result.WindowsError);
        Assert.NotEqual(Outcome.Done, result.Outcome);
        if (fail is TransferPoint.Commit or TransferPoint.Committed or TransferPoint.VerifyReplacement or TransferPoint.VerifyAbsent)
        {
            Assert.Equal(Outcome.Unknown, result.Outcome);
            Assert.Single(_disk.TransferCalls, at => at == TransferPoint.Commit);
            Assert.DoesNotContain(TransferPoint.Rollback, _disk.TransferCalls);
            Assert.Equal(JournalStep.TempComplete, _journal.Records[^1].Step);
        }
        else Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        if (fail is TransferPoint.Committed or TransferPoint.VerifyReplacement or TransferPoint.VerifyAbsent)
        {
            Assert.Null(_disk.Find(Start));
            Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
            Assert.Equal(_source.Streams[Bud], _disk.Find(_final)!.Streams[Bud]);
        }
        else Originals();
    }

    [Theory]
    [InlineData(false, TransferPoint.Rollback)]
    [InlineData(true, TransferPoint.Rollback)]
    [InlineData(false, TransferPoint.RolledBack)]
    [InlineData(true, TransferPoint.RolledBack)]
    public void AnUnconfirmedRollbackIsNotAConfirmedCancellation(bool moving, TransferPoint fail)
    {
        using var stop = new CancellationTokenSource();
        _disk.AtTransfer = at =>
        {
            if (at == TransferPoint.Replaced) stop.Cancel();
            return at == fail ? new(FsKind.Other, 33) : default;
        };
        var result = Run(Plan(moving), stop.Token);
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.Equal(33, result.WindowsError);
        Assert.Equal(JournalStep.TempComplete, _journal.Records[^1].Step);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Originals();
    }

    [Theory]
    [InlineData("ID")]
    [InlineData("new stream")]
    [InlineData("writer")]
    [InlineData("map")]
    [InlineData("renamed")]
    [InlineData("new rights")]
    [InlineData("cannot set rights")]
    [InlineData("more links")]
    [InlineData("new timestamp")]
    [InlineData("stream length")]
    public void RejectChangesBetweenAnswerAndExecution(string change)
    {
        foreach (var source in new[] { false, true })
        {
            var e = new ReplacementTests();
            var plan = e.Plan();
            var file = source ? e._source : e._old;
            IHeld? writer = null;
            switch (change)
            {
                case "ID": file.Id++; break;
                case "new stream": file.Streams[":late:$DATA"] = [1]; break;
                case "writer":
                    Assert.True(e._disk.HoldFolder(file.Parent!.Path, out var folder).Ok);
                    using (folder)
                        Assert.True(e._disk.Open(folder!, file.Name, Use.Finish, out writer).Ok);
                    break;
                case "map": e._disk.WritableViews.Add(file.Body); break;
                case "renamed": file.Name = "FIR.bin"; break;
                case "new rights": file.Access = FakeFiles.Everyone(0, 3); break;
                case "cannot set rights": e._disk.RefusePermissionChange = true; break;
                case "more links": e._disk.HardLink(file.Parent!.Path, "alias.bin", file); break;
                case "new timestamp": file.Changed++; break;
                case "stream length": file.Streams[source ? Bud : Previous] = [13]; break;
            }
            using (writer)
            {
                var result = Assert.Single(e._engine.Execute(plan, Answer(plan), null, default).Items);
                var why = change switch
                {
                    "writer" or "map" => Reason.InUse,
                    "new rights" or "cannot set rights" => Reason.CannotKeepPermissions,
                    "more links" when source => Reason.NotSupported,
                    _ => source ? Reason.SourceChanged : Reason.TargetChanged,
                };
                Assert.Equal((Outcome.Refused, why), (result.Outcome, result.Reason));
                Assert.DoesNotContain(TransferPoint.Replace, e._disk.TransferCalls);
                Assert.DoesNotContain(TransferPoint.Commit, e._disk.TransferCalls);
                Assert.Same(e._old, e._disk.Find(e._final));
                Assert.Same(e._source, e._disk.Find(Start));
            }
            Assert.Equal(0, e._disk.OpenHandles);
            Assert.Equal(0, e._disk.ReservedFiles);
        }
    }

    private (List<string> Calls, int BeforeCommit) Trace(bool moving)
    {
        var baseline = new ReplacementTests();
        var files = new Faulty(baseline._disk, baseline._journal);
        var before = -1;
        baseline._disk.AtTransfer = at =>
        {
            if (at == TransferPoint.Commit) before = files.Calls;
            return default;
        };
        var result = baseline.Run(baseline.Plan(moving), engine: new(files, files));
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.InRange(before, 1, files.Calls - 1);
        Assert.Contains("MatchPermissions", files.Names);
        Assert.Contains("Flush", files.Names);
        Assert.DoesNotContain("Open ReadShared", files.Names);
        Assert.DoesNotContain("Delete", files.Names);
        Assert.Equal(moving, files.Names.Contains("Read"));
        return (files.Names, before);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailuresAtEveryCallNeverLoseTheSourceOrTheOnlyVerifiedCopy(bool moving)
    {
        var (calls, before) = Trace(moving);
        foreach (var fault in new[] { Fault.Refused, Fault.CrashBefore, Fault.CrashAfter })
        for (var n = 1; n <= calls.Count; n++)
        {
            var trial = new ReplacementTests();
            var plan = trial.Plan(moving);
            var files = new Faulty(trial._disk, trial._journal, n, fault);
            ItemResult? result = null;
            try
            {
                result = Assert.Single(new FileOperations(files, files).Execute(plan, Answer(plan), null, default).Items);
            }
            catch (Crash) when (files.Crashed) { }
            var call = calls[n - 1];
            Assert.Equal((n, call), (n, files.Names[n - 1]));
            Assert.Equal(0, trial._disk.OpenHandles);
            Assert.Equal(0, trial._disk.ReservedFiles);
            Assert.DoesNotContain("Delete", files.Names);
            Assert.DoesNotContain("Open ReadShared", files.Names);
            Assert.DoesNotContain("Rename", files.Names);
            Assert.Equal((n, call, fault, n > before),
                (n, call, fault, trial._disk.TransferCalls.Contains(TransferPoint.Committed)));
            if (n <= before) trial.Originals();
            else
            {
                var final = trial._disk.Find(trial._final)!;
                Assert.NotSame(trial._old, final);
                Assert.Equal(trial._source.Data, final.Data);
                Assert.Equal(trial._source.Streams[Bud], final.Streams[Bud]);
                Assert.True(final.Protected);
                Assert.Equal(trial._old.Access!.Aces, final.Access!.Aces);
                Assert.DoesNotContain(Previous, final.Streams.Keys);
                if (moving) Assert.Null(trial._disk.Find(Start));
                else Assert.Same(trial._source, trial._disk.Find(Start));
            }
            if (fault != Fault.Refused)
            {
                Assert.True(files.Crashed);
                continue;
            }
            Assert.NotNull(result);
            Assert.Null(result.Undo);
            Assert.Equal(call.StartsWith("Journal ", StringComparison.Ordinal), result.NotRecorded);
            if (n <= before) Assert.NotEqual(Outcome.Done, result.Outcome);
            else if (result.NotRecorded) Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
            else Assert.Equal(Outcome.Unknown, result.Outcome);
        }
    }

    [Theory]
    [InlineData(JournalStep.Intended)]
    [InlineData(JournalStep.TempComplete)]
    [InlineData(JournalStep.Committed)]
    [InlineData(JournalStep.SourceRemoved)]
    [InlineData(JournalStep.Finished)]
    public void JournalFailureStopsTheRestOfAnApprovedBatch(JournalStep fail)
    {
        var (calls, _) = Trace(true);
        var index = calls.IndexOf("Journal " + fail) + 1;
        Assert.True(index > 0);
        const string second = "willow.bin";
        var other = _disk.AddFile(From, second, "sun");
        var old = _disk.AddFile(_to, second, "mist");
        var plan = _engine.PrepareInteractive(new(OperationKind.Move, _disk.Choose(From, Name, second), _to, null), default);
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, true));
        var answers = dialog.Confirm(Confirmed.KeepsOldPermissions);
        Assert.Equal(ConflictChoice.Overwrite, answers.For(1));
        var files = new Faulty(_disk, _journal, index, Fault.Refused);
        var result = new FileOperations(files, files).Execute(plan, answers, null, default);
        Assert.Equal(2, result.Items.Count);
        Assert.True(result.Items[0].NotRecorded);
        Assert.Equal(Reason.JournalFailed, result.Items[1].Reason);
        Assert.Single(_disk.TransferCalls, call => call == TransferPoint.Begin);
        Assert.Same(other, _disk.Find(other.Path));
        Assert.Same(old, _disk.Find(old.Path));
        Assert.DoesNotContain(_journal.Records, r => r.Number == 1 || r.Step == fail || r.Step == JournalStep.Finished);
        if (fail is JournalStep.Intended or JournalStep.TempComplete)
        {
            Assert.Equal(Reason.JournalFailed, result.Items[0].Reason);
            Originals();
        }
        else
        {
            Assert.Equal(Outcome.Done, result.Items[0].Outcome);
            Assert.Null(_disk.Find(Start));
            Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
        }
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal(0, _disk.ReservedFiles);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AFinalBitInAnotherBlockIsCheckedInBothPasses(bool named, bool second)
    {
        var bytes = new byte[2 * 1024 * 1024 + 17];
        new Random(88).NextBytes(bytes);
        if (named) _source.Streams[Bud] = bytes;
        else _source.Data = bytes;
        var injected = 0;
        var files = new Faulty(_disk, _journal)
        {
            WrongAtEnd = (file, stream, at, read) =>
            {
                if (at + read != bytes.LongLength || at <= 0 || read <= 1 || stream != (named ? Bud : "") || file is not FakeFiles.Handle handle
                    || handle.Node == _source || second != (file.ComparisonVersion == 1)) return false;
                injected++;
                return true;
            }
        };
        var result = Run(Plan(), engine: new(files, files));
        Assert.Equal(1, injected);
        Assert.Equal(Reason.ContentsDiffer, result.Reason);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Same(_old, _disk.Find(_final));
        Assert.Equal(second, _disk.TransferCalls.Contains(TransferPoint.Replaced));
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
    }

    [Theory]
    [InlineData("source stream")]
    [InlineData("source id")]
    [InlineData("original stream")]
    [InlineData("original id")]
    [InlineData("original access")]
    [InlineData("original protected")]
    [InlineData("prepared stream")]
    [InlineData("prepared id")]
    [InlineData("prepared access")]
    public void InspectAgainAfterReservingThePreparedFile(string change)
    {
        var acted = false;
        _disk.AtTransfer = at =>
        {
            if (at != TransferPoint.OpenOriginal) return default;
            acted = true;
            Assert.Equal(JournalStep.TempComplete, _journal.Records[^1].Step);
            var ready = Assert.Single(_disk.Find(_to)!.Children, n => n.Name == _journal.Records[^1].TempName);
            switch (change)
            {
                case "source stream": _source.Streams[":new:$DATA"] = [4]; break;
                case "source id": _source.Id++; break;
                case "original stream": _old.Streams[":new:$DATA"] = [4]; break;
                case "original id": _old.Id++; break;
                case "original access": _old.Access = FakeFiles.Everyone(0, 3); break;
                case "original protected": _old.Protected = false; break;
                case "prepared stream": ready.Streams[":new:$DATA"] = [4]; break;
                case "prepared id": ready.Id++; break;
                case "prepared access": ready.Access = FakeFiles.Everyone(0, 3); break;
            }
            return default;
        };
        var result = Run(Plan());
        Assert.True(acted);
        Assert.NotEqual(Outcome.Done, result.Outcome);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Same(_old, _disk.Find(_final));
        Assert.Equal("spring", _disk.Text(_source));
        Assert.Equal("winter", _disk.Text(_old));
        Assert.Equal(3, _source.Streams[Bud].Length);
        Assert.Equal(2, _old.Streams[Previous].Length);
        Assert.NotNull(result.TempLeft);
        // Exact ACEs on the prepared file and the protection bit are checked inside Replace, before any rename.
        Assert.Equal(change is "prepared access" or "original protected", _disk.TransferCalls.Contains(TransferPoint.Replace));
        Assert.Equal(change switch
        {
            "source stream" or "source id" => Reason.SourceChanged,
            "original access" => Reason.CannotKeepPermissions,
            "prepared access" or "original protected" => Reason.VerificationLost,
            _ => Reason.TargetChanged,
        }, result.Reason);
        Assert.DoesNotContain(TransferPoint.Replaced, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
    }

    [Theory]
    [InlineData(false, TransferPoint.Commit)]
    [InlineData(true, TransferPoint.Commit)]
    [InlineData(false, TransferPoint.Committed)]
    [InlineData(true, TransferPoint.Committed)]
    public void AStopAfterCommitStartsMustNotHideACompletedChange(bool moving, TransferPoint point)
    {
        using var stop = new CancellationTokenSource();
        _disk.AtTransfer = at =>
        {
            if (at == point) stop.Cancel();
            return default;
        };
        var result = Run(Plan(moving), stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Equal(moving, _disk.Find(Start) is null);
        Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
        Assert.Equal(_source.Streams[Bud], _disk.Find(_final)!.Streams[Bud]);
        Assert.Equal(JournalStep.Finished, _journal.Records[^1].Step);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Committed);
        Assert.DoesNotContain(TransferPoint.Rollback, _disk.TransferCalls);
    }

    [Theory]
    [InlineData(false, TransferPoint.Commit)]
    [InlineData(true, TransferPoint.Commit)]
    [InlineData(false, TransferPoint.Committed)]
    [InlineData(true, TransferPoint.Committed)]
    [InlineData(false, TransferPoint.VerifyReplacement)]
    [InlineData(true, TransferPoint.VerifyReplacement)]
    [InlineData(true, TransferPoint.VerifyAbsent)]
    public void DoNotActOnAnyMoreConflictsAfterAnUnknownResult(bool moving, TransferPoint fail)
    {
        const string next = "willow.bin";
        var second = _disk.AddFile(From, next, "sun");
        var target = _disk.AddFile(_to, next, "mist");
        var plan = _engine.PrepareInteractive(new(moving ? OperationKind.Move : OperationKind.Copy,
            _disk.Choose(From, Name, next), _to, null), default);
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, true));
        var answers = dialog.Confirm(Confirmed.KeepsOldPermissions);
        Assert.Equal(ConflictChoice.Overwrite, answers.For(1));
        _disk.AtTransfer = at => at == fail ? new(FsKind.Other, 33) : default;
        var result = _engine.Execute(plan, answers, null, default);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal((Outcome.Unknown, 33, false), (result.Items[0].Outcome, result.Items[0].WindowsError, result.Items[0].NotRecorded));
        Assert.Equal((Outcome.Failed, Reason.SystemError), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.Single(_disk.TransferCalls, at => at == TransferPoint.Begin);
        Assert.Single(_disk.TransferCalls, at => at == TransferPoint.Commit);
        Assert.DoesNotContain(TransferPoint.Rollback, _disk.TransferCalls);
        Assert.Equal(JournalStep.TempComplete, _journal.Records[^1].Step);
        Assert.All(_journal.Records, r => Assert.Equal(0, r.Number));
        Assert.Same(second, _disk.Find(From + @"\" + next));
        Assert.Same(target, _disk.Find(_to + @"\" + next));
        Assert.Equal("sun", _disk.Text(second));
        Assert.Equal("mist", _disk.Text(target));
        Assert.All(result.Items, item => Assert.Null(item.Undo));
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal(0, _disk.ReservedFiles);
    }

    [Theory]
    [InlineData("renamed")]
    [InlineData("modified")]
    [InlineData("new object")]
    [InlineData("parent renamed")]
    [InlineData("parent replaced")]
    public void AnObservedSourceChangeAfterCommitDoesNotEraseEvidenceOfACompletedCopy(string change)
    {
        var plan = Plan(moving: false);
        _disk.AtTransfer = point =>
        {
            if (point != TransferPoint.Committed) return default;
            if (change == "renamed") _source.Name = "later.bin";
            else if (change == "modified") _source.Changed++;
            else if (change == "parent renamed") _source.Parent!.Name = "pine";
            else if (change == "parent replaced") _source.Parent!.Id++;
            else _source.Id++;
            return default;
        };
        var result = Run(plan);
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Equal(Reason.None, result.Reason);
        Assert.Null(result.TempLeft);
        Assert.True(result.SourceChangedAfterCopy);
        Assert.True(_journal.Records[^1].DidReplace);
        Assert.Equal(JournalStep.Finished, _journal.Records[^1].Step);
        Assert.Equal("spring", _disk.Text(_disk.Find(_final)!));
        Assert.Equal("spring", _disk.Text(_source));
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Rollback, _disk.TransferCalls);
    }

    [Fact]
    public void AConfirmedCopyWithAChangedSourceProtectsTheNextDestinationInTheBatch()
    {
        var next = _disk.AddFile(From, "rowan.bin", "source");
        var untouched = _disk.AddFile(_to, next.Name, "target");
        var plan = _engine.PrepareInteractive(new(OperationKind.Copy,
            _disk.Choose(From, Name, next.Name), _to, null), default);
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, true));
        var answers = dialog.Confirm(Confirmed.KeepsOldPermissions);
        Assert.Equal(ConflictChoice.Overwrite, answers.For(1));
        _disk.AtTransfer = point =>
        {
            if (point == TransferPoint.Committed) _source.Changed++;
            return default;
        };
        var result = _engine.Execute(plan, answers, null, default);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal(Outcome.Done, result.Items[0].Outcome);
        Assert.True(result.Items[0].SourceChangedAfterCopy);
        Assert.Equal((Outcome.Failed, Reason.PriorSourceChanged), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.False(result.Items[1].SourceChangedAfterCopy);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Begin);
        Assert.Same(untouched, _disk.Find(_to + @"\rowan.bin"));
        Assert.Same(next, _disk.Find(From + @"\rowan.bin"));
        Assert.Equal("target", _disk.Text(untouched));
        Assert.Equal("source", _disk.Text(next));
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal(0, _disk.ReservedFiles);
    }

    [Fact]
    public void ANameReusedAfterAMoveIsNeverRemovedAgain()
    {
        FakeFiles.Node? later = null;
        _disk.AtTransfer = point =>
        {
            if (point == TransferPoint.Committed) later = _disk.AddFile(From, Name, "new arrival");
            return default;
        };
        var result = Run(Plan());
        Assert.NotNull(later);
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.False(result.SourceChangedAfterCopy);
        Assert.Same(later, _disk.Find(Start));
        Assert.Equal("new arrival", _disk.Text(later));
        Assert.Equal("spring", _disk.Text(_disk.Find(_final)!));
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Mark);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Commit);
        Assert.Equal(JournalStep.TempComplete, _journal.Records[^1].Step);
        Assert.DoesNotContain(TransferPoint.Rollback, _disk.TransferCalls);
    }

    [Theory]
    [InlineData(false, "Stamp")]
    [InlineData(false, "FinalPath")]
    [InlineData(true, "Stamp")]
    [InlineData(true, "FinalPath")]
    public void LosingAnAnswerDuringAnyPostCommitCheckPreservesItsCodeAndStopsTheBatch(bool moving, string query)
    {
        var (calls, before) = Trace(moving);
        var last = calls.IndexOf("Journal Committed");
        var offsets = Enumerable.Range(before, last - before).Where(i => calls[i] == query).ToArray();
        Assert.True(offsets.Length >= 3);
        foreach (var offset in offsets)
        {
            var e = new ReplacementTests();
            var next = e._disk.AddFile(From, "fern.bin", "source");
            var target = e._disk.AddFile(e._to, next.Name, "target");
            var plan = e._engine.PrepareInteractive(new(moving ? OperationKind.Move : OperationKind.Copy,
                e._disk.Choose(From, Name, next.Name), e._to, null), default);
            var dialog = e._engine.DecideConflicts(plan);
            Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, true));
            var answers = dialog.Confirm(Confirmed.KeepsOldPermissions);
            Assert.Equal(ConflictChoice.Overwrite, answers.For(1));
            var files = new Faulty(e._disk, e._journal, offset + 1, Fault.Lost);
            var result = new FileOperations(files, files).Execute(plan, answers, null, default);
            Assert.Equal(query, files.Names[offset]);
            Assert.Equal(2, result.Items.Count);
            Assert.Equal((Outcome.Unknown, Reason.ConnectionLost, 59),
                (result.Items[0].Outcome, result.Items[0].Reason, result.Items[0].WindowsError));
            Assert.Equal((Outcome.Failed, Reason.ConnectionLost), (result.Items[1].Outcome, result.Items[1].Reason));
            Assert.Single(e._disk.TransferCalls, p => p == TransferPoint.Commit);
            Assert.DoesNotContain(TransferPoint.Rollback, e._disk.TransferCalls);
            Assert.Equal(JournalStep.TempComplete, e._journal.Records[^1].Step);
            Assert.Equal("spring", e._disk.Text(e._disk.Find(e._final)!));
            Assert.Same(next, e._disk.Find(From + @"\fern.bin"));
            Assert.Same(target, e._disk.Find(e._to + @"\fern.bin"));
            Assert.Equal("target", e._disk.Text(target));
            Assert.Equal(0, e._disk.OpenHandles);
            Assert.Equal(0, e._disk.ReservedFiles);
        }
    }
}

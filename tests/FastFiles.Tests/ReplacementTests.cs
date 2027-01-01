using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed partial class ReplacementTests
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

    private sealed class Listening(IOperationJournal journal, Action<JournalRecord> before) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            before(record);
            journal.Write(record);
        }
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
        Assert.Single(e._disk.Changes, p => p == ChangePoint.Replace);
        Assert.Equal(moving ? 1 : 0, e._disk.Changes.Count(p => p == ChangePoint.Delete));
        Assert.Equal(plan.Bytes, reports[^1].Bytes);
        Assert.True(reports.Select(p => p.Bytes).SequenceEqual(reports.Select(p => p.Bytes).Order()));
        Assert.Contains(reports, p => p.Phase == OperationPhase.Comparing);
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

    private FakeFiles.Node CheckTemporaryCopy(ItemResult result, JournalStep step = JournalStep.TempComplete,
        bool empty = false)
    {
        Assert.NotNull(result.TempLeft);
        Assert.Null(result.Undo);
        Assert.Equal(step, _journal.Records[^1].Step);
        Assert.Equal(_journal.Records[^1].TempName, result.TempLeft);
        var copy = Assert.Single(_disk.Find(_to)!.Children, n => n.Name == result.TempLeft);
        Assert.NotSame(_old.Body, copy.Body);
        Assert.NotSame(_source.Body, copy.Body);
        if (empty)
        {
            Assert.Empty(copy.Data);
            Assert.Empty(copy.Streams);
        }
        else
        {
            Assert.Equal(_source.Data, copy.Data);
            Assert.Equal(_source.Streams[Bud], copy.Streams[Bud]);
            Assert.Single(copy.Streams);
            if (step == JournalStep.TempComplete)
            {
                Assert.Equal(_old.Protected, copy.Protected);
                Assert.Equal(_old.Access!.Aces, copy.Access!.Aces);
            }
        }
        return copy;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OneWrongBitInEitherComparisonStopsBeforeWhatFollows(bool afterRename, bool namedStream)
    {
        var plan = Plan();
        var injected = 0;
        var files = new Faulty(_disk, _journal)
        {
            WrongFirstBit = (file, stream) =>
            {
                if (file is not FakeFiles.Handle handle || handle.Node == _source || handle.Node == _old || stream != (namedStream ? Bud : "")
                    || _disk.Changes.Contains(ChangePoint.Replaced) != afterRename) return false;
                injected++;
                return true;
            }
        };
        var result = Run(plan, engine: new(files, files));
        Assert.Equal(1, injected);
        Assert.Equal((afterRename ? Outcome.Unknown : Outcome.Refused, Reason.ContentsDiffer),
            (result.Outcome, result.Reason));
        Assert.Equal(afterRename, _disk.Changes.Contains(ChangePoint.Replace));
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        if (afterRename)
        {
            Assert.Null(result.TempLeft);
            Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
            Assert.Same(_source, _disk.Find(Start));
            var copy = Assert.Single(_disk.Find(_to)!.Children);
            Assert.Same(copy, _disk.Find(_final));
            Assert.Equal(_source.Data, copy.Data);
            Assert.Single(copy.Streams);
            Assert.Equal(_source.Streams[Bud], copy.Streams[Bud]);
        }
        else
        {
            Originals();
            CheckTemporaryCopy(result);
            Assert.Equal(2, _disk.Find(_to)!.Children.Count);
        }
    }

    [Theory]
    [InlineData(JournalStep.Intended, true)]
    [InlineData(JournalStep.Intended, false)]
    [InlineData(JournalStep.TempComplete, true)]
    [InlineData(JournalStep.TempComplete, false)]
    public void CancellationBeforeTheRenameChangesNeitherName(JournalStep step, bool moving)
    {
        using var cancel = new CancellationTokenSource();
        var journal = new Listening(_journal, row =>
        {
            if (row.Step == step) cancel.Cancel();
        });
        var result = Run(Plan(moving), cancel.Token, engine: new(_disk, journal));
        Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
        Assert.Empty(_disk.Changes);
        if (step == JournalStep.Intended)
        {
            Assert.Null(result.TempLeft);
            Assert.Single(_disk.Find(_to)!.Children);
            Assert.Equal([JournalStep.Intended, JournalStep.Failed], _journal.Records.Select(r => r.Step));
        }
        else
        {
            CheckTemporaryCopy(result);
            Assert.Equal(2, _disk.Find(_to)!.Children.Count);
        }
        Originals();
    }

    [Theory]
    [InlineData("before comparison")]
    [InlineData("after rename")]
    [InlineData("before removing")]
    public void CancellationDuringAReportCannotAuthorizeRemoval(string moment)
    {
        using var cancel = new CancellationTokenSource();
        var reports = new List<OperationProgress>();
        var result = Run(Plan(), cancel.Token, p =>
        {
            reports.Add(p);
            var after = _disk.Changes.Contains(ChangePoint.Replaced);
            var interrupt = moment == "before removing" ? p.Phase == OperationPhase.RemovingSource
                : p.Phase == OperationPhase.Comparing && (moment == "after rename") == after;
            if (interrupt) cancel.Cancel();
        });
        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal(moment == "before comparison" ? Outcome.Cancelled : Outcome.CopiedSourceKept, result.Outcome);
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        Assert.Single(reports, p => p.Phase == OperationPhase.Cancelling);
        Assert.Equal(OperationPhase.Cancelling, reports[^1].Phase);
        Assert.True(reports.Select(p => p.Bytes).SequenceEqual(reports.Select(p => p.Bytes).Order()));
        if (moment == "before comparison")
        {
            Assert.Equal(Reason.Cancelled, result.Reason);
            Originals();
            CheckTemporaryCopy(result);
        }
        else
        {
            Assert.Null(result.TempLeft);
            Assert.Equal(Reason.ComparisonCancelled, result.Reason);
            Assert.Equal(JournalStep.SourceKept, _journal.Records[^1].Step);
            Assert.False(_journal.Records[^1].ContentsVerified);
            Assert.Same(_source, _disk.Find(Start));
            Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
        }
    }

    [Theory]
    [InlineData((int)FsKind.AccessDenied, Outcome.Refused, Reason.InUse)]
    [InlineData((int)FsKind.InUse, Outcome.Refused, Reason.InUse)]
    [InlineData((int)FsKind.DiskFull, Outcome.Failed, Reason.DiskFull)]
    [InlineData((int)FsKind.ConnectionLost, Outcome.Failed, Reason.ConnectionLost)]
    [InlineData((int)FsKind.Other, Outcome.Failed, Reason.SystemError)]
    public void AFailedRenameIsNeverTriedAgain(int kind, Outcome outcome, Reason reason)
    {
        foreach (var moving in new[] { false, true })
        {
            var e = new ReplacementTests();
            e._disk.AtChange = at => at == ChangePoint.Replace ? new((FsKind)kind, 33) : default;
            var result = e.Run(e.Plan(moving));
            Assert.Equal((outcome, reason, 33), (result.Outcome, result.Reason, result.WindowsError));
            Assert.Equal(new[] { ChangePoint.Replace }, e._disk.Changes);
            e.CheckTemporaryCopy(result);
            Assert.Equal(2, e._disk.Find(e._to)!.Children.Count);
            e.Originals();
        }
    }

    [Theory]
    [InlineData((int)FsKind.ConnectionLost, false)]
    [InlineData((int)FsKind.ConnectionLost, true)]
    [InlineData((int)FsKind.Other, false)]
    [InlineData((int)FsKind.Other, true)]
    [InlineData((int)FsKind.DiskFull, false)]
    [InlineData((int)FsKind.DiskFull, true)]
    public void AnErrorThatHidesARenameIsSettledByLookingOnce(int kind, bool moving)
    {
        _disk.AtChange = at => at == ChangePoint.Replaced ? new((FsKind)kind, 59) : default;
        var result = Run(Plan(moving));
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Single(_disk.Changes, p => p == ChangePoint.Replace);
        Assert.Equal(moving, _disk.Find(Start) is null);
        Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
    }

    [Theory]
    [InlineData(false, "id")]
    [InlineData(false, "link")]
    [InlineData(true, "id")]
    [InlineData(true, "link")]
    public void AChangedIdentityOrNewLinkCannotSettleALostRenameReply(bool moving, string change)
    {
        FakeFiles.Node? placed = null;
        _disk.AtChange = point =>
        {
            if (point != ChangePoint.Replaced) return default;
            placed = _disk.Find(_final)!;
            if (change == "id") placed.Id++;
            else _disk.HardLink(_to, "alias.bin", placed);
            return new(FsKind.ConnectionLost, 59);
        };
        var result = Run(Plan(moving));
        Assert.NotNull(placed);
        Assert.Equal((Outcome.Unknown, Reason.ConnectionLost, 59), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Equal([ChangePoint.Replace, ChangePoint.Replaced], _disk.Changes);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete], _journal.Records.Select(r => r.Step));
        Assert.False(result.NotRecorded);
        Assert.Null(result.TempLeft);
        Assert.Null(_disk.Find(_to + @"\" + _journal.Records[^1].TempName));
        Assert.Same(_source, _disk.Find(Start));
        Assert.Equal("spring", _disk.Text(_source));
        Assert.Equal(new byte[] { 2, 3, 5 }, _source.Streams[Bud]);
        Assert.Same(placed, _disk.Find(_final));
        Assert.Equal(_source.Data, placed.Data);
        Assert.Single(placed.Streams);
        Assert.Equal(_source.Streams[Bud], placed.Streams[Bud]);
        Assert.Equal(_old.Access!.Aces, placed.Access!.Aces);
        Assert.Equal(_old.Protected, placed.Protected);
        if (change == "link") Assert.Same(placed.Body, _disk.Find(_to + @"\alias.bin")!.Body);
    }

    [Theory]
    [InlineData("another file under the name", true)]
    [InlineData("nothing under the name", true)]
    [InlineData("no temporary file", true)]
    [InlineData("another file under the name", false)]
    public void ARenameErrorThatCannotBeSettledIsUnknown(string found, bool moving)
    {
        _disk.AtChange = at =>
        {
            if (at != ChangePoint.Replace) return default;
            var temp = Assert.Single(_disk.Find(_to)!.Children, n => n.Name == _journal.Records[^1].TempName);
            if (found == "no temporary file") temp.Name = "elsewhere";
            else _old.Name = "away";
            if (found == "another file under the name") _disk.AddFile(_to, Existing, "stranger");
            return new(FsKind.Other, 33);
        };
        var result = Run(Plan(moving));
        Assert.Equal((Outcome.Unknown, 33), (result.Outcome, result.WindowsError));
        Assert.Equal(new[] { ChangePoint.Replace }, _disk.Changes);
        Assert.Equal(JournalStep.TempComplete, _journal.Records[^1].Step);
        if (found == "no temporary file")
        {
            Assert.Null(result.TempLeft);
            Assert.Null(_disk.Find(_to + @"\" + _journal.Records[^1].TempName));
            var moved = _disk.Find(_to + @"\elsewhere")!;
            Assert.Equal(_source.Data, moved.Data);
            Assert.Equal(_source.Streams[Bud], moved.Streams[Bud]);
        }
        else CheckTemporaryCopy(result);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Equal("spring", _disk.Text(_source));
        Assert.Equal("winter", _disk.Text(_old));
    }

    [Theory]
    [InlineData("NTFS", false)]
    [InlineData("exFAT", false)]
    [InlineData("ReFS", true)]
    public void OnlyTheReFsRenameKeepsAReaderThatSharesDeleteButNotWrites(string system, bool posix)
    {
        _old.Volume.FileSystem = system;
        _old.Volume.KeepsStreams = system != "exFAT";
        _source.Streams.Clear();
        _old.Streams.Clear();
        bool? canWrite = null;
        FakeFiles.Handle? reader = null;
        var keptUntilRenamed = false;
        _disk.AtChange = at =>
        {
            if (at == ChangePoint.Replace)
            {
                reader = _old.Open.SingleOrDefault(h => h.Alive);
                canWrite = _disk.MayWrite(_final);
                if (canWrite == true)
                {
                    // A writer that closes again in the accepted gap of the classic rename.
                    using var writer = new FakeFiles.Handle(_old, FakeFiles.Right.Write, FakeFiles.Right.All);
                    _disk.WriteInPlace(writer, "intervening"u8.ToArray());
                }
            }
            if (at == ChangePoint.Replaced) keptUntilRenamed = reader?.Alive == true;
            return default;
        };
        var result = Run(Plan(moving: false));
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Equal(!posix, canWrite);
        Assert.Equal(posix, keptUntilRenamed);
        Assert.Equal(posix, _disk.PosixRename);
        Assert.Equal(posix ? "winter" : "intervening", _disk.Text(_old));
        Assert.Equal("spring", _disk.Text(_disk.Find(_final)!));
        if (!posix) Assert.Null(reader);
        else
        {
            Assert.NotNull(reader);
            Assert.Equal(FakeFiles.Right.Read, reader.Access);
            Assert.Equal(FakeFiles.Right.Read | FakeFiles.Right.Delete, reader.Share);
            Assert.Same(_old, reader.Node);
            Assert.False(reader.Alive);
        }
    }

    [Theory]
    [InlineData("held", Outcome.Done, Reason.None)]
    [InlineData("busy", Outcome.Refused, Reason.InUse)]
    [InlineData("lost", Outcome.Refused, Reason.VerificationLost)]
    [InlineData("cancel", Outcome.Cancelled, Reason.Cancelled)]
    public void TheReFsReaderTakesOverBeforeTheOldGuardCloses(string condition, Outcome outcome, Reason why)
    {
        _old.Volume.FileSystem = "ReFS";
        var plan = Plan();
        var before = _disk.Snapshot();
        var files = new Faulty(_disk, _journal);
        using var stop = new CancellationTokenSource();
        var opening = 0;
        var overlap = false;
        var tookOver = false;
        files.OpeningContent = (file, stream) =>
        {
            var guard = (FakeFiles.Handle)file;
            if (guard.Node != _old || stream.Length != 0 || _journal.Records.LastOrDefault()?.Step != JournalStep.TempComplete) return;
            opening++;
            overlap = guard.KeepsWritersOut && guard.Use == Use.ReadForMove;
            if (condition == "busy") files.Busy = call => call == "OpenContent";
            guard.OnClose += () =>
            {
                var reader = _old.Open.SingleOrDefault(h => h.Alive && h.ReaderOf == guard);
                if (reader is null) return;
                tookOver = !_disk.MayWrite(_final);
                if (condition == "lost") reader.Dead = true;
                if (condition == "cancel") stop.Cancel();
            };
        };
        var result = Run(plan, stop.Token, engine: new FileOperations(files, _journal));
        Assert.Equal(1, opening);
        Assert.True(overlap);
        Assert.Equal(condition != "busy", tookOver);
        Assert.Equal((outcome, why), (result.Outcome, result.Reason));
        if (outcome == Outcome.Done)
        {
            Assert.Null(result.TempLeft);
            Assert.True(_disk.PosixRename);
            Assert.Equal([ChangePoint.Replace, ChangePoint.Replaced, ChangePoint.Delete, ChangePoint.Deleted], _disk.Changes);
            Assert.Null(_disk.Find(Start));
            Assert.Equal("spring", _disk.Text(_disk.Find(_final)!));
            Assert.Equal(JournalStep.Finished, _journal.Records[^1].Step);
        }
        else
        {
            Assert.Null(_disk.PosixRename);
            Assert.Empty(_disk.Changes);
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete], _journal.Records.Select(r => r.Step));
            Assert.NotNull(result.TempLeft);
            Assert.Equal(_journal.Records[^1].TempName, result.TempLeft);
            var copy = _disk.Find(_to + @"\" + result.TempLeft);
            Assert.NotNull(copy);
            Assert.Equal(_source.Data, copy.Data);
            Assert.Equal(_source.Streams[Bud], copy.Streams[Bud]);
            Assert.Single(copy.Streams);
            var after = _disk.Snapshot();
            Assert.True(after.Remove(copy.Path));
            Assert.Equal(before, after);
        }
    }

    [Theory]
    [InlineData("ID")]
    [InlineData("new stream")]
    [InlineData("writer")]
    [InlineData("writable view")]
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
                case "writable view": e._disk.WritableViews.Add(file.Body); break;
                case "renamed": file.Name = "FIR.bin"; break;
                case "new rights": file.Access = FakeFiles.Everyone(0, 3); break;
                case "cannot set rights": e._disk.RefusePermissionChange = true; break;
                case "more links": e._disk.HardLink(file.Parent!.Path, "alias.bin", file); break;
                case "new timestamp": file.Changed++; break;
                case "stream length": file.Streams[source ? Bud : Previous] = [13]; break;
            }
            using (writer)
            {
                var before = e._disk.Snapshot();
                var result = Assert.Single(e._engine.Execute(plan, Answer(plan), null, default).Items);
                var why = change switch
                {
                    "writer" or "writable view" => Reason.InUse,
                    "new rights" or "cannot set rights" => Reason.CannotKeepPermissions,
                    "more links" when source => Reason.NotSupported,
                    _ => source ? Reason.SourceChanged : Reason.TargetChanged,
                };
                Assert.Equal((Outcome.Refused, why), (result.Outcome, result.Reason));
                Assert.Empty(e._disk.Changes);
                var after = e._disk.Snapshot();
                if (change == "cannot set rights")
                {
                    var copy = e.CheckTemporaryCopy(result, JournalStep.Intended, empty: true);
                    Assert.True(after.Remove(copy.Path));
                }
                else Assert.Null(result.TempLeft);
                Assert.Equal(before, after);
                Assert.Same(e._old, e._disk.Find(e._final));
                Assert.Same(e._source, e._disk.Find(Start));
            }
            Assert.Equal(0, e._disk.OpenHandles);
        }
    }

    [Theory]
    [InlineData("NTFS")]
    [InlineData("ReFS")]
    public void AWritableViewOfTheTargetStopsACopyBeforeEitherKindOfRename(string system)
    {
        _old.Volume.FileSystem = system;
        var plan = Plan(moving: false);
        var before = _disk.Snapshot();
        _disk.WritableViews.Add(_old.Body);
        var result = Run(plan);
        Assert.Equal((Outcome.Refused, Reason.InUse), (result.Outcome, result.Reason));
        Assert.Null(result.TempLeft);
        Assert.Null(_disk.PosixRename);
        Assert.Empty(_disk.Changes);
        Assert.Empty(_journal.Records);
        Assert.Equal(before, _disk.Snapshot());
    }

    private List<string> Trace(bool moving)
    {
        var baseline = new ReplacementTests();
        var files = new Faulty(baseline._disk, baseline._journal);
        Assert.Equal(Outcome.Done, baseline.Run(baseline.Plan(moving), engine: new(files, files)).Outcome);
        Assert.Contains("MatchPermissions", files.Names);
        Assert.Contains("Flush", files.Names);
        Assert.Contains("Read", files.Names);
        Assert.Single(files.Names, "Replace");
        Assert.Equal(moving ? 1 : 0, files.Names.Count(n => n == "Delete"));
        Assert.DoesNotContain("Rename", files.Names);
        return files.Names;
    }

    // Whatever fails, one whole copy of the source stays, the name has the old or the new file, and the source goes
    // only when the new file has its final name.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailuresAtEveryCallNeverLoseTheSourceOrTheOnlyVerifiedCopy(bool moving)
    {
        var calls = Trace(moving);
        var checks = new TransferFaultChecks(calls);
        foreach (var fault in new[]
        {
            Fault.Refused, Fault.InUse, Fault.Lost, Fault.LostAfter, Fault.OtherAfter, Fault.LostFrom,
            Fault.CrashBefore, Fault.CrashAfter,
        })
        for (var n = 1; n <= calls.Count; n++)
        {
            var trial = new ReplacementTests();
            var plan = trial.Plan(moving);
            var files = new Faulty(trial._disk, trial._journal, n, fault);
            ItemResult? result = null;
            try
            {
                result = Assert.Single(new FileOperations(files, files) { Pause = _ => { } }
                    .Execute(plan, Answer(plan), null, default).Items);
            }
            catch (Crash) when (files.Crashed) { }
            var where = $"{fault} at {n} {files.DescribeCall(n)}";
            Assert.True(trial._disk.OpenHandles == 0, where);
            Assert.True(files.Names.Count(c => c == "Replace") <= 1, where);
            Assert.True(files.Names.Count(c => c == "Delete") <= 1, where);
            var final = trial._disk.Find(trial._final);
            var replaced = final is not null && final != trial._old;
            Assert.True(final is not null, where);
            if (replaced)
            {
                Assert.True(trial._source.Data.SequenceEqual(final!.Data), where);
                Assert.True(trial._source.Streams[Bud].SequenceEqual(final.Streams[Bud]), where);
                Assert.Single(final.Streams);
                Assert.False(final.Streams.ContainsKey(Previous));
                Assert.Equal(trial._old.Protected, final.Protected);
                Assert.Equal(trial._old.Access!.Aces, final.Access!.Aces);
            }
            else
            {
                Assert.Equal("winter", trial._disk.Text(trial._old));
                Assert.Equal(new byte[] { 7, 11 }, trial._old.Streams[Previous]);
                Assert.True(trial._old.Protected);
                Assert.Equal(FakeFiles.Everyone(0, 7).Aces, trial._old.Access!.Aces);
            }
            var source = trial._disk.Find(Start);
            checks.Check(n, fault, files, trial._journal, result, trial._source, trial._disk.Find(trial._to)!,
                Existing, replaced, source is null);
            Assert.Equal(new byte[] { 2, 3, 5 }, trial._source.Streams[Bud]);
            if (source is null) Assert.True(moving && replaced, where);
            else Assert.True(source == trial._source && trial._disk.Text(source) == "spring", where);
            if (result is null) continue;
            if (result.Outcome == Outcome.Done)
                Assert.True(replaced && (source is null) == moving, where);
            else if (result.Outcome == Outcome.CopiedSourceKept) Assert.True(replaced && source is not null, where);
            else if (result.Outcome != Outcome.Unknown) Assert.True(!replaced && source is not null, where);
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
        var calls = Trace(true);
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
        Assert.Equal("Journal " + fail, files.DescribeCall(index));
        Assert.Equal(2, result.Items.Count);
        Assert.True(result.Items[0].NotRecorded);
        Assert.Equal(Reason.JournalFailed, result.Items[1].Reason);
        Assert.True(_disk.Changes.Count(p => p == ChangePoint.Replace) <= 1);
        Assert.Same(other, _disk.Find(other.Path));
        Assert.Same(old, _disk.Find(old.Path));
        Assert.DoesNotContain(_journal.Records, r => r.Number == 1 || r.Step == fail || r.Step == JournalStep.Finished);
        if (fail == JournalStep.TempComplete) CheckTemporaryCopy(result.Items[0], JournalStep.Intended);
        else Assert.Null(result.Items[0].TempLeft);
        Assert.Equal(fail is JournalStep.SourceRemoved or JournalStep.Finished, files.Names.Contains("Delete"));
        if (fail is JournalStep.Intended or JournalStep.TempComplete)
        {
            Assert.Equal(Reason.JournalFailed, result.Items[0].Reason);
            Originals();
        }
        else
        {
            // Without the record of the rename the source is not removed.
            var kept = fail == JournalStep.Committed;
            Assert.Equal(kept ? Outcome.Unknown : Outcome.Done, result.Items[0].Outcome);
            Assert.Equal(kept, _disk.Find(Start) is not null);
            Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
        }
        Assert.Equal(0, _disk.OpenHandles);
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
                    || handle.Node == _source || second != _disk.Changes.Contains(ChangePoint.Replaced)) return false;
                injected++;
                return true;
            }
        };
        var result = Run(Plan(), engine: new(files, files));
        Assert.Equal(1, injected);
        Assert.Equal(Reason.ContentsDiffer, result.Reason);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Equal(second, _old != _disk.Find(_final));
        Assert.Equal(second, _disk.Changes.Contains(ChangePoint.Replaced));
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        if (second)
        {
            Assert.Null(result.TempLeft);
            Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        }
        else CheckTemporaryCopy(result);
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
    public void InspectAgainAfterTheNewFileIsPrepared(string change)
    {
        var acted = false;
        var journal = new Listening(_journal, row =>
        {
            if (row.Step != JournalStep.TempComplete) return;
            acted = true;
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
        });
        var result = Run(Plan(), engine: new(_disk, journal));
        Assert.True(acted);
        Assert.Equal(Outcome.Refused, result.Outcome);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Same(_old, _disk.Find(_final));
        Assert.Equal("spring", _disk.Text(_source));
        Assert.Equal("winter", _disk.Text(_old));
        Assert.Equal(3, _source.Streams[Bud].Length);
        Assert.Equal(2, _old.Streams[Previous].Length);
        Assert.Empty(_disk.Changes);
        Assert.Equal(JournalStep.TempComplete, _journal.Records[^1].Step);
        Assert.NotNull(result.TempLeft);
        Assert.Equal(_journal.Records[^1].TempName, result.TempLeft);
        var copy = Assert.Single(_disk.Find(_to)!.Children, n => n != _old);
        Assert.Equal(result.TempLeft, copy.Name);
        Assert.Equal(_source.Data, copy.Data);
        Assert.Equal(new byte[] { 2, 3, 5 }, copy.Streams[Bud]);
        Assert.Equal(change == "prepared stream" ? 2 : 1, copy.Streams.Count);
        if (change == "prepared stream") Assert.Equal(new byte[] { 4 }, copy.Streams[":new:$DATA"]);
        Assert.Equal(change switch
        {
            // A new stream of the source shows as a difference from the copy.
            "source stream" => Reason.ContentsDiffer,
            "source id" => Reason.SourceChanged,
            "original access" or "original protected" or "prepared access" => Reason.CannotKeepPermissions,
            // A new stream of the new file shows as a difference from the source.
            "prepared stream" => Reason.ContentsDiffer,
            _ => Reason.TargetChanged,
        }, result.Reason);
    }

    [Theory]
    [InlineData(false, ChangePoint.Replace)]
    [InlineData(true, ChangePoint.Replace)]
    [InlineData(false, ChangePoint.Replaced)]
    [InlineData(true, ChangePoint.Replaced)]
    [InlineData(true, ChangePoint.Deleted)]
    public void AStopOnceTheRenameIsAskedForMustNotHideACompletedChange(bool moving, ChangePoint point)
    {
        using var stop = new CancellationTokenSource();
        _disk.AtChange = at =>
        {
            if (at == point) stop.Cancel();
            return default;
        };
        var result = Run(Plan(moving), stop.Token);
        var kept = moving && point != ChangePoint.Deleted;
        Assert.Equal(kept ? Outcome.CopiedSourceKept : Outcome.Done, result.Outcome);
        Assert.Equal(!moving || kept, _disk.Find(Start) is not null);
        Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
        Assert.Equal(_source.Streams[Bud], _disk.Find(_final)!.Streams[Bud]);
        Assert.Equal(kept ? JournalStep.SourceKept : JournalStep.Finished, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(false, "Replace", false)]
    [InlineData(true, "Replace", false)]
    [InlineData(true, "Delete", false)]
    [InlineData(true, "Presence", false)]
    [InlineData(true, "Delete", true)]
    [InlineData(true, "Presence", true)]
    public void DoNotActOnAnyMoreConflictsAfterAnUnknownResult(bool moving, string lost, bool onlyOnce)
    {
        const string next = "willow.bin";
        var index = Trace(moving).IndexOf(lost) + 1;
        Assert.True(index > 0);
        var second = _disk.AddFile(From, next, "sun");
        var target = _disk.AddFile(_to, next, "mist");
        var plan = _engine.PrepareInteractive(new(moving ? OperationKind.Move : OperationKind.Copy,
            _disk.Choose(From, Name, next), _to, null), default);
        var dialog = _engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, true));
        var answers = dialog.Confirm(Confirmed.KeepsOldPermissions);
        var files = new Faulty(_disk, _journal, index, onlyOnce ? Fault.Lost : Fault.LostFrom);
        var result = new FileOperations(files, files).Execute(plan, answers, null, default);
        Assert.Equal(lost, files.DescribeCall(index));
        Assert.Equal(2, result.Items.Count);
        var first = result.Items[0];
        Assert.Equal((Outcome.Unknown, Reason.ConnectionLost, 59), (first.Outcome, first.Reason, first.WindowsError));
        Assert.Equal((Outcome.Failed, Reason.ConnectionLost), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.Null(result.Items[1].TempLeft);
        Assert.Single(files.Names, "Replace");
        Assert.Equal(lost == "Replace" ? 0 : 1, files.Names.Count(c => c == "Delete"));
        if (lost == "Replace")
        {
            Originals();
            CheckTemporaryCopy(first);
        }
        else
        {
            Assert.Null(first.TempLeft);
            Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
            Assert.Equal(2, _disk.Find(_to)!.Children.Count);
            Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
            Assert.Equal(_source.Streams[Bud], _disk.Find(_final)!.Streams[Bud]);
            if (lost == "Presence") Assert.Null(_disk.Find(Start));
            else Assert.Same(_source, _disk.Find(Start));
        }
        Assert.All(_journal.Records, r => Assert.Equal(0, r.Number));
        Assert.Same(second, _disk.Find(From + @"\" + next));
        Assert.Same(target, _disk.Find(_to + @"\" + next));
        Assert.Equal("sun", _disk.Text(second));
        Assert.Equal("mist", _disk.Text(target));
        Assert.All(result.Items, item => Assert.Null(item.Undo));
        Assert.Equal(0, _disk.OpenHandles);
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
        _disk.AtChange = point =>
        {
            if (point != ChangePoint.Replaced) return default;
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
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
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
        _disk.AtChange = point =>
        {
            if (point == ChangePoint.Replaced) _source.Changed++;
            return default;
        };
        var result = _engine.Execute(plan, answers, null, default);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal(Outcome.Done, result.Items[0].Outcome);
        Assert.True(result.Items[0].SourceChangedAfterCopy);
        Assert.Equal((Outcome.Failed, Reason.PriorSourceChanged), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.False(result.Items[1].SourceChangedAfterCopy);
        Assert.Single(_disk.Changes, p => p == ChangePoint.Replace);
        Assert.Same(untouched, _disk.Find(_to + @"\rowan.bin"));
        Assert.Same(next, _disk.Find(From + @"\rowan.bin"));
        Assert.Equal("target", _disk.Text(untouched));
        Assert.Equal("source", _disk.Text(next));
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void ANameReusedAfterAMoveIsNeverRemovedAgain()
    {
        FakeFiles.Node? later = null;
        _disk.AtChange = point =>
        {
            if (point == ChangePoint.Deleted) later = _disk.AddFile(From, Name, "new arrival");
            return default;
        };
        var result = Run(Plan());
        Assert.NotNull(later);
        Assert.Equal((Outcome.Unknown, Reason.SourceChanged), (result.Outcome, result.Reason));
        Assert.Same(later, _disk.Find(Start));
        Assert.Equal("new arrival", _disk.Text(later));
        Assert.Equal("spring", _disk.Text(_disk.Find(_final)!));
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(3, Outcome.Done)]
    [InlineData(19, Outcome.Done)]
    [InlineData(20, Outcome.Unknown)]
    public void APendingDeleteIsLookedAtAgainAndNeverAskedForAgain(int closesAfter, Outcome outcome)
    {
        FakeFiles.Handle? other = null;
        _disk.AtChange = point =>
        {
            if (point != ChangePoint.Delete) return default;
            // A reader that lets the file be deleted while it has it open.
            other = new(_source, FakeFiles.Right.Read, FakeFiles.Right.All);
            return default;
        };
        var waits = 0;
        var engine = new FileOperations(_disk, _journal)
        {
            Pause = _ =>
            {
                if (++waits == closesAfter) other!.Dispose();
            }
        };
        var plan = engine.PrepareInteractive(new(OperationKind.Move, _disk.Choose(From, Name), _to, null), default);
        var result = Assert.Single(engine.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(outcome, result.Outcome);
        if (outcome == Outcome.Unknown) Assert.Equal((Reason.InUse, 19), (result.Reason, waits));
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
        other!.Dispose();
        Assert.Null(_disk.Find(Start));
        Assert.Equal("spring", _disk.Text(_disk.Find(_final)!));
    }

    [Theory]
    [InlineData((int)FsKind.AccessDenied, Outcome.CopiedSourceKept)]
    [InlineData((int)FsKind.InUse, Outcome.CopiedSourceKept)]
    [InlineData((int)FsKind.ConnectionLost, Outcome.Unknown)]
    [InlineData((int)FsKind.Other, Outcome.Unknown)]
    public void ARefusedDeleteKeepsBothAndAnUnclearOneIsUnknown(int kind, Outcome outcome)
    {
        _disk.AtChange = point => point == ChangePoint.Delete ? new((FsKind)kind, 33) : default;
        var result = Run(Plan());
        Assert.Equal((outcome, 33), (result.Outcome, result.WindowsError));
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Equal("spring", _disk.Text(_disk.Find(_final)!));
    }

    [Theory]
    [InlineData("ReFS", true)]
    [InlineData("UDF", false)]
    [InlineData("CSVFS", false)]
    [InlineData("", false)]
    public void NothingIsOverwrittenOnAFileSystemThatWasNotMeasured(string system, bool server)
    {
        _old.Volume.FileSystem = system;
        _old.Volume.OnServer = server;
        var plan = Plan(moving: false);
        var conflict = Assert.Single(plan.Items).Conflict!;
        Assert.Equal((false, Reason.NotSupported), (conflict.MayOverwrite, conflict.WhyNot));
        Assert.Empty(_disk.Changes);
    }

    [Theory]
    [InlineData("ntfs", false)]
    [InlineData("exfat", false)]
    [InlineData("FAT32", false)]
    [InlineData("NTFS", true)]
    [InlineData("exFAT", true)]
    public void AMeasuredFileSystemIsOverwrittenWithOrWithoutFileIds(string system, bool server)
    {
        foreach (var moving in new[] { false, true })
        {
            var e = new ReplacementTests();
            var volume = e._old.Volume;
            (volume.FileSystem, volume.OnServer) = (system, server);
            var small = !system.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
            // A server is overwritten only where it gives ids.
            (volume.GivesIds, volume.KeepsStreams, volume.KeepsPermissions) = (!small || server, !small, !small);
            if (small) e._source.Streams.Clear();
            if (small) e._old.Streams.Clear();
            var result = e.Run(e.Plan(moving));
            Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
            Assert.Equal(moving, e._disk.Find(Start) is null);
            Assert.Equal("spring", e._disk.Text(e._disk.Find(e._final)!));
        }
    }

    [Fact]
    public void ACopyThatWouldLoseStreamsIsNotOfferedAsAReplacement()
    {
        _old.Volume.KeepsStreams = false;
        _old.Streams.Clear();
        var conflict = Assert.Single(Plan(moving: false).Items).Conflict!;
        Assert.Equal((false, Reason.CannotKeepStreams), (conflict.MayOverwrite, conflict.WhyNot));
    }

    [Theory]
    [InlineData(false, "Stamp")]
    [InlineData(false, "FinalPath")]
    [InlineData(true, "Stamp")]
    [InlineData(true, "FinalPath")]
    public void LosingAnAnswerDuringAnyPostCommitCheckPreservesItsCodeAndStopsTheBatch(bool moving, string query)
    {
        var calls = Trace(moving);
        var checks = new TransferFaultChecks(calls);
        var renamed = calls.IndexOf("Replace") + 1;
        var last = calls.IndexOf("Journal Finished");
        var offsets = Enumerable.Range(renamed, last - renamed).Where(i => calls[i] == query).ToArray();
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
            checks.CheckUncertain(offset, Fault.Lost, e._journal, result.Items[0]);
            var removed = moving && offset > calls.IndexOf("Delete");
            Assert.Equal(removed ? 1 : 0, files.Names.Count(c => c == "Delete"));
            if (removed) Assert.Null(e._disk.Find(Start));
            else Assert.Same(e._source, e._disk.Find(Start));
            Assert.Equal("spring", e._disk.Text(e._source));
            Assert.Equal(new byte[] { 2, 3, 5 }, e._source.Streams[Bud]);
            var stop = result.Items[0].Reason == Reason.ConnectionLost ? Reason.ConnectionLost : Reason.SystemError;
            Assert.Equal((Outcome.Failed, stop), (result.Items[1].Outcome, result.Items[1].Reason));
            Assert.All(e._journal.Records, row => Assert.Equal(0, row.Number));
            Assert.Single(e._disk.Changes, p => p == ChangePoint.Replace);
            var copy = e._disk.Find(e._final)!;
            Assert.Equal("spring", e._disk.Text(copy));
            Assert.Equal(2, e._disk.Find(e._to)!.Children.Count);
            Assert.Single(copy.Streams);
            Assert.Equal(new byte[] { 2, 3, 5 }, copy.Streams[Bud]);
            Assert.Equal(e._old.Protected, copy.Protected);
            Assert.Equal(e._old.Access!.Aces, copy.Access!.Aces);
            Assert.Same(next, e._disk.Find(From + @"\fern.bin"));
            Assert.Same(target, e._disk.Find(e._to + @"\fern.bin"));
            Assert.Equal("target", e._disk.Text(target));
            Assert.Equal(0, e._disk.OpenHandles);
        }
    }
}

using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class VerifiedMoveTests
{
    private const string From = @"C:\trees", To = @"D:\acorns", Name = "fir.bin", Other = "oak.bin";
    private const string Start = From + @"\" + Name, Final = To + @"\" + Name;
    private const string Extra = ":bud:$DATA", NewStream = ":twig:$DATA";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly FakeFiles.Node _original;

    public VerifiedMoveTests()
    {
        _disk.AddFolder(@"C:\", "trees");
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "acorns");
        _original = _disk.AddFile(From, Name, "winter");
        _original.Streams[Extra] = [1, 2, 3];
    }

    private sealed class Observe(Action<OperationProgress> receive) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => receive(value);
    }

    private OperationRequest Move(params string[] names) =>
        new(OperationKind.Move, _disk.Choose(From, names.Length == 0 ? [Name] : names), To, null);

    private OperationPlan Plan(params string[] names) =>
        new FileOperations(_disk, _journal).PrepareVerifiedMove(Move(names), default);

    private static Answers Answer(OperationPlan plan) => Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());

    private ItemResult Run(Action<OperationProgress>? receive = null, CancellationToken stop = default)
    {
        var plan = Plan();
        var result = new FileOperations(_disk, _journal).Execute(plan, Answer(plan),
            receive is null ? null : new Observe(receive), stop);
        Assert.Equal(plan.Id, result.Id);
        var item = Assert.Single(result.Items);
        if (item.Outcome == Outcome.Done && !item.NotRecorded)
        {
            Assert.NotNull(item.Undo);
            Assert.Equal(OperationKind.Move, item.Undo.Kind);
            Assert.Equal(Name, item.Undo.SourceName);
            Assert.Equal(Name, item.Undo.TargetName);
            Assert.Equal(_journal.Records[^1].Result, item.Undo.Result);
        }
        else Assert.Null(item.Undo);
        Assert.Equal(0, _disk.ReservedFiles);
        Assert.Equal(0, _disk.OpenHandles);
        return item;
    }

    private void CheckFiles(bool removed, string final = Final)
    {
        if (removed) Assert.Null(_disk.Find(Start));
        else Assert.Same(_original, _disk.Find(Start));
        Assert.Equal("winter"u8.ToArray(), _original.Data);
        Assert.Equal(new byte[] { 1, 2, 3 }, _original.Streams[Extra]);
        var copy = _disk.Find(final);
        Assert.NotNull(copy);
        Assert.NotSame(_original.Body, copy.Body);
        Assert.Equal(_original.Data, copy.Data);
        Assert.Equal(_original.Streams[Extra], copy.Streams[Extra]);
        Assert.Equal((_original.Created, _original.Modified), (copy.Created, copy.Modified));
        Assert.True(_disk.MayWrite(final, NewStream));
        if (!removed) Assert.True(_disk.MayWrite(Start, NewStream));
    }

    private bool Protected(string path) =>
        !_disk.MayWrite(path) && !_disk.MayWrite(path, Extra) && !_disk.MayWrite(path, NewStream)
        && !FakeFiles.Allows(_disk.Find(path)!, FakeFiles.Right.Delete);

    [Theory]
    [InlineData(FileAttributes.Archive)]
    [InlineData(FileAttributes.Normal)]
    [InlineData(FileAttributes.Hidden)]
    public void HoldBothObjectsAndAllStreamsUntilCommit(FileAttributes attributes)
    {
        _original.Attributes = attributes;
        var sourceHeld = false;
        var paired = false;
        var closed = false;
        var progress = new List<OperationProgress>();
        var journalAt = new Dictionary<TransferPoint, JournalStep?>();
        _disk.WhileCopying = () => sourceHeld = Protected(Start);
        _disk.AtTransfer = point =>
        {
            journalAt[point] = _journal.Records.LastOrDefault()?.Step;
            if (point == TransferPoint.Marked)
                paired = Protected(Start) && Protected(Final) && _original.Open.Any(h => h.Stream == Extra)
                    && _disk.Find(Final)!.Open.Any(h => h.Stream == Extra);
            if (point == TransferPoint.Commit)
                closed = Protected(Start) && Protected(Final) && _original.Open.Count == 0
                    && _disk.Find(Final)!.Open.Count == 0;
            return default;
        };
        var result = Run(progress.Add);
        Assert.Equal((Outcome.Done, Reason.None, false), (result.Outcome, result.Reason, result.NotRecorded));
        Assert.Null(result.TempLeft);
        Assert.True(sourceHeld && paired && closed);
        Assert.Equal((attributes & ~FileAttributes.Normal) | FileAttributes.Archive, _disk.Find(Final)!.Attributes);
        Assert.Equal([TransferPoint.Begin, TransferPoint.OpenSource, TransferPoint.OpenCopy, TransferPoint.Mark,
            TransferPoint.Marked, TransferPoint.Commit, TransferPoint.Committed, TransferPoint.VerifyAbsent,
            TransferPoint.Dispose], _disk.TransferCalls);
        Assert.Equal(JournalStep.Committed, journalAt[TransferPoint.OpenCopy]);
        Assert.Equal(JournalStep.Committed, journalAt[TransferPoint.Commit]);
        Assert.Equal(JournalStep.Committed, journalAt[TransferPoint.VerifyAbsent]);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed,
            JournalStep.SourceRemoved, JournalStep.Finished], _journal.Records.Select(r => r.Step));
        var attempt = _journal.Records[0].Attempt;
        Assert.NotEqual(Guid.Empty, attempt);
        Assert.All(_journal.Records, r =>
        {
            Assert.Equal(attempt, r.Attempt);
            Assert.False(r.SameVolume || r.DidReplace);
            Assert.Equal(Name, r.SourceName);
            Assert.Equal(Name, r.TargetName);
            Assert.Equal((UInt128)_original.Id, r.Source.Id.File);
        });
        CheckFiles(true);
        Assert.Equal(Name, Assert.Single(_disk.Find(To)!.Children).Name);
        Assert.All(_journal.Records.Skip(2), r => Assert.Equal((UInt128)_disk.Find(Final)!.Id, r.Result!.Id.File));
        var removing = Assert.Single(progress, p => p.Phase == OperationPhase.RemovingSource);
        Assert.Equal((18L, 0L), (removing.Bytes, removing.Files));
        Assert.Contains(progress.TakeWhile(p => p.Phase != OperationPhase.RemovingSource),
            p => p.Phase == OperationPhase.Comparing && p.Bytes == 18);
        Assert.Equal((18L, 1L), (progress[^1].Bytes, progress[^1].Files));
    }

    [Theory]
    [InlineData(FileAttributes.Hidden)]
    [InlineData(FileAttributes.System)]
    [InlineData(FileAttributes.NotContentIndexed)]
    [InlineData(FileAttributes.Temporary)]
    public void NeverRemoveASourceWhenTheFileSystemDroppedAnAttribute(FileAttributes lost)
    {
        _original.Attributes = FileAttributes.Archive | lost;
        _disk.AfterSettingAttributes = file => file.Attributes &= ~lost;
        var result = Run();
        Assert.Equal((Outcome.Refused, Reason.TargetChanged), (result.Outcome, result.Reason));
        Assert.Same(_original, _disk.Find(Start));
        Assert.Null(_disk.Find(Final));
        Assert.NotNull(result.TempLeft);
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Equal(JournalStep.Intended, _journal.Records[^1].Step);
    }

    [Fact]
    public void OnlyTheOriginalPlanAndItsFirstAnswerCanRemoveOnce()
    {
        var ops = new FileOperations(_disk, _journal);
        var request = Move();
        Assert.Equal(Reason.OtherVolume, Assert.Single(ops.Prepare(request, default).Items).Refused);
        Assert.Throws<ArgumentException>(() => ops.PrepareVerifiedMove(request with { Kind = OperationKind.Copy }, default));
        var plan = Plan();
        var copy = ops.PrepareCrossVolume(request, default);
        var probe = Answer(copy);
        var plain = new Answers(new Dictionary<int, ConflictChoice>());
        void Denied(OperationPlan candidate, Answers answers)
        {
            var result = Assert.Single(ops.Execute(candidate, answers, null, default).Items);
            Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (result.Outcome, result.Reason));
        }
        Denied(plan, plain);
        Denied(plan, probe);
        var answer = Answer(plan);
        Denied(plan with { }, answer);
        Denied(copy with { RemoveVerifiedSource = true }, probe);
        Denied(plan, Answer(plan));
        Assert.Empty(_disk.TransferCalls);
        Assert.Empty(_journal.Records);
        Assert.Equal(Outcome.Done, Assert.Single(ops.Execute(plan, answer, null, default).Items).Outcome);
        Denied(plan, answer);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Commit);
        CheckFiles(true);
    }

    [Theory]
    [InlineData("source server")]
    [InlineData("target server")]
    [InlineData("source FAT")]
    [InlineData("target FAT")]
    [InlineData("no streams")]
    [InlineData("no IDs")]
    [InlineData("same volume")]
    [InlineData("hard link")]
    [InlineData("read only")]
    public void UnsupportedCasesNeverStartATransaction(string condition)
    {
        var request = Move();
        switch (condition)
        {
            case "source server": _disk.MakeServer(From); break;
            case "target server": _disk.MakeServer(To); break;
            case "source FAT": _original.Volume.FileSystem = "FAT32"; break;
            case "target FAT": _disk.Find(To)!.Volume.FileSystem = "exFAT"; break;
            case "no streams": _disk.Find(To)!.Volume.KeepsStreams = false; break;
            case "no IDs": _original.Volume.GivesIds = false; break;
            case "same volume": request = request with { TargetFolder = _disk.AddFolder(@"C:\", "seeds").Path }; break;
            case "hard link": _disk.HardLink(From, Other, _original); request = Move(); break;
            case "read only": _original.Attributes |= FileAttributes.ReadOnly; request = Move(); break;
            default: throw new ArgumentException(nameof(condition));
        }
        var before = _disk.Snapshot();
        var ops = new FileOperations(_disk, _journal);
        var plan = ops.PrepareVerifiedMove(request, default);
        var why = condition switch
        {
            "no IDs" => Reason.UnknownIdentity,
            "no streams" => Reason.CannotKeepStreams,
            _ => Reason.NotSupported,
        };
        Assert.Equal(why, Assert.Single(plan.Items).Refused);
        var result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(Outcome.Refused, result.Outcome);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_disk.TransferCalls);
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(ConflictChoice.Overwrite)]
    [InlineData(ConflictChoice.Skip)]
    [InlineData(ConflictChoice.KeepBoth)]
    public void AnExistingFileNeverChanges(ConflictChoice choice)
    {
        var old = _disk.AddFile(To, Name, "old");
        old.Streams[Extra] = [42];
        var ops = new FileOperations(_disk, _journal);
        var plan = Plan();
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = choice });
        var result = Assert.Single(ops.Execute(plan, answers, null, default).Items);
        Assert.Same(old, _disk.Find(Final));
        Assert.Equal("old", _disk.Text(old));
        Assert.Equal(new byte[] { 42 }, old.Streams[Extra]);
        if (choice == ConflictChoice.KeepBoth)
        {
            const string spare = "fir (2).bin";
            Assert.NotNull(result.Undo);
            Assert.Equal((Name, spare), (result.Undo.SourceName, result.Undo.TargetName));
            Assert.Equal((Outcome.Done, spare), (result.Outcome, result.AlternateName));
            CheckFiles(true, To + @"\" + spare);
            Assert.All(_journal.Records, row => Assert.Equal(spare, row.TargetName));
        }
        else
        {
            Assert.Null(result.Undo);
            Assert.Equal(choice == ConflictChoice.Skip ? Outcome.Skipped : Outcome.Refused, result.Outcome);
            Assert.Same(_original, _disk.Find(Start));
            Assert.Empty(_disk.TransferCalls);
            Assert.Empty(_journal.Records);
        }
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("before opening copy")]
    [InlineData("first compare")]
    [InlineData("last compare")]
    [InlineData("before marking")]
    [InlineData("during marking")]
    [InlineData("after marking")]
    public void CancellationAfterPlacementRequiresRollback(string when)
    {
        using var stop = new CancellationTokenSource();
        var progress = new List<OperationProgress>();
        var closed = false;
        _disk.AtTransfer = point =>
        {
            if (point == TransferPoint.OpenCopy && when == "before opening copy"
                || point == TransferPoint.Mark && when == "during marking"
                || point == TransferPoint.Marked && when == "after marking") stop.Cancel();
            if (point == TransferPoint.Rollback)
                closed = _original.Open.Count == 0 && _disk.Find(Final)!.Open.Count == 0;
            return default;
        };
        var result = Run(p =>
        {
            progress.Add(p);
            if (p.Phase == OperationPhase.Comparing && (when == "first compare" || when == "last compare" && p.Bytes == 18)
                || p.Phase == OperationPhase.RemovingSource && when == "before marking") stop.Cancel();
        }, stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((Outcome.CopiedSourceKept, Reason.ComparisonCancelled), (result.Outcome, result.Reason));
        Assert.True(closed);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.RolledBack);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Equal(when == "after marking", _disk.TransferCalls.Contains(TransferPoint.Marked));
        Assert.Single(progress, p => p.Phase == OperationPhase.Cancelling);
        Assert.Equal(OperationPhase.Cancelling, progress[^1].Phase);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed,
            JournalStep.SourceKept], _journal.Records.Select(r => r.Step));
        Assert.False(_journal.Records[^1].ContentsVerified);
        CheckFiles(false);
    }

    [Theory]
    [InlineData(TransferPoint.Rollback)]
    [InlineData(TransferPoint.RolledBack)]
    public void UnconfirmedRollbackIsNotAConfirmedCancellation(TransferPoint fail)
    {
        using var stop = new CancellationTokenSource();
        _disk.AtTransfer = point =>
        {
            if (point == TransferPoint.Marked) stop.Cancel();
            return point == fail ? new(FsKind.Other, 6701) : default;
        };
        var result = Run(stop: stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.Equal(6701, result.WindowsError);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Rollback);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        CheckFiles(false);
    }

    [Theory]
    [InlineData(TransferPoint.Mark)]
    [InlineData(TransferPoint.Marked)]
    public void DeniedOrUnacknowledgedMarkIsRolledBack(TransferPoint fail)
    {
        _disk.AtTransfer = point => point == fail ? new(FsKind.AccessDenied, 5) : default;
        var result = Run();
        Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable, 5),
            (result.Outcome, result.Reason, result.WindowsError));
        Assert.Single(_disk.TransferCalls, p => p == fail);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.RolledBack);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Equal(JournalStep.SourceKept, _journal.Records[^1].Step);
        Assert.False(_journal.Records[^1].ContentsVerified);
        CheckFiles(false);
    }

    [Theory]
    [InlineData(TransferPoint.Commit, 6701, false)]
    [InlineData(TransferPoint.Committed, 59, true)]
    [InlineData(TransferPoint.VerifyAbsent, 5, true)]
    [InlineData(TransferPoint.VerifyAbsent, unchecked((int)NtStatus.DeletePending), true)]
    public void UncertainCommitOrAbsenceIsNeverRetried(TransferPoint fail, int code, bool removed)
    {
        _disk.AtTransfer = point => point != fail ? default
            : code < 0 ? FsError.OfStatus(unchecked((uint)code)) : FsError.OfWin32(code);
        var result = Run();
        Assert.Equal((Outcome.Unknown, code), (result.Outcome, result.WindowsError));
        Assert.Null(result.TempLeft);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Commit);
        Assert.DoesNotContain(TransferPoint.Rollback, _disk.TransferCalls);
        Assert.Equal(fail == TransferPoint.VerifyAbsent, _disk.TransferCalls.Contains(TransferPoint.VerifyAbsent));
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed],
            _journal.Records.Select(r => r.Step));
        CheckFiles(removed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangedNameAfterCommitKeepsTheNewOccupantAndLeavesAnOpenRecord(bool source)
    {
        FakeFiles.Node? replacement = null;
        _disk.AtTransfer = point =>
        {
            if (point == TransferPoint.Committed)
            {
                if (!source) FakeFiles.Remove(_disk.Find(Final)!);
                replacement = _disk.AddFile(source ? From : To, Name, "new occupant");
            }
            return default;
        };
        var result = Run();
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.NotNull(replacement);
        Assert.Same(replacement, _disk.Find(source ? Start : Final));
        Assert.Equal("new occupant", _disk.Text(replacement));
        if (source) Assert.Equal(_original.Data, _disk.Find(Final)!.Data);
        else Assert.Null(_disk.Find(Start));
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Commit);
        Assert.DoesNotContain(TransferPoint.Rollback, _disk.TransferCalls);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(TransferPoint.Begin)]
    [InlineData(TransferPoint.OpenSource)]
    [InlineData(TransferPoint.OpenCopy)]
    public void AnUnavailableTransactionHasNoUnprotectedFallback(TransferPoint fail)
    {
        _disk.AtTransfer = point => point == fail ? new(FsKind.Other, 50) : default;
        var result = Run();
        Assert.Single(_disk.TransferCalls, p => p == fail);
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Same(_original, _disk.Find(Start));
        if (fail == TransferPoint.OpenCopy)
        {
            Assert.Equal(Outcome.Unknown, result.Outcome);
            Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
            CheckFiles(false);
        }
        else
        {
            Assert.True(result.Outcome is Outcome.Refused or Outcome.Failed);
            Assert.Empty(_journal.Records);
            Assert.Empty(_disk.Find(To)!.Children);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void RefuseAnExistingStreamWriterOrWritableView(bool source, bool mapped)
    {
        FakeFiles.Handle? writer = null;
        _disk.AtTransfer = point =>
        {
            if (point == (source ? TransferPoint.OpenSource : TransferPoint.OpenCopy))
            {
                var file = source ? _original : _disk.Find(Final)!;
                if (mapped) _disk.WritableViews.Add(file.Body);
                else writer = new FakeFiles.Handle(file, FakeFiles.Right.Write, FakeFiles.Right.All) { Stream = Extra };
            }
            return default;
        };
        var plan = Plan();
        ItemResult result;
        try { result = Assert.Single(new FileOperations(_disk, _journal).Execute(plan, Answer(plan), null, default).Items); }
        finally { writer?.Dispose(); }
        Assert.Equal(source ? Outcome.Refused : Outcome.Unknown, result.Outcome);
        Assert.Equal(Reason.InUse, result.Reason);
        Assert.Same(_original, _disk.Find(Start));
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        if (source) Assert.Empty(_disk.Find(To)!.Children);
        else CheckFiles(false);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal(0, _disk.ReservedFiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualLengthsAndTimestampsNeverStandInForAComparison(bool named)
    {
        _disk.AtTransfer = point =>
        {
            if (point == TransferPoint.OpenCopy)
            {
                var copy = _disk.Find(Final)!;
                (named ? copy.Streams[Extra] : copy.Data)[^1] ^= 1;
            }
            return default;
        };
        var result = Run();
        Assert.Equal((Outcome.Unknown, Reason.ContentsDiffer), (result.Outcome, result.Reason));
        Assert.Same(_original, _disk.Find(Start));
        Assert.NotNull(_disk.Find(Final));
        Assert.Equal("winter"u8.ToArray(), _original.Data);
        Assert.Equal(new byte[] { 1, 2, 3 }, _original.Streams[Extra]);
        Assert.DoesNotContain(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProofMustStillHoldWhenMarkingStarts(bool source)
    {
        _disk.AtTransfer = point =>
        {
            // Force the stream metadata to change between the caller's check and the mark.
            if (point == TransferPoint.Mark) _disk.Find(source ? Start : Final)!.Streams[NewStream] = [19];
            return default;
        };
        var next = _disk.AddFile(From, Other, "pine");
        var plan = Plan(Name, Other);
        var items = new FileOperations(_disk, _journal).Execute(plan, Answer(plan), null, default).Items;
        Assert.Equal(2, items.Count);
        Assert.Equal((Outcome.Unknown, Reason.VerificationLost), (items[0].Outcome, items[0].Reason));
        Assert.Null(items[0].Undo);
        Assert.Equal((Outcome.Failed, Reason.SystemError), (items[1].Outcome, items[1].Reason));
        Assert.Same(next, _disk.Find(From + @"\" + Other));
        Assert.Null(_disk.Find(To + @"\" + Other));
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        Assert.All(_journal.Records, entry => Assert.False(entry.ContentsVerified));
        Assert.Equal(0, _disk.ReservedFiles);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Single(_disk.TransferCalls, point => point == TransferPoint.Begin);
        Assert.Contains(TransferPoint.Mark, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Marked, _disk.TransferCalls);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Contains(TransferPoint.RolledBack, _disk.TransferCalls);
        Assert.Equal(new byte[] { 19 }, _disk.Find(source ? Start : Final)!.Streams[NewStream]);
        CheckFiles(false);
    }

    private (List<string> Calls, int BeforeCommit) Trace()
    {
        var trial = new VerifiedMoveTests();
        var files = new Faulty(trial._disk, trial._journal);
        var beforeCommit = -1;
        trial._disk.AtTransfer = point =>
        {
            if (point == TransferPoint.Commit) beforeCommit = files.Calls;
            return default;
        };
        var plan = trial.Plan();
        var result = Assert.Single(new FileOperations(files, files).Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal((Outcome.Done, Reason.None, false), (result.Outcome, result.Reason, result.NotRecorded));
        Assert.InRange(beforeCommit, 1, files.Calls - 1);
        Assert.DoesNotContain("Open ReadShared", files.Names);
        Assert.DoesNotContain("Delete", files.Names);
        Assert.Contains("Read", files.Names);
        Assert.Contains("CheckHandle", files.Names);
        return (files.Names, beforeCommit);
    }

    [Fact]
    public void FailureAtEveryFileOrJournalCallLeavesTheOriginalOrItsVerifiedCopy()
    {
        var (calls, beforeCommit) = Trace();
        foreach (var fault in new[] { Fault.Refused, Fault.CrashBefore, Fault.CrashAfter })
        for (var at = 1; at <= calls.Count; at++)
        {
            var trial = new VerifiedMoveTests();
            var plan = trial.Plan();
            var files = new Faulty(trial._disk, trial._journal, at, fault);
            ItemResult? item = null;
            try { item = Assert.Single(new FileOperations(files, files).Execute(plan, Answer(plan), null, default).Items); }
            catch (Crash) when (files.Crashed) { }
            var call = calls[at - 1];
            Assert.Equal((at, call), (at, files.Names[at - 1]));
            Assert.DoesNotContain("Delete", files.Names);
            Assert.Equal(0, trial._disk.ReservedFiles);
            Assert.Equal(0, trial._disk.OpenHandles);
            var removed = at > beforeCommit;
            Assert.Equal((fault, at, call, removed),
                (fault, at, call, trial._disk.TransferCalls.Contains(TransferPoint.Committed)));
            if (removed || trial._disk.Find(Final) is not null) trial.CheckFiles(removed);
            else
            {
                Assert.Same(trial._original, trial._disk.Find(Start));
                Assert.Equal("winter"u8.ToArray(), trial._original.Data);
                Assert.Equal(new byte[] { 1, 2, 3 }, trial._original.Streams[Extra]);
            }
            if (!removed)
                Assert.DoesNotContain(trial._journal.Records, r => r.Step is JournalStep.SourceRemoved or JournalStep.Finished);
            if (fault != Fault.Refused)
            {
                Assert.True(files.Crashed);
                // Once the source is gone, the record must at least say that the copy was in place.
                if (removed)
                    Assert.Contains(trial._journal.Records[^1].Step,
                        (JournalStep[])[JournalStep.Committed, JournalStep.SourceRemoved, JournalStep.Finished]);
                continue;
            }
            Assert.NotNull(item);
            Assert.Null(item.Undo);
            Assert.Equal(call.StartsWith("Journal ", StringComparison.Ordinal), item.NotRecorded);
            if (call is "Journal SourceRemoved" or "Journal Finished")
                Assert.Equal((Outcome.Done, Reason.None, true), (item.Outcome, item.Reason, item.NotRecorded));
            else if (removed)
            {
                Assert.Equal(Outcome.Unknown, item.Outcome);
                Assert.Equal(JournalStep.Committed, trial._journal.Records[^1].Step);
            }
            else Assert.NotEqual(Outcome.Done, item.Outcome);
        }
    }

    [Theory]
    [InlineData(JournalStep.Intended)]
    [InlineData(JournalStep.TempComplete)]
    [InlineData(JournalStep.Committed)]
    [InlineData(JournalStep.SourceRemoved)]
    [InlineData(JournalStep.Finished)]
    public void AFailedJournalStopsBeforeTheNextMove(JournalStep fail)
    {
        var (calls, _) = Trace();
        var at = calls.IndexOf("Journal " + fail) + 1;
        Assert.True(at > 0);
        var next = _disk.AddFile(From, Other, "autumn");
        var plan = Plan(Name, Other);
        var files = new Faulty(_disk, _journal, at, Fault.Refused);
        var results = new FileOperations(files, files).Execute(plan, Answer(plan), null, default).Items;
        Assert.Equal("Journal " + fail, files.Names[at - 1]);
        Assert.Equal(2, results.Count);
        var item = results[0];
        Assert.True(item.NotRecorded);
        Assert.Null(item.Undo);
        Assert.Equal((Outcome.Failed, Reason.JournalFailed), (results[1].Outcome, results[1].Reason));
        Assert.Same(next, _disk.Find(From + @"\" + Other));
        Assert.Null(_disk.Find(To + @"\" + Other));
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Begin);
        Assert.DoesNotContain(_journal.Records, r => r.Number != 0 || r.Step == fail || r.Step == JournalStep.Finished);
        if (fail is JournalStep.SourceRemoved or JournalStep.Finished)
        {
            Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
            CheckFiles(true);
        }
        else
        {
            Assert.Equal(Reason.JournalFailed, item.Reason);
            Assert.Same(_original, _disk.Find(Start));
            Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
            if (fail == JournalStep.Committed)
            {
                Assert.Equal(Outcome.Unknown, item.Outcome);
                CheckFiles(false);
            }
            else
            {
                Assert.Equal(Outcome.Failed, item.Outcome);
                Assert.Null(_disk.Find(Final));
                if (fail == JournalStep.TempComplete)
                {
                    Assert.NotNull(item.TempLeft);
                    CheckFiles(false, To + @"\" + item.TempLeft);
                }
                else Assert.Empty(_disk.Find(To)!.Children);
            }
        }
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal(0, _disk.ReservedFiles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChangedFileAfterRollbackLeavesTheAttemptPending(bool source)
    {
        using var stop = new CancellationTokenSource();
        _disk.AtTransfer = point =>
        {
            if (point == TransferPoint.Marked) stop.Cancel();
            if (point == TransferPoint.RolledBack) _disk.Find(source ? Start : Final)!.Changed++;
            return default;
        };
        var item = Run(stop: stop.Token);
        Assert.Equal(Outcome.Unknown, item.Outcome);
        Assert.Equal(source ? Reason.SourceChanged : Reason.TargetChanged, item.Reason);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        CheckFiles(false);
    }

    [Fact]
    public void CancellationAfterTheCommitCannotUndoIt()
    {
        using var stop = new CancellationTokenSource();
        _disk.AtTransfer = point =>
        {
            if (point == TransferPoint.Committed) stop.Cancel();
            return default;
        };
        var result = Run(stop: stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
        Assert.DoesNotContain(TransferPoint.Rollback, _disk.TransferCalls);
        Assert.Equal(JournalStep.Finished, _journal.Records[^1].Step);
        CheckFiles(true);
    }

    [Fact]
    public void AReaderThatWithholdsDeleteSharingStopsTheMoveBeforeCopying()
    {
        var plan = Plan();
        using (var reader = new FakeFiles.Handle(_original, FakeFiles.Right.Read, FakeFiles.Right.Read))
        {
            var result = Assert.Single(new FileOperations(_disk, _journal).Execute(plan, Answer(plan), null, default).Items);
            Assert.Equal((Outcome.Refused, Reason.InUse), (result.Outcome, result.Reason));
            Assert.True(reader.Alive);
        }
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal(0, _disk.ReservedFiles);
        Assert.Empty(_journal.Records);
        Assert.Same(_original, _disk.Find(Start));
        Assert.Empty(_disk.Find(To)!.Children);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void TheModelRejectsAnUnrelatedPairDirectDeletionAndPrematureCommit(bool proofOpen, bool onlyReaders)
    {
        var final = _disk.AddFile(To, Name, "winter");
        final.Streams[Extra] = [1, 2, 3];
        Assert.True(_disk.HoldFolder(From, out var start).Ok);
        using var from = start!;
        Assert.True(_disk.HoldFolder(To, out var target).Ok);
        using var to = target!;
        Assert.True(_disk.BeginTransfer(out var transfer).Ok);
        using (var transaction = transfer!)
        {
            Assert.True(transaction.OpenSource(from, Name, out var first).Ok);
            using var source = first!;
            Assert.True(transaction.OpenCopy(to, Name, out var second).Ok);
            using var copy = second!;
            Assert.True(_disk.Stamp(source, out var stamp).Ok);
            var (check, reason) = ReplaceProof.RemovalProof.Compare(_disk, source, stamp!, copy, true,
                default, null, default);
            Assert.Equal(Reason.None, reason);
            Assert.NotNull(check);
            using var proof = check;
            Assert.False(_disk.Delete(source).Ok);
            Assert.False(_disk.Rename(copy, null, Other).Ok);
            Assert.False(transaction.MarkRemoval(copy, source, proof).Ok);
            Assert.True(transaction.MarkRemoval(source, copy, proof).Ok);
            Assert.False(transaction.MarkRemoval(source, copy, proof).Ok);
            if (onlyReaders) copy.Dispose();
        if (proofOpen) source.Dispose();
            else proof.Dispose();
            Assert.False(transaction.Commit().Ok);
            Assert.False(transaction.VerifyAbsent().Ok);
        }
        Assert.Equal(0, _disk.ReservedFiles);
        Assert.Same(_original, _disk.Find(Start));
        Assert.Same(final, _disk.Find(Final));
    }

    // The same releases lead to a commit when none was tried before them, so the earlier try alone refuses it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATransactionIsCommittedOnlyAtTheFirstTry(bool early)
    {
        _disk.AddFile(To, Name, "winter").Streams[Extra] = [1, 2, 3];
        Assert.True(_disk.HoldFolder(From, out var start).Ok);
        using var from = start!;
        Assert.True(_disk.HoldFolder(To, out var target).Ok);
        using var to = target!;
        Assert.True(_disk.BeginTransfer(out var transfer).Ok);
        using (var transaction = transfer!)
        {
            Assert.True(transaction.OpenSource(from, Name, out var first).Ok);
            using var source = first!;
            Assert.True(transaction.OpenCopy(to, Name, out var second).Ok);
            using var copy = second!;
            Assert.True(_disk.Stamp(source, out var stamp).Ok);
            var (check, reason) = ReplaceProof.RemovalProof.Compare(_disk, source, stamp!, copy, true,
                default, null, default);
            Assert.Equal(Reason.None, reason);
            Assert.NotNull(check);
            using var proof = check;
            Assert.True(transaction.MarkRemoval(source, copy, proof).Ok);
            if (early) Assert.False(transaction.Commit().Ok);
            proof.Dispose();
            source.Dispose();
            Assert.Equal(!early, transaction.Commit().Ok);
        }
        Assert.Equal(0, _disk.ReservedFiles);
        Assert.Equal(early, _disk.Find(Start) is not null);
    }

    private sealed class FailKeeping(MemoryJournal journal, bool afterWrite) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            if (record.Step != JournalStep.SourceKept || afterWrite) journal.Write(record);
            if (record.Step == JournalStep.SourceKept) throw new IOException();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailureRecordingRollbackKeepsItsReasonAndStopsTheBatch(bool afterWrite)
    {
        var next = _disk.AddFile(From, Other, "autumn");
        var plan = Plan(Name, Other);
        _disk.AtTransfer = point => point == TransferPoint.Mark ? new(FsKind.AccessDenied, 5) : default;
        var ops = new FileOperations(_disk, new FailKeeping(_journal, afterWrite));
        var items = ops.Execute(plan, Answer(plan), null, default).Items;
        Assert.Equal(2, items.Count);
        Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable, 5, true),
            (items[0].Outcome, items[0].Reason, items[0].WindowsError, items[0].NotRecorded));
        Assert.Equal((Outcome.Failed, Reason.JournalFailed), (items[1].Outcome, items[1].Reason));
        Assert.Equal(afterWrite ? JournalStep.SourceKept : JournalStep.Committed, _journal.Records[^1].Step);
        Assert.False(_journal.Records[^1].ContentsVerified);
        Assert.Single(_disk.TransferCalls, p => p == TransferPoint.Begin);
        Assert.DoesNotContain(TransferPoint.Commit, _disk.TransferCalls);
        Assert.Same(next, _disk.Find(From + @"\" + Other));
        Assert.Null(_disk.Find(To + @"\" + Other));
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal(0, _disk.ReservedFiles);
        CheckFiles(false);
    }
}

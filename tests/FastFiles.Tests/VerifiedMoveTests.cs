using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed partial class VerifiedMoveTests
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
        !_disk.MayWrite(path) && !_disk.MayWrite(path, Extra) && !FakeFiles.Allows(_disk.Find(path)!, FakeFiles.Right.Delete);

    private FakeFiles.Node CheckUnpublishedCopy(ItemResult result)
    {
        Assert.Null(result.Undo);
        Assert.Null(_disk.Find(Final));
        Assert.Same(_original, _disk.Find(Start));
        Assert.Equal("winter", _disk.Text(_original));
        var record = Assert.Single(_journal.Records);
        Assert.Equal(JournalStep.Intended, record.Step);
        Assert.NotNull(result.TempLeft);
        Assert.Equal(record.TempName, result.TempLeft);
        var copy = Assert.Single(_disk.Find(To)!.Children);
        Assert.Equal(result.TempLeft, copy.Name);
        Assert.Equal(_original.Data, copy.Data);
        Assert.Equal(_original.Streams.Count, copy.Streams.Count);
        foreach (var (name, data) in _original.Streams) Assert.Equal(data, copy.Streams[name]);
        Assert.Empty(_disk.Changes);
        Assert.Equal(0, _disk.OpenHandles);
        return copy;
    }

    [Theory]
    [InlineData(FileAttributes.Archive)]
    [InlineData(FileAttributes.Normal)]
    [InlineData(FileAttributes.Hidden)]
    public void HoldBothObjectsAndAllStreamsUntilCommit(FileAttributes attributes)
    {
        _original.Attributes = attributes;
        var sourceHeld = false;
        var paired = false;
        var progress = new List<OperationProgress>();
        JournalStep? journalAt = null;
        // Other streams are only held once they are compared.
        _disk.WhileCopying = () => sourceHeld = !_disk.MayWrite(Start)
            && !FakeFiles.Allows(_original, FakeFiles.Right.Delete);
        _disk.AtChange = point =>
        {
            if (point != ChangePoint.Delete) return default;
            journalAt = _journal.Records.LastOrDefault()?.Step;
            paired = Protected(Start) && Protected(Final) && _original.Open.Any(h => h.Stream == Extra)
                && _disk.Find(Final)!.Open.Any(h => h.Stream == Extra);
            return default;
        };
        var result = Run(progress.Add);
        Assert.Equal((Outcome.Done, Reason.None, false), (result.Outcome, result.Reason, result.NotRecorded));
        Assert.Null(result.TempLeft);
        Assert.True(sourceHeld, "during the copy");
        Assert.True(paired);
        Assert.Equal((attributes & ~FileAttributes.Normal) | FileAttributes.Archive, _disk.Find(Final)!.Attributes);
        Assert.Equal([ChangePoint.Delete, ChangePoint.Deleted], _disk.Changes);
        Assert.Equal(JournalStep.Committed, journalAt);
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
        var copy = CheckUnpublishedCopy(result);
        Assert.Equal(FileAttributes.Archive | lost, _original.Attributes);
        Assert.Equal(FileAttributes.Archive, copy.Attributes);
        Assert.Equal(new byte[] { 1, 2, 3 }, _original.Streams[Extra]);
    }

    [Fact]
    public void OnlyTheOriginalPlanAndItsFirstAnswerCanRemoveOnce()
    {
        var ops = new FileOperations(_disk, _journal);
        var request = Move();
        Assert.Equal(Reason.OtherVolume, Assert.Single(ops.Prepare(request, default).Items).Refused);
        Assert.Throws<ArgumentException>(() => ops.PrepareVerifiedMove(request with { Kind = OperationKind.Copy }, default));
        var plan = Plan();
        var probe = Answer(Plan());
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
        Denied(plan, Answer(plan));
        Assert.Empty(_disk.Changes);
        Assert.Empty(_journal.Records);
        Assert.Equal(Outcome.Done, Assert.Single(ops.Execute(plan, answer, null, default).Items).Outcome);
        Denied(plan, answer);
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
        CheckFiles(true);
    }

    [Theory]
    [InlineData("source UDF")]
    [InlineData("target unknown")]
    [InlineData("no streams")]
    [InlineData("same volume")]
    [InlineData("hard link")]
    [InlineData("read only")]
    public void UnsupportedCasesNeverStartAMove(string condition)
    {
        var request = Move();
        switch (condition)
        {
            case "source UDF": _original.Volume.FileSystem = "UDF"; break;
            case "target unknown": _disk.Find(To)!.Volume.FileSystem = ""; break;
            case "no streams": _disk.Find(To)!.Volume.KeepsStreams = false; break;
            case "same volume": request = request with { TargetFolder = _disk.AddFolder(@"C:\", "seeds").Path }; break;
            case "hard link": _disk.HardLink(From, Other, _original); request = Move(); break;
            case "read only": _original.Attributes |= FileAttributes.ReadOnly; request = Move(); break;
            default: throw new ArgumentException(nameof(condition));
        }
        var before = _disk.Snapshot();
        var ops = new FileOperations(_disk, _journal);
        var plan = ops.PrepareVerifiedMove(request, default);
        var why = condition == "no streams" ? Reason.CannotKeepStreams : Reason.NotSupported;
        Assert.Equal(why, Assert.Single(plan.Items).Refused);
        var result = Assert.Single(ops.Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(Outcome.Refused, result.Outcome);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_disk.Changes);
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("source server")]
    [InlineData("target server")]
    [InlineData("source FAT32")]
    [InlineData("target exFAT")]
    [InlineData("ReFS both")]
    [InlineData("no IDs")]
    [InlineData("target without IDs")]
    public void AMoveRunsBetweenMeasuredFileSystems(string condition)
    {
        var target = _disk.Find(To)!.Volume;
        switch (condition)
        {
            case "source server": _disk.MakeServer(From); break;
            case "target server": _disk.MakeServer(To); break;
            case "source FAT32":
                MakeFat32(_original.Volume);
                break;
            case "target exFAT":
                (target.FileSystem, target.GivesIds, target.KeepsStreams, target.KeepsPermissions)
                    = ("exFAT", false, false, false);
                _original.Streams.Clear();
                break;
            case "ReFS both": _original.Volume.FileSystem = target.FileSystem = "ReFS"; break;
            case "no IDs": _original.Volume.GivesIds = target.GivesIds = false; break;
            case "target without IDs": target.GivesIds = false; break;
            default: throw new ArgumentException(nameof(condition));
        }
        var plan = Plan();
        var result = Assert.Single(new FileOperations(_disk, _journal).Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
        Assert.Null(_disk.Find(Start));
        Assert.Equal("winter", _disk.Text(_disk.Find(Final)!));
        if (condition is "source FAT32" or "target exFAT") Assert.Empty(_disk.Find(Final)!.Streams);
        // Undo needs ids on both sides and both of them on this computer.
        Assert.Equal(condition == "ReFS both", result.Undo is not null);
        Assert.Equal(0, _disk.OpenHandles);
    }

    private void MakeFat32(FakeFiles.Volume volume)
    {
        (volume.FileSystem, volume.GivesIds, volume.KeepsStreams, volume.KeepsPermissions) = ("FAT32", false, false, false);
        _original.Streams.Clear();
    }

    [Theory]
    [InlineData(true, 2 * TimeSpan.TicksPerSecond, Outcome.Done, Reason.None)]
    [InlineData(true, 2 * TimeSpan.TicksPerSecond + 1, Outcome.Failed, Reason.SystemError)]
    [InlineData(false, 1, Outcome.Refused, Reason.TargetChanged)]
    public void OnlyAFatDestinationAllowsCoarseWriteTimes(bool toFat, long extraTicks, Outcome outcome, Reason reason)
    {
        MakeFat32(toFat ? _disk.Find(To)!.Volume : _original.Volume);
        var files = new Faulty(_disk, _journal);
        var before = _disk.Snapshot();
        var rounded = false;
        files.Meanwhile = _ =>
        {
            if (rounded || files.Names[^1] != "Flush") return;
            var copy = _disk.Find(To + @"\" + _journal.Records[^1].TempName)!;
            copy.Modified += extraTicks;
            rounded = true;
        };
        var plan = Plan();
        var result = Assert.Single(new FileOperations(files, files).Execute(plan, Answer(plan), null, default).Items);
        Assert.True(rounded);
        Assert.Equal((outcome, reason), (result.Outcome, result.Reason));
        Assert.Null(result.Undo);
        if (outcome == Outcome.Done)
        {
            Assert.Null(result.TempLeft);
            Assert.Null(_disk.Find(Start));
            var final = Assert.Single(_disk.Find(To)!.Children);
            Assert.Equal(Final, final.Path);
            Assert.Equal("winter", _disk.Text(final));
            Assert.Equal(_original.Modified + extraTicks, final.Modified);
            Assert.Empty(final.Streams);
            Assert.Equal(JournalStep.Finished, _journal.Records[^1].Step);
        }
        else
        {
            var copy = CheckUnpublishedCopy(result);
            Assert.Equal(_original.Modified + extraTicks, copy.Modified);
            Assert.Empty(copy.Streams);
            var after = _disk.Snapshot();
            Assert.True(after.Remove(copy.Path));
            Assert.Equal(before, after);
        }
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
            Assert.Empty(_disk.Changes);
            Assert.Empty(_journal.Records);
        }
        Assert.Equal(0, _disk.OpenHandles);
    }

    private sealed class Listening(IOperationJournal journal, Action<JournalRecord> after) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            journal.Write(record);
            after(record);
        }
    }

    private ItemResult RunWith(Action<JournalRecord> written)
    {
        var plan = Plan();
        var result = Assert.Single(new FileOperations(_disk, new Listening(_journal, written))
            .Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal(0, _disk.OpenHandles);
        return result;
    }

    [Theory]
    [InlineData("copy placed")]
    [InlineData("first compare")]
    [InlineData("last compare")]
    [InlineData("before removing")]
    public void CancellationAfterPlacementKeepsTheSource(string when)
    {
        using var stop = new CancellationTokenSource();
        var progress = new List<OperationProgress>();
        var plan = Plan();
        var journal = new Listening(_journal, row =>
        {
            if (row.Step == JournalStep.Committed && when == "copy placed") stop.Cancel();
        });
        var result = Assert.Single(new FileOperations(_disk, journal).Execute(plan, Answer(plan), new Observe(p =>
        {
            progress.Add(p);
            if (p.Phase == OperationPhase.Comparing && (when == "first compare" || when == "last compare" && p.Bytes == 18)
                || p.Phase == OperationPhase.RemovingSource && when == "before removing") stop.Cancel();
        }), stop.Token).Items);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((Outcome.CopiedSourceKept, Reason.ComparisonCancelled), (result.Outcome, result.Reason));
        Assert.Empty(_disk.Changes);
        Assert.Null(result.TempLeft);
        Assert.Null(result.Undo);
        Assert.False(result.NotRecorded);
        Assert.Equal(progress.Select(p => p.Bytes).Order(), progress.Select(p => p.Bytes));
        Assert.Equal(when == "before removing" ? 1 : 0, progress.Count(p => p.Phase == OperationPhase.RemovingSource));
        var compared = progress.Where(p => p.Phase == OperationPhase.Comparing).Select(p => p.Bytes).ToArray();
        if (when == "copy placed") Assert.Empty(compared);
        else Assert.Equal(when == "first compare" ? 9 : 18, compared[^1]);
        Assert.Single(progress, p => p.Phase == OperationPhase.Cancelling);
        Assert.Equal(OperationPhase.Cancelling, progress[^1].Phase);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed,
            JournalStep.SourceKept], _journal.Records.Select(r => r.Step));
        Assert.False(_journal.Records[^1].ContentsVerified);
        Assert.Equal(0, _disk.OpenHandles);
        CheckFiles(false);
    }

    [Theory]
    [InlineData(ChangePoint.Delete, (int)FsKind.AccessDenied, Outcome.CopiedSourceKept, false)]
    [InlineData(ChangePoint.Delete, (int)FsKind.InUse, Outcome.CopiedSourceKept, false)]
    [InlineData(ChangePoint.Delete, (int)FsKind.Other, Outcome.Unknown, false)]
    [InlineData(ChangePoint.Delete, (int)FsKind.ConnectionLost, Outcome.Unknown, false)]
    [InlineData(ChangePoint.Deleted, (int)FsKind.Other, Outcome.Unknown, true)]
    [InlineData(ChangePoint.Deleted, (int)FsKind.ConnectionLost, Outcome.Unknown, true)]
    public void ADeleteThatFailedIsNeverAskedForAgain(ChangePoint point, int kind, Outcome outcome, bool removed)
    {
        _disk.AtChange = at => at == point ? new((FsKind)kind, 6701) : default;
        var result = Run();
        Assert.Equal((outcome, 6701), (result.Outcome, result.WindowsError));
        Assert.Equal(outcome == Outcome.CopiedSourceKept ? Reason.SourceRemovalUnavailable
            : (FsKind)kind == FsKind.ConnectionLost ? Reason.ConnectionLost : Reason.SystemError, result.Reason);
        Assert.Null(result.TempLeft);
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed],
            _journal.Records.Select(r => r.Step).Take(3));
        Assert.Equal(outcome == Outcome.Unknown ? 3 : 4, _journal.Records.Count);
        Assert.Equal(outcome == Outcome.Unknown ? JournalStep.Committed : JournalStep.SourceKept, _journal.Records[^1].Step);
        Assert.Equal(outcome == Outcome.CopiedSourceKept, _journal.Records[^1].ContentsVerified);
        CheckFiles(removed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANameTakenRightAfterTheRemovalLeavesAnOpenRecord(bool source)
    {
        FakeFiles.Node? replacement = null;
        _disk.AtChange = point =>
        {
            if (point != ChangePoint.Deleted) return default;
            if (!source) FakeFiles.Remove(_disk.Find(Final)!);
            replacement = _disk.AddFile(source ? From : To, Name, "new occupant");
            return default;
        };
        var result = Run();
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.NotNull(replacement);
        Assert.Same(replacement, _disk.Find(source ? Start : Final));
        Assert.Equal("new occupant", _disk.Text(replacement));
        if (source) Assert.Equal(_original.Data, _disk.Find(Final)!.Data);
        else Assert.Null(_disk.Find(Start));
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AMappedSourceIsKeptWhetherItCanBeCopiedOrNot(bool writable)
    {
        var plan = Plan();
        var before = _disk.Snapshot();
        (writable ? _disk.WritableViews : _disk.ReadOnlyViews).Add(_original.Body);
        var result = Assert.Single(new FileOperations(_disk, _journal).Execute(plan, Answer(plan), null, default).Items);
        Assert.Null(result.Undo);
        Assert.Null(result.TempLeft);
        Assert.Equal(0, _disk.OpenHandles);
        // F78: a writable view prevents opening the source; a read-only view prevents only its deletion.
        if (writable)
        {
            Assert.Equal((Outcome.Refused, Reason.InUse), (result.Outcome, result.Reason));
            Assert.Equal(before, _disk.Snapshot());
            Assert.Same(_original, _disk.Find(Start));
            Assert.Empty(_disk.Changes);
            Assert.Empty(_journal.Records);
            return;
        }
        Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable), (result.Outcome, result.Reason));
        Assert.Equal([ChangePoint.Delete], _disk.Changes);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.SourceKept],
            _journal.Records.Select(r => r.Step));
        Assert.Equal(Name, Assert.Single(_disk.Find(To)!.Children).Name);
        CheckFiles(false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RefuseAnExistingStreamWriter(bool source)
    {
        static FakeFiles.Handle Write(FakeFiles.Node file) => new(file, FakeFiles.Right.Write, FakeFiles.Right.All) { Stream = Extra };
        var plan = Plan();
        var writer = source ? Write(_original) : null;
        var journal = new Listening(_journal, row =>
        {
            if (!source && row.Step == JournalStep.Committed) writer = Write(_disk.Find(Final)!);
        });
        ItemResult result;
        try { result = Assert.Single(new FileOperations(_disk, journal).Execute(plan, Answer(plan), null, default).Items); }
        finally { writer?.Dispose(); }
        Assert.NotNull(writer);
        Assert.Same(_original, _disk.Find(Start));
        Assert.Equal(0, _disk.OpenHandles);
        // A writer of a named stream alone does not stop the file from being opened; the comparison meets it.
        Assert.Equal((Outcome.Unknown, Reason.InUse), (result.Outcome, result.Reason));
        Assert.Empty(_disk.Changes);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        Assert.Equal(Name, Assert.Single(_disk.Find(To)!.Children).Name);
        CheckFiles(false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualLengthsAndTimestampsNeverStandInForAComparison(bool named)
    {
        var result = RunWith(row =>
        {
            if (row.Step != JournalStep.Committed) return;
            var copy = _disk.Find(Final)!;
            (named ? copy.Streams[Extra] : copy.Data)[^1] ^= 1;
        });
        Assert.Equal((Outcome.Unknown, Reason.ContentsDiffer), (result.Outcome, result.Reason));
        Assert.Same(_original, _disk.Find(Start));
        Assert.NotNull(_disk.Find(Final));
        Assert.Equal("winter"u8.ToArray(), _original.Data);
        Assert.Equal(new byte[] { 1, 2, 3 }, _original.Streams[Extra]);
        Assert.Empty(_disk.Changes);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProofMustStillHoldWhenTheSourceIsAboutToGo(bool source)
    {
        var next = _disk.AddFile(From, Other, "pine");
        var plan = Plan(Name, Other);
        var items = new FileOperations(_disk, _journal).Execute(plan, Answer(plan), new Observe(p =>
        {
            // A stream that appears after the comparison, which no time stamp shows.
            if (p.Phase == OperationPhase.RemovingSource) _disk.Find(source ? Start : Final)!.Streams[NewStream] = [19];
        }), default).Items;
        Assert.Equal(2, items.Count);
        Assert.Equal((Outcome.Unknown, Reason.VerificationLost), (items[0].Outcome, items[0].Reason));
        Assert.Null(items[0].Undo);
        Assert.Equal(Outcome.Failed, items[1].Outcome);
        Assert.Same(next, _disk.Find(From + @"\" + Other));
        Assert.Null(_disk.Find(To + @"\" + Other));
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        Assert.All(_journal.Records, entry => Assert.False(entry.ContentsVerified));
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Empty(_disk.Changes);
        Assert.Equal(new byte[] { 19 }, _disk.Find(source ? Start : Final)!.Streams[NewStream]);
        CheckFiles(false);
    }

    [Theory]
    [InlineData(true, "change time")]
    [InlineData(false, "change time")]
    [InlineData(true, "attributes")]
    [InlineData(false, "attributes")]
    [InlineData(true, "identity")]
    [InlineData(false, "identity")]
    [InlineData(true, "links")]
    [InlineData(false, "links")]
    public void AFileChangedAfterTheComparisonLeavesTheAttemptPending(bool source, string change)
    {
        var reached = 0;
        var item = Run(p =>
        {
            if (p.Phase != OperationPhase.RemovingSource) return;
            var file = _disk.Find(source ? Start : Final)!;
            switch (change)
            {
                case "change time": file.Changed++; break;
                case "attributes": file.Attributes |= FileAttributes.Hidden; break;
                case "identity": file.Id++; break;
                case "links": _disk.HardLink(source ? From : To, "alias.bin", file); break;
            }
            reached++;
        });
        Assert.Equal(1, reached);
        Assert.Equal(Outcome.Unknown, item.Outcome);
        Assert.Equal(source ? Reason.SourceChanged : Reason.TargetChanged, item.Reason);
        Assert.Equal(0, item.WindowsError);
        Assert.Null(item.TempLeft);
        Assert.False(item.NotRecorded);
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed],
            _journal.Records.Select(r => r.Step));
        Assert.False(_journal.Records[^1].ContentsVerified);
        Assert.Equal(!source && change == "links" ? 2 : 1, _disk.Find(To)!.Children.Count);
        Assert.Empty(_disk.Changes);
        CheckFiles(false);
    }

    [Fact]
    public void CancellationOnceTheDeleteIsAskedForCannotUndoIt()
    {
        using var stop = new CancellationTokenSource();
        _disk.AtChange = point =>
        {
            stop.Cancel();
            return default;
        };
        var result = Run(stop: stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
        Assert.Equal(JournalStep.Finished, _journal.Records[^1].Step);
        CheckFiles(true);
    }

    private List<string> Trace()
    {
        var trial = new VerifiedMoveTests();
        var files = new Faulty(trial._disk, trial._journal);
        var plan = trial.Plan();
        var result = Assert.Single(new FileOperations(files, files).Execute(plan, Answer(plan), null, default).Items);
        Assert.Equal((Outcome.Done, Reason.None, false), (result.Outcome, result.Reason, result.NotRecorded));
        Assert.Single(files.Names, "Delete");
        Assert.DoesNotContain("Replace", files.Names);
        Assert.Contains("Read", files.Names);
        Assert.Contains("CheckHandle", files.Names);
        return files.Names;
    }

    [Fact]
    public void FailureAtEveryFileOrJournalCallLeavesTheOriginalOrItsVerifiedCopy()
    {
        var calls = Trace();
        var checks = new TransferFaultChecks(calls);
        foreach (var fault in new[]
        {
            Fault.Refused, Fault.Lost, Fault.LostAfter, Fault.LostFrom, Fault.CrashBefore, Fault.CrashAfter,
        })
        for (var at = 1; at <= calls.Count; at++)
        {
            var trial = new VerifiedMoveTests();
            var plan = trial.Plan();
            var files = new Faulty(trial._disk, trial._journal, at, fault);
            ItemResult? item = null;
            try
            {
                item = Assert.Single(new FileOperations(files, files) { Pause = _ => { } }
                    .Execute(plan, Answer(plan), null, default).Items);
            }
            catch (Crash) when (files.Crashed) { }
            var where = $"{fault} at {at} {files.DescribeCall(at)}";
            Assert.True(files.Names.Count(c => c == "Delete") <= 1, where);
            Assert.True(trial._disk.OpenHandles == 0, where);
            var removed = trial._disk.Find(Start) is null;
            checks.Check(at, fault, files, trial._journal, item, trial._original, trial._disk.Find(To)!, Name,
                trial._disk.Find(Final) is not null, removed);
            if (removed || trial._disk.Find(Final) is not null) trial.CheckFiles(removed);
            else
            {
                Assert.Same(trial._original, trial._disk.Find(Start));
                Assert.Equal("winter"u8.ToArray(), trial._original.Data);
                Assert.Equal(new byte[] { 1, 2, 3 }, trial._original.Streams[Extra]);
            }
            if (!removed)
                Assert.DoesNotContain(trial._journal.Records, r => r.Step is JournalStep.SourceRemoved or JournalStep.Finished);
            // Once the source is gone, the record must at least say that the copy was in place.
            else
                Assert.Contains(trial._journal.Records[^1].Step,
                    (JournalStep[])[JournalStep.Committed, JournalStep.SourceRemoved, JournalStep.Finished]);
            if (item is null) continue;
            if (item.Outcome == Outcome.Done) Assert.True(removed, where);
            else if (item.Outcome == Outcome.CopiedSourceKept) Assert.True(!removed, where);
            else if (item.Outcome != Outcome.Unknown) Assert.True(!removed, where);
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
        var at = Trace().IndexOf("Journal " + fail) + 1;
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
        Assert.DoesNotContain(_journal.Records, r => r.Number != 0 || r.Step == fail || r.Step == JournalStep.Finished);
        if (fail != JournalStep.TempComplete) Assert.Null(item.TempLeft);
        if (fail is JournalStep.SourceRemoved or JournalStep.Finished)
        {
            Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
            CheckFiles(true);
        }
        else
        {
            Assert.Equal(Reason.JournalFailed, item.Reason);
            Assert.Same(_original, _disk.Find(Start));
            Assert.Empty(_disk.Changes);
            if (fail == JournalStep.Committed)
            {
                Assert.Equal(Outcome.Unknown, item.Outcome);
                CheckFiles(false);
            }
            else
            {
                Assert.Equal(Outcome.Failed, item.Outcome);
                Assert.Null(_disk.Find(Final));
                if (fail == JournalStep.TempComplete) CheckUnpublishedCopy(item);
                else
                {
                    Assert.Empty(_journal.Records);
                    Assert.Empty(_disk.Find(To)!.Children);
                }
            }
        }
        Assert.Equal(0, _disk.OpenHandles);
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
        Assert.Empty(_journal.Records);
        Assert.Same(_original, _disk.Find(Start));
        Assert.Empty(_disk.Find(To)!.Children);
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
    public void FailureRecordingAKeptSourceKeepsItsReasonAndStopsTheBatch(bool afterWrite)
    {
        var next = _disk.AddFile(From, Other, "autumn");
        var plan = Plan(Name, Other);
        _disk.AtChange = point => point == ChangePoint.Delete ? new(FsKind.AccessDenied, 5) : default;
        var ops = new FileOperations(_disk, new FailKeeping(_journal, afterWrite));
        var items = ops.Execute(plan, Answer(plan), null, default).Items;
        Assert.Equal(2, items.Count);
        Assert.Equal((Outcome.CopiedSourceKept, Reason.SourceRemovalUnavailable, 5, true),
            (items[0].Outcome, items[0].Reason, items[0].WindowsError, items[0].NotRecorded));
        Assert.Equal((Outcome.Failed, Reason.JournalFailed), (items[1].Outcome, items[1].Reason));
        Assert.Equal(afterWrite ? JournalStep.SourceKept : JournalStep.Committed, _journal.Records[^1].Step);
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
        Assert.Same(next, _disk.Find(From + @"\" + Other));
        Assert.Null(_disk.Find(To + @"\" + Other));
        Assert.Equal(0, _disk.OpenHandles);
        CheckFiles(false);
    }

    // FAT writes times in steps of two seconds. Only a volume that keeps no streams may differ by that much.
    [Theory]
    [InlineData(false, 1, true)]
    [InlineData(false, 2, true)]
    [InlineData(false, 3, false)]
    [InlineData(true, 1, false)]
    public void OnlyACoarseVolumeMayRoundTheTimesOfACopy(bool streams, int seconds, bool done)
    {
        var target = _disk.Find(To)!.Volume;
        target.FileSystem = streams ? "NTFS" : "exFAT";
        target.KeepsStreams = streams;
        if (!streams) _original.Streams.Clear();
        var result = RunWith(row =>
        {
            if (row.Step == JournalStep.TempComplete)
                _disk.Find(To + @"\" + row.TempName)!.Modified += seconds * TimeSpan.TicksPerSecond;
        });
        Assert.Equal(done, result.Outcome == Outcome.Done);
        Assert.Equal(done, _disk.Find(Start) is null);
    }

    // Only a volume that says it keeps no access lists has nothing to keep.
    [Fact]
    public void NoAnswerAboutAccessListsIsNotAnAnswerThatThereAreNone()
    {
        _disk.AddFile(To, Name, "old");
        var plan = new FileOperations(_disk, _journal).PrepareInteractive(
            new(OperationKind.Copy, _disk.Choose(From, Name), To, null), default);
        var files = new Faulty(_disk, _journal) { Busy = name => name is "KeepsPermissions" or "ReadAccess" };
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Overwrite },
            Confirmed.KeepsOldPermissions | Confirmed.LosesStreams);
        var result = Assert.Single(new FileOperations(files, _journal).Execute(plan, answers, null, default).Items);
        Assert.Equal((Outcome.Refused, Reason.CannotKeepPermissions), (result.Outcome, result.Reason));
        Assert.Equal("old", _disk.Text(_disk.Find(Final)!));
        Assert.Empty(_disk.Changes);
    }
}

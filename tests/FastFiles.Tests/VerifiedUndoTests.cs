using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class VerifiedUndoTests
{
    private const string From = @"C:\cones", To = @"D:\seeds", Name = "pine.bin", Spare = "pine (2).bin";
    private const string Original = From + @"\" + Name, Placed = To + @"\" + Name;
    private const string Extra = ":bud:$DATA";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly FileOperations _ops;
    private readonly Hooked _hooked;

    public VerifiedUndoTests()
    {
        _disk.AddFolder(@"C:\", "cones");
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "seeds");
        _disk.AddFile(From, Name, "whole").Streams[Extra] = [11, 13, 17];
        _ops = new FileOperations(_disk, _hooked = new(_journal));
    }

    private sealed class Hooked(IOperationJournal journal) : IOperationJournal
    {
        public Action<JournalRecord>? After;

        public void Write(JournalRecord record)
        {
            journal.Write(record);
            After?.Invoke(record);
        }
    }

    private ItemResult Move(FileOperations ops)
    {
        var request = new OperationRequest(OperationKind.Move, _disk.Choose(From, Name), To, null);
        var plan = ops.PrepareVerifiedMove(request, default);
        var choices = new Dictionary<int, ConflictChoice>();
        if (Assert.Single(plan.Items).Conflict is not null) choices.Add(0, ConflictChoice.KeepBoth);
        return Assert.Single(ops.Execute(plan, Answers.ForPlan(plan, choices), null, default).Items);
    }

    private UndoRecord Forward()
    {
        var moved = Move(_ops);
        Assert.Equal((Outcome.Done, Reason.None, false), (moved.Outcome, moved.Reason, moved.NotRecorded));
        Assert.NotNull(moved.Undo);
        Assert.Null(_disk.Find(Original));
        _disk.Changes.Clear();
        return moved.Undo;
    }

    private ItemResult Undo(UndoRecord record, CancellationToken stop = default)
    {
        var result = Assert.Single(_ops.Undo(record, stop).Items);
        Assert.Null(result.Undo);
        Assert.Equal(0, _disk.OpenHandles);
        return result;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ReturnOnlyTheMovedFileUnderItsOriginalName(bool keepBoth, bool named)
    {
        var source = _disk.Find(Original)!;
        if (!named) source.Streams.Clear();
        source.Attributes = FileAttributes.Hidden;
        var existing = keepBoth ? _disk.AddFile(To, Name, "untouched") : null;
        var undo = Forward();
        var targetName = keepBoth ? Spare : Name;
        var target = _disk.Find(To + @"\" + targetName)!;
        Assert.Equal((OperationKind.Move, Name, targetName), (undo.Kind, undo.SourceName, undo.TargetName));
        Assert.Equal((UInt128)target.Id, undo.Result.Id.File);
        Assert.Equal(target.Attributes, undo.Result.Attributes);
        // The alternate name in the original directory is unrelated to this undo.
        var other = _disk.AddFile(From, Spare, "another");
        var before = _journal.Records.Count;
        var result = Undo(undo);
        Assert.Equal((Outcome.Done, Reason.None, false), (result.Outcome, result.Reason, result.NotRecorded));
        Assert.Null(result.TempLeft);
        Assert.Null(result.AlternateName);
        var restored = _disk.Find(Original);
        Assert.NotNull(restored);
        Assert.NotSame(source.Body, restored.Body);
        Assert.NotSame(target.Body, restored.Body);
        Assert.Equal((source.Created, source.Modified), (restored.Created, restored.Modified));
        Assert.Equal("whole"u8.ToArray(), restored.Data);
        Assert.Equal(source.Attributes | FileAttributes.Archive, restored.Attributes);
        if (named) Assert.Equal(new byte[] { 11, 13, 17 }, restored.Streams[Extra]);
        else Assert.Empty(restored.Streams);
        Assert.Null(_disk.Find(To + @"\" + targetName));
        Assert.Same(other, _disk.Find(From + @"\" + Spare));
        Assert.Equal("another", _disk.Text(other));
        if (existing is not null)
        {
            Assert.Same(existing, _disk.Find(Placed));
            Assert.Equal("untouched", _disk.Text(existing));
        }
        Assert.Single(_disk.Changes, p => p == ChangePoint.Deleted);
        var records = _journal.Records.Skip(before).ToArray();
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed,
            JournalStep.SourceRemoved, JournalStep.Finished], records.Select(r => r.Step));
        Assert.NotEqual(_journal.Records[0].Operation, records[0].Operation);
        Assert.All(records, r =>
        {
            Assert.Equal((undo.TargetFolder, targetName), (r.SourceFolder, r.SourceName));
            Assert.Equal((undo.SourceFolder, Name), (r.TargetFolder, r.TargetName));
            Assert.Equal(undo.Result, r.Source);
            Assert.False(r.SameVolume || r.DidReplace);
        });
        Assert.Equal(Reason.SourceChanged, Undo(undo with { }).Reason);
        Assert.Equal(before + records.Length, _journal.Records.Count);
    }

    [Fact]
    public void PublicFieldsNeverAuthoriseAnUndoAndAnAlteredRecordDoesNotConsumeIt()
    {
        var undo = Forward();
        var before = _disk.Snapshot();
        var recorded = _journal.Records.Count;
        var variants = new[]
        {
            new UndoRecord(undo.Kind, undo.SourceFolder, undo.TargetFolder, undo.SourceName, undo.TargetName, undo.Result),
            undo with { Kind = OperationKind.Rename },
            undo with { SourceName = "other.bin" },
            undo with { TargetName = "Pine.bin" },
            undo with { SourceFolder = undo.SourceFolder with { FinalPath = From.ToUpperInvariant() } },
            undo with { TargetFolder = undo.TargetFolder with { FinalPath = To.ToUpperInvariant() } },
            undo with { SourceFolder = undo.SourceFolder with { Id = undo.SourceFolder.Id with { OnServer = true } } },
            undo with { TargetFolder = undo.TargetFolder with { Id = undo.TargetFolder.Id with { OnServer = true } } },
            undo with { Result = undo.Result with { Id = undo.Result.Id with { OnServer = true } } },
            undo with { Result = undo.Result with { Changed = undo.Result.Changed + 1 } },
        };
        foreach (var variant in variants) Assert.Equal(Reason.SourceChanged, Undo(variant).Reason);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_disk.Changes);
        Assert.Equal(recorded, _journal.Records.Count);
        Assert.Equal(Outcome.Done, Undo(undo with { }).Outcome);
        Assert.Equal(Reason.SourceChanged, Undo(undo).Reason);
    }

    [Fact]
    public void ASecondCallerCannotStartEvenWhileTheFirstIsStillCopying()
    {
        var undo = Forward();
        ItemResult? nested = null;
        _disk.WhileCopying = () =>
        {
            _disk.WhileCopying = null;
            nested = _ops.Undo(undo with { }, default).Items[0];
        };
        var result = Undo(undo);
        Assert.NotNull(nested);
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (nested.Outcome, nested.Reason));
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
    }

    [Fact]
    public async Task TwoCallersContendForOneTransfer()
    {
        var undo = Forward();
        using var gate = new Barrier(2);
        Task<ItemResult> Start() => Task.Factory.StartNew(() =>
        {
            Assert.True(gate.SignalAndWait(TimeSpan.FromSeconds(20)));
            return Assert.Single(_ops.Undo(undo with { }, default).Items);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var results = await Task.WhenAll(Start(), Start());
        Assert.Single(results, item => item is { Outcome: Outcome.Done, Reason: Reason.None });
        Assert.Single(results, item => item is { Outcome: Outcome.Refused, Reason: Reason.SourceChanged });
        Assert.Single(_disk.Changes, call => call == ChangePoint.Delete);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Equal("whole"u8.ToArray(), _disk.Find(Original)!.Data);
        Assert.Null(_disk.Find(Placed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameStampAndLengthDoNotProveTheOriginalContent(bool named)
    {
        var undo = Forward();
        var moved = _disk.Find(Placed)!;
        var data = named ? moved.Streams[Extra] : moved.Data;
        data[^1] ^= 1;
        var before = _disk.Snapshot();
        var count = _journal.Records.Count;
        var result = Undo(undo);
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (result.Outcome, result.Reason));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Same(moved, _disk.Find(Placed));
        Assert.Null(_disk.Find(Original));
        Assert.Equal(count, _journal.Records.Count);
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        data[^1] ^= 1; // The original contents match again, but this ticket has already been spent.
        _disk.Changes.Clear();
        Assert.Equal(Reason.SourceChanged, Undo(undo).Reason);
        Assert.Empty(_disk.Changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheContentCheckHandlesEmptyStreamsAndMultipleShortReads(bool empty)
    {
        var original = _disk.Find(Original)!;
        original.Data = empty ? [] : new byte[128 * 1024 + 13];
        if (!empty) new Random(81).NextBytes(original.Data);
        original.Streams[":seed:$DATA"] = [];
        original.Streams[":Zinc:$DATA"] = [9, 11, 13];
        var undo = Forward();
        var moved = _disk.Find(Placed)!;
        // The same streams, listed the other way round.
        var listed = moved.Streams.ToArray();
        moved.Streams.Clear();
        foreach (var (name, bytes) in listed.Reverse()) moved.Streams.Add(name, bytes);
        Assert.Equal(listed.Select(s => s.Key).Reverse(), moved.Streams.Keys);
        _disk.ReadsAtMost = 503;
        var result = Undo(undo);
        Assert.Equal(Outcome.Done, result.Outcome);
        var restored = _disk.Find(Original)!;
        Assert.Equal(original.Data, restored.Data);
        Assert.Equal(3, restored.Streams.Count);
        foreach (var (name, bytes) in original.Streams) Assert.Equal(bytes, restored.Streams[name]);
        Assert.Null(_disk.Find(Placed));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("short")]
    [InlineData("length")]
    [InlineData("open")]
    public void CannotReadBeforeUndoMeansNoWrite(string why)
    {
        var undo = Forward();
        var moved = _disk.Find(Placed)!;
        var before = _disk.Snapshot();
        var count = _journal.Records.Count;
        using var stop = new CancellationTokenSource();
        var faults = new Faulty(_disk, _journal);
        var reached = false;
        faults.Meanwhile = _ =>
        {
            if (reached || faults.Names[^1] != (why == "open" ? "OpenContent" : "Read")) return;
            reached = true;
            switch (why)
            {
                case "cancel": stop.Cancel(); break;
                case "short": _disk.ReadsAtMost = 0; break;
                case "length": faults.HandleSizeDifference = 1; break;
                case "open": throw new IOException();
            }
        };
        var result = Assert.Single(new FileOperations(faults, _journal).Undo(undo, stop.Token).Items);
        Assert.True(reached);
        Assert.Equal(why switch
        {
            "cancel" => (Outcome.Cancelled, Reason.Cancelled),
            "open" => (Outcome.Failed, Reason.SystemError),
            _ => (Outcome.Refused, Reason.SourceChanged),
        }, (result.Outcome, result.Reason));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Same(moved, _disk.Find(Placed));
        Assert.Null(_disk.Find(Original));
        Assert.Equal(count, _journal.Records.Count);
        Assert.Empty(_disk.Changes);
        Assert.Equal(0, _disk.OpenHandles);
        _disk.ReadsAtMost = int.MaxValue;
        _disk.Changes.Clear();
        Assert.Equal(Reason.SourceChanged, Undo(undo).Reason);
        Assert.Empty(_disk.Changes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaterIdenticalEditsToBothFilesCannotAuthoriseRemoval(bool named)
    {
        var undo = Forward();
        var moved = _disk.Find(Placed)!;
        _hooked.After = row =>
        {
            if (row.Step != JournalStep.Committed) return;
            foreach (var file in new[] { moved, _disk.Find(Original)! })
                (named ? file.Streams[Extra] : file.Data)[0] ^= 1;
        };
        var result = Undo(undo);
        Assert.Equal((Outcome.Unknown, Reason.SourceChanged), (result.Outcome, result.Reason));
        Assert.Same(moved, _disk.Find(Placed));
        Assert.NotNull(_disk.Find(Original));
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
    }

    [Theory]
    [InlineData("first parent")]
    [InlineData("second parent")]
    [InlineData("first path")]
    [InlineData("second path")]
    [InlineData("file")]
    [InlineData("case")]
    [InlineData("size")]
    [InlineData("created")]
    [InlineData("modified")]
    [InlineData("changed")]
    [InlineData("attributes")]
    [InlineData("links")]
    [InlineData("added stream")]
    [InlineData("removed stream")]
    [InlineData("renamed stream")]
    [InlineData("longer stream")]
    [InlineData("remote")]
    [InlineData("other filesystem")]
    public void ChangesAfterTheMovePreventCopyingAndRetireTheTicket(string what)
    {
        var undo = Forward();
        var file = _disk.Find(Placed)!;
        var (pristine, id, data, extra) = (_disk.Snapshot(), file.Id, file.Data, file.Streams[Extra]);
        var (created, modified, changed, attributes) = (file.Created, file.Modified, file.Changed, file.Attributes);
        var (first, second) = (_disk.Find(From)!, _disk.Find(To)!);
        var (firstId, secondId, volume, system) = (first.Id, second.Id, first.Body.Volume, file.Volume.FileSystem);
        FakeFiles.Node? link = null;
        switch (what)
        {
            case "first parent": _disk.Find(From)!.Id++; break;
            case "second parent": _disk.Find(To)!.Id++; break;
            case "first path": _disk.Find(From)!.Name = "CONES"; break;
            case "second path": _disk.Find(To)!.Name = "SEEDS"; break;
            case "file": file.Id++; break;
            case "case": file.Name = "PINE.BIN"; break;
            case "size": file.Data = [1]; break;
            case "created": file.Created++; break;
            case "modified": file.Modified++; break;
            case "changed": file.Changed++; break;
            case "attributes": file.Attributes |= FileAttributes.Hidden; break;
            case "links": link = _disk.HardLink(To, "second.bin", file); break;
            case "added stream": file.Streams[":new:$DATA"] = []; break;
            case "removed stream": file.Streams.Remove(Extra); break;
            case "renamed stream": file.Streams.Remove(Extra); file.Streams[":Bud:$DATA"] = [11, 13, 17]; break;
            case "longer stream": file.Streams[Extra] = [11, 13, 17, 19]; break;
            case "remote": _disk.MakeServer(From); break;
            case "other filesystem": file.Volume.FileSystem = "UDF"; break;
            default: throw new ArgumentException(nameof(what));
        }
        var before = _disk.Snapshot();
        var count = _journal.Records.Count;
        var result = Undo(undo);
        var why = what switch
        {
            "first parent" or "first path" => Reason.TargetChanged,
            "links" or "other filesystem" => Reason.NotSupported,
            "remote" => Reason.TargetChanged,
            _ => Reason.SourceChanged,
        };
        Assert.Equal((Outcome.Refused, why), (result.Outcome, result.Reason));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Same(file, _disk.Find(Placed));
        Assert.Null(_disk.Find(Original));
        Assert.Equal(count, _journal.Records.Count);
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        // Everything as it was again: only the spent ticket can be the reason now.
        (first.Id, first.Name, second.Id, second.Name) = (firstId, "cones", secondId, "seeds");
        (file.Id, file.Name, file.Data, file.Volume.FileSystem) = (id, Name, data, system);
        (file.Created, file.Modified, file.Changed, file.Attributes) = (created, modified, changed, attributes);
        if (link is not null) FakeFiles.Remove(link);
        first.Body.Volume = volume;
        file.Streams.Clear();
        file.Streams.Add(Extra, extra);
        Assert.Equal(pristine, _disk.Snapshot());
        _disk.Changes.Clear();
        Assert.Equal(Reason.SourceChanged, Undo(undo with { }).Reason);
        Assert.Empty(_disk.Changes);
    }

    private void CheckReturnCopy(ItemResult result)
    {
        Assert.NotNull(result.TempLeft);
        Assert.Equal(_journal.Records[^1].TempName, result.TempLeft);
        var copy = Assert.Single(_disk.Find(From)!.Children, n => n.Name != Name);
        Assert.Equal(result.TempLeft, copy.Name);
        Assert.Equal("whole", _disk.Text(copy));
        Assert.Single(copy.Streams);
        Assert.Equal(new byte[] { 11, 13, 17 }, copy.Streams[Extra]);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOriginalNameMustBeVacantEvenForKeepBoth(bool late)
    {
        var untouched = _disk.AddFile(To, Name, "existing");
        var undo = Forward();
        Assert.Equal(Spare, undo.TargetName);
        var moved = _disk.Find(To + @"\" + Spare);
        var count = _journal.Records.Count;
        FakeFiles.Node? occupant = null;
        void TakeName() => occupant = _disk.AddFile(From, Name, "arrived");
        if (late) _disk.WhileCopying = TakeName;
        else TakeName();
        var result = Undo(undo);
        Assert.Equal(Reason.NameTaken, result.Reason);
        Assert.Equal(late ? (Outcome.Failed, 2) : (Outcome.Refused, 0), (result.Outcome, result.WindowsError));
        Assert.False(result.NotRecorded);
        Assert.NotNull(occupant);
        Assert.Same(occupant, _disk.Find(Original));
        Assert.Equal("arrived", _disk.Text(occupant));
        Assert.Same(untouched, _disk.Find(Placed));
        Assert.Same(moved, _disk.Find(To + @"\" + Spare));
        Assert.Equal("existing", _disk.Text(untouched));
        Assert.Equal("whole", _disk.Text(moved!));
        Assert.Equal(new byte[] { 11, 13, 17 }, moved!.Streams[Extra]);
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        if (late)
        {
            Assert.Equal([JournalStep.Intended, JournalStep.TempComplete], _journal.Records.Skip(count).Select(r => r.Step));
            CheckReturnCopy(result);
        }
        else
        {
            Assert.Null(result.TempLeft);
            Assert.Same(occupant, Assert.Single(_disk.Find(From)!.Children));
            Assert.Equal(count, _journal.Records.Count);
        }
        FakeFiles.Remove(occupant);
        Assert.Equal(Reason.SourceChanged, Undo(undo).Reason);
        Assert.Null(_disk.Find(Original));
        if (late) CheckReturnCopy(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACorruptedReturnCopyCannotRemoveTheMovedFile(bool named)
    {
        var undo = Forward();
        var moved = _disk.Find(Placed)!;
        var changed = false;
        _hooked.After = row =>
        {
            if (row.Step != JournalStep.Committed) return;
            var copy = _disk.Find(Original)!;
            (named ? copy.Streams[Extra] : copy.Data)[^1] ^= 1;
            changed = true;
        };
        var result = Undo(undo);
        Assert.True(changed);
        Assert.Equal((Outcome.Unknown, Reason.ContentsDiffer), (result.Outcome, result.Reason));
        Assert.Same(moved, _disk.Find(Placed));
        Assert.Equal("whole"u8.ToArray(), moved.Data);
        Assert.Equal(new byte[] { 11, 13, 17 }, moved.Streams[Extra]);
        Assert.NotNull(_disk.Find(Original));
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        Assert.Equal(Reason.SourceChanged, Undo(undo).Reason);
    }

    [Fact]
    public void CancellationAfterPlacementKeepsBothFilesAndConsumesTheTicket()
    {
        var undo = Forward();
        using var stop = new CancellationTokenSource();
        _hooked.After = row =>
        {
            if (row.Step == JournalStep.Committed) stop.Cancel();
        };
        var result = Undo(undo, stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((Outcome.CopiedSourceKept, Reason.ComparisonCancelled), (result.Outcome, result.Reason));
        Assert.Empty(_disk.Changes);
        Assert.Equal(JournalStep.SourceKept, _journal.Records[^1].Step);
        Assert.Equal(_disk.Find(Placed)!.Data, _disk.Find(Original)!.Data);
        Assert.Equal(_disk.Find(Placed)!.Streams[Extra], _disk.Find(Original)!.Streams[Extra]);
        Assert.Equal(Reason.SourceChanged, Undo(undo).Reason);
    }

    [Theory]
    [InlineData(ChangePoint.Delete, false)]
    [InlineData(ChangePoint.Deleted, true)]
    public void NoRetryAfterAnUncertainReverseMove(ChangePoint fault, bool removed)
    {
        var undo = Forward();
        _disk.AtChange = point => point == fault ? new(FsKind.ConnectionLost, 59) : default;
        var result = Undo(undo);
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.Equal(removed, _disk.Find(Placed) is null);
        var copy = _disk.Find(Original)!;
        Assert.Equal("whole"u8.ToArray(), copy.Data);
        Assert.Equal(new byte[] { 11, 13, 17 }, copy.Streams[Extra]);
        Assert.Equal(JournalStep.Committed, _journal.Records[^1].Step);
        Assert.Equal(Reason.SourceChanged, Undo(undo with { }).Reason);
        Assert.Single(_disk.Changes, p => p == ChangePoint.Delete);
    }

    private sealed class BreakAt(MemoryJournal journal, JournalStep step, bool after) : IOperationJournal
    {
        public bool Armed = true;

        public void Write(JournalRecord record)
        {
            if (!Armed)
            {
                journal.Write(record);
                return;
            }
            if (record.Step != step || after) journal.Write(record);
            if (record.Step == step) throw new IOException();
        }
    }

    [Theory]
    [InlineData(JournalStep.SourceRemoved, false)]
    [InlineData(JournalStep.SourceRemoved, true)]
    [InlineData(JournalStep.Finished, false)]
    [InlineData(JournalStep.Finished, true)]
    public void AnIncompleteJournalNeverIssuesAnUndo(JournalStep fail, bool after)
    {
        var result = Move(new FileOperations(_disk, new BreakAt(_journal, fail, after)));
        Assert.Equal((Outcome.Done, Reason.None, true), (result.Outcome, result.Reason, result.NotRecorded));
        Assert.Null(result.Undo);
        Assert.Null(_disk.Find(Original));
        Assert.Equal("whole"u8.ToArray(), _disk.Find(Placed)!.Data);
    }

    [Theory]
    [InlineData(JournalStep.Intended, false)]
    [InlineData(JournalStep.Intended, true)]
    [InlineData(JournalStep.TempComplete, false)]
    [InlineData(JournalStep.TempComplete, true)]
    [InlineData(JournalStep.Committed, false)]
    [InlineData(JournalStep.Committed, true)]
    [InlineData(JournalStep.SourceRemoved, false)]
    [InlineData(JournalStep.SourceRemoved, true)]
    [InlineData(JournalStep.Finished, false)]
    [InlineData(JournalStep.Finished, true)]
    public void AFailedJournalDuringAnUndoNeverRemovesTheOnlyWholeFile(JournalStep fail, bool after)
    {
        var breaking = new BreakAt(_journal, fail, after) { Armed = false };
        var operations = new FileOperations(_disk, breaking);
        var undo = Move(operations).Undo!;
        var moved = _disk.Find(Placed)!;
        var count = _journal.Records.Count;
        _disk.Changes.Clear();
        breaking.Armed = true;
        var result = Assert.Single(operations.Undo(undo, default).Items);
        Assert.Null(result.Undo);
        Assert.True(result.NotRecorded);
        Assert.Equal(0, _disk.OpenHandles);
        var removed = fail is JournalStep.SourceRemoved or JournalStep.Finished;
        JournalStep[] steps = [JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed,
            JournalStep.SourceRemoved, JournalStep.Finished];
        Assert.Equal(steps.Take(Array.IndexOf(steps, fail) + (after ? 1 : 0)),
            _journal.Records.Skip(count).Select(r => r.Step));
        if (fail != JournalStep.TempComplete) Assert.Null(result.TempLeft);
        if (removed) Assert.Null(_disk.Find(Placed));
        else
        {
            Assert.Same(moved, _disk.Find(Placed));
            Assert.Equal("whole"u8.ToArray(), moved.Data);
            Assert.Equal(new byte[] { 11, 13, 17 }, moved.Streams[Extra]);
            Assert.Empty(_disk.Changes);
        }
        if (fail is JournalStep.Intended or JournalStep.TempComplete)
        {
            Assert.Equal((Outcome.Failed, Reason.JournalFailed), (result.Outcome, result.Reason));
            Assert.Null(_disk.Find(Original));
            if (fail == JournalStep.TempComplete) CheckReturnCopy(result);
            else Assert.Empty(_disk.Find(From)!.Children);
        }
        else
        {
            Assert.Equal(removed ? (Outcome.Done, Reason.None) : (Outcome.Unknown, Reason.JournalFailed),
                (result.Outcome, result.Reason));
            var copy = _disk.Find(Original)!;
            Assert.Equal("whole"u8.ToArray(), copy.Data);
            Assert.Equal(new byte[] { 11, 13, 17 }, copy.Streams[Extra]);
        }
        Assert.Equal(Reason.SourceChanged, Assert.Single(operations.Undo(undo, default).Items).Reason);
        Assert.Equal(0, _disk.OpenHandles);
        if (fail == JournalStep.TempComplete) CheckReturnCopy(result);
    }

    [Fact]
    public void OnlyACancellationBeforeTakingTheRecordLeavesItAvailable()
    {
        var undo = Forward();
        Assert.Equal(Outcome.Cancelled, Undo(undo, new CancellationToken(true)).Outcome);
        Assert.Empty(_disk.Changes);
        Assert.Equal(Outcome.Done, Undo(undo).Outcome);
        Assert.Equal(Reason.SourceChanged, Undo(undo with { }).Reason);
    }

    [Fact]
    public void TwoItemsHaveIndependentNamesStreamListsAndSingleAttempts()
    {
        const string other = "cedar.bin", typed = "different.dat";
        var sibling = _disk.AddFile(From, other, "second");
        sibling.Streams[":twig:$DATA"] = [19, 23];
        var old = _disk.AddFile(To, other, "existing");
        var request = new OperationRequest(OperationKind.Move, _disk.Choose(From, Name, other), To, null);
        var plan = _ops.PrepareVerifiedMove(request, default);
        var decisions = _ops.DecideConflicts(plan);
        Assert.Equal(Reason.None, decisions.Choose(ConflictChoice.KeepBoth, false, typed));
        var results = _ops.Execute(plan, decisions.Confirm(), null, default).Items;
        Assert.Equal(2, results.Count);
        var first = results[0].Undo;
        var second = results[1].Undo;
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal((other, typed), (second.SourceName, second.TargetName));

        Assert.Equal(Reason.SourceChanged, Undo(first with { Result = second.Result }).Reason);
        Assert.Equal(Outcome.Done, Undo(second).Outcome);
        Assert.Equal(Reason.SourceChanged, Undo(second).Reason);
        Assert.Same(old, _disk.Find(To + @"\" + other));
        Assert.Null(_disk.Find(To + @"\" + typed));
        Assert.Equal(new byte[] { 19, 23 }, _disk.Find(From + @"\" + other)!.Streams[":twig:$DATA"]);
        Assert.Null(_disk.Find(Original));
        Assert.Equal(Outcome.Done, Undo(first).Outcome);
        Assert.Equal(new byte[] { 11, 13, 17 }, _disk.Find(Original)!.Streams[Extra]);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("target path")]
    [InlineData("target remote")]
    [InlineData("stamp")]
    [InlineData("streams")]
    public void RecheckTheApprovedReversePlanBeforeTheFirstWrite(string changed)
    {
        var undo = Forward();
        var moved = _disk.Find(Placed)!;
        var count = _journal.Records.Count;
        var faults = new Faulty(_disk, _journal);
        var reached = false;
        faults.Meanwhile = _ =>
        {
            // The moved file is opened for the move back: the plan has been approved and nothing is written yet.
            if (reached || faults.Names[^1] != "Open ReadForMove") return;
            reached = true;
            switch (changed)
            {
                case "source": _disk.Find(To)!.Id++; break;
                case "target": _disk.Find(From)!.Id++; break;
                case "target path": _disk.Find(From)!.Name = "CONES"; break;
                case "target remote": _disk.Find(From)!.Volume.OnServer = true; break;
                case "stamp": moved.Changed++; break;
                case "streams": moved.Streams[":late:$DATA"] = [1]; break;
            }
        };
        var result = Assert.Single(new FileOperations(faults, _journal).Undo(undo, default).Items);
        Assert.True(reached);
        var why = changed switch
        {
            "target" or "target path" or "target remote" => Reason.TargetChanged,
            _ => Reason.SourceChanged,
        };
        Assert.Equal((Outcome.Refused, why, 0), (result.Outcome, result.Reason, result.WindowsError));
        Assert.False(result.NotRecorded);
        Assert.Null(result.Undo);
        Assert.Null(result.TempLeft);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Empty(_disk.Changes);
        Assert.Same(moved, _disk.Find(Placed));
        Assert.Null(_disk.Find(Original));
        Assert.Empty(_disk.Find(From)!.Children);
        Assert.Equal(count, _journal.Records.Count);
        Assert.Equal("whole", _disk.Text(moved));
        Assert.Equal(new byte[] { 11, 13, 17 }, moved.Streams[Extra]);
        Assert.Equal(changed == "streams" ? 2 : 1, moved.Streams.Count);
        if (changed == "streams") Assert.Equal(new byte[] { 1 }, moved.Streams[":late:$DATA"]);
        Assert.DoesNotContain("Copy", faults.Names);
        Assert.DoesNotContain("Delete", faults.Names);
        Assert.Equal(Reason.SourceChanged, Undo(undo).Reason);
    }
}

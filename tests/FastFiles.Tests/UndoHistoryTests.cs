using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class UndoHistoryTests
{
    [Fact]
    public void AKeptFolderIsShownAsAFolder() => Assert.True(KeepFolder().IsFolder);

    private const string From = @"C:\forest", To = @"C:\grove";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly UndoHistory _history = new();
    private readonly FileOperations _ops;

    public UndoHistoryTests()
    {
        _disk.AddFolder(@"C:\", "forest");
        _disk.AddFolder(@"C:\", "grove");
        _ops = new(_disk, _journal);
    }

    private OperationPlan Create(string name) =>
        _ops.Prepare(new(OperationKind.CreateFolder, null, From, name), default);

    private OperationResult Run(OperationPlan plan, FileOperations? engine = null, Answers? answers = null)
    {
        Assert.True(_history.Begin(plan));
        var result = (engine ?? _ops).Execute(plan, answers ?? Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(),
            Confirmed.KeepsOldPermissions), null, default);
        Assert.True(_history.Finish(plan, result));
        return result;
    }

    private UndoHistory.Attempt TakeNext() => Assert.IsType<UndoHistory.Attempt>(_history.Take(_history.Next));

    [Fact]
    public void MixedBatchShowsEverySuccessAndOffersOnlyActualTicketsInReverseOrder()
    {
        string[] names = ["ash", "fir", "elm", "oak", "pine"];
        foreach (var name in names) _disk.AddFile(From, name);
        _disk.AddFile(To, "Fir");
        _disk.AddFile(To, "elm");
        _disk.AddFile(To, "pine");
        var plan = _ops.PrepareInteractive(new(OperationKind.Move, _disk.Choose(From, names), To, null), default);
        var result = Run(plan, answers: Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>
        {
            [1] = ConflictChoice.Overwrite, [2] = ConflictChoice.KeepBoth, [4] = ConflictChoice.Skip,
        }, Confirmed.KeepsOldPermissions));
        Assert.Equal(Outcome.Skipped, result.Items[4].Outcome);
        Assert.Equal(4, _history.CompletedCount);
        Assert.Equal(["ash", "Fir", "elm (2)", "oak"], _history.Batch.Select(row => row.TargetName).ToArray());
        Assert.Equal([true, false, true, true], _history.Batch.Select(row => row.Available).ToArray());
        var batch = _history.Batch;
        Assert.Null(_history.Take(batch[1]));
        Assert.Same(batch[3], _history.Next);
        var before = _disk.Snapshot();
        var attempt = Assert.IsType<UndoHistory.Attempt>(_history.Take(batch[0]));
        Assert.Same(result.Items[0].Undo, attempt.Record);
        Assert.Null(_history.Next);
        Assert.Null(_history.Take(batch[3]));
        Assert.False(_history.Begin(Create("busy")));
        Assert.Equal(before, _disk.Snapshot());
        Assert.True(_history.Finish(attempt, _ops.Undo(attempt.Record, default)));
        Assert.Null(_history.Take(batch[0]));
        foreach (var index in new[] { 3, 2 })
        {
            var next = TakeNext();
            Assert.Same(batch[index], next.Row);
            var undo = _ops.Undo(next.Record, default);
            Assert.Equal(Outcome.Done, Assert.Single(undo.Items).Outcome);
            Assert.True(_history.Finish(next, undo));
        }
        Assert.Null(_history.Next);
        Assert.NotNull(_disk.Find(From + @"\elm"));
        Assert.NotNull(_disk.Find(To + @"\elm"));
        Assert.Empty(_history.Retained);
    }

    [Fact]
    public void ARefusalKeepsTheLastBatchButACopyDoesNotExposeAnEarlierUndo()
    {
        var first = Create("maple");
        var done = Run(first);
        var row = Assert.Single(_history.Batch);
        Assert.False(_history.Begin(first));
        Assert.False(_history.Begin(first with { }));
        Assert.Null(new UndoHistory().Take(row));
        Assert.Equal(Outcome.Refused, Assert.Single(Run(Create("maple")).Items).Outcome);
        Assert.Same(row, _history.Next);
        _disk.AddFile(From, "leaf");
        var copy = _ops.Prepare(new(OperationKind.Copy, _disk.Choose(From, "leaf"), To, null), default);
        Assert.True(_history.Begin(copy));
        Assert.False(_history.Finish(first, done));
        Assert.True(_history.Busy);
        Assert.True(_history.Finish(copy, _ops.Execute(copy, new(new Dictionary<int, ConflictChoice>()), null, default)));
        Assert.Equal(OperationKind.Copy, Assert.Single(_history.Batch).Kind);
        Assert.False(row.Available);
        Assert.Null(_history.Take(row));
        Assert.Null(_history.Next);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("different id")]
    [InlineData("short")]
    [InlineData("wrong number")]
    [InlineData("contradiction")]
    [InlineData("unknown")]
    [InlineData("source kept")]
    [InlineData("left temporary")]
    public void AChangedOrUnaccountedForBatchCannotExposeStaleUndo(string problem)
    {
        Run(Create("first"));
        var plan = Create("second");
        Assert.True(_history.Begin(plan));
        var item = new ItemResult(0, Outcome.Unknown, Reason.SystemError, 0, null);
        var result = new OperationResult(plan.Id, [item]);
        var reply = problem switch
        {
            "missing" => null,
            "different id" => result with { Id = Guid.NewGuid() },
            "short" => result with { Items = [] },
            "wrong number" => result with { Items = [item with { Number = 1 }] },
            "contradiction" => result with { Items = [item with { Outcome = Outcome.Done }] },
            "source kept" => result with { Items = [item with { Outcome = Outcome.CopiedSourceKept }] },
            "left temporary" => result with { Items = [item with { Outcome = Outcome.Cancelled, TempLeft = "part" }] },
            _ => result,
        };
        Assert.Equal(problem is "unknown" or "source kept" or "left temporary", _history.Finish(plan, reply));
        Assert.Empty(_history.Batch);
        Assert.Null(_history.Next);
        Assert.False(_history.Busy);
    }

    [Theory]
    [InlineData("unissued")]
    [InlineData("changed name")]
    [InlineData("changed route")]
    [InlineData("another operation")]
    public void AReceiptCannotBeRecreatedEditedOrTransferredToAnotherBatch(string change)
    {
        var plan = Create("fir");
        var submitted = change == "another operation" ? Create("fir") : plan;
        Assert.True(_history.Begin(submitted));
        var result = _ops.Execute(plan, new(new Dictionary<int, ConflictChoice>()), null, default);
        var item = Assert.Single(result.Items);
        var original = Assert.IsType<UndoRecord>(item.Undo);
        var passed = change switch
        {
            "unissued" => original with { Issued = null },
            "changed name" => original with { SourceName = "elsewhere" },
            "changed route" => original with { Result = original.Result with { Id = original.Result.Id with { OnServer = true } } },
            _ => original,
        };
        Assert.True(_history.Finish(submitted, result with { Id = submitted.Id, Items = [item with { Undo = passed }] }));
        Assert.Null(_history.Take(Assert.Single(_history.Batch)));
        Assert.Null(_history.Next);
        Assert.True(original.Issued!.AvailableFor(original, plan.Id, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AConfirmedRetentionIsOfferedSeparatelyEvenAfterAnIncompleteCreation(bool recovery)
    {
        var fault = new Faulty(_disk, _journal) { RefuseCreatedCheck = recovery };
        var created = Run(Create("hazel"), new FileOperations(fault, fault));
        var retained = created;
        if (recovery) Assert.Equal(Outcome.Failed, Assert.Single(created.Items).Outcome);
        else
        {
            var creating = TakeNext();
            retained = _ops.Undo(creating.Record, default);
            Assert.NotEqual(created.Id, retained.Id);
            Assert.True(_history.Finish(creating, retained));
        }
        var row = Assert.Single(_history.Retained);
        var receipt = Assert.Single(retained.Items).Retention;
        Assert.NotNull(receipt);
        Assert.Same(receipt, row.Retention);
        Assert.Equal((retained.Id, 0), (row.Operation, row.Number));
        Assert.True(row.Available);
        Assert.Null(_history.Next);
        var folder = _disk.Find(receipt.Location!);
        Assert.NotNull(folder);

        Run(Create("hazel"));
        var other = _history.Next;
        Assert.NotNull(other);
        var blocked = Assert.IsType<UndoHistory.Attempt>(_history.Take(row));
        Assert.Same(receipt.Restore, blocked.Record);
        var conflict = _ops.Undo(blocked.Record, default);
        Assert.Equal(Reason.NameTaken, Assert.Single(conflict.Items).Reason);
        Assert.True(_history.Finish(blocked, conflict));
        Assert.Same(other, _history.Next);
        Assert.Same(folder, _disk.Find(receipt.Location!));
        FakeFiles.Remove(_disk.Find(From + @"\hazel")!);
        var retry = Assert.IsType<UndoHistory.Attempt>(_history.Take(row));
        Assert.Same(blocked.Record, retry.Record);
        Assert.False(_history.Finish(blocked, conflict));
        Assert.True(_history.Busy);
        var restored = _ops.Undo(retry.Record, default);
        Assert.Equal(Outcome.Done, Assert.Single(restored.Items).Outcome);
        Assert.True(_history.Finish(retry, restored));
        Assert.Same(folder, _disk.Find(From + @"\hazel"));
        Assert.Empty(_history.Retained);
        Assert.Null(_history.Take(row));
        Assert.Same(other, _history.Next);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NameTakenAllowsExplicitRetryOnlyIfTheEngineAlsoReleasedTheAttempt(bool move)
    {
        var original = _disk.AddFile(From, "ash");
        var choice = _disk.Choose(From, "ash");
        var plan = _ops.Prepare(move ? new(OperationKind.Move, choice, To, null)
            : new(OperationKind.Rename, choice, null, "elm"), default);
        Run(plan);
        var first = TakeNext();
        var occupant = _disk.AddFile(From, "ash", "other");
        var blocked = _ops.Undo(first.Record, default);
        Assert.Equal(Reason.NameTaken, Assert.Single(blocked.Items).Reason);
        Assert.True(_history.Finish(first, blocked));
        Assert.Same(first.Row, _history.Next);
        Assert.Same(occupant, _disk.Find(From + @"\ash"));
        FakeFiles.Remove(occupant);
        var second = TakeNext();
        var result = _ops.Undo(second.Record, default);
        Assert.Equal(Outcome.Done, Assert.Single(result.Items).Outcome);
        Assert.True(_history.Finish(second, result));
        Assert.Null(_history.Next);
        Assert.Same(original, _disk.Find(From + @"\ash"));
    }

    [Theory]
    [InlineData("denied")]
    [InlineData("uncertain")]
    [InlineData("missing")]
    [InlineData("wrong ticket")]
    [InlineData("wrong number")]
    public void NoRetryAfterDenialUncertaintyOrAnUnmatchedReply(string reason)
    {
        _disk.AddFile(From, "fir");
        Run(_ops.Prepare(new(OperationKind.Rename, _disk.Choose(From, "fir"), null, "elm"), default));
        var attempt = TakeNext();
        var before = _disk.Snapshot();
        var fault = new Faulty(_disk, _journal, 1, Fault.Refused);
        var refused = new FileOperations(fault, _journal).Undo(attempt.Record, default);
        var item = Assert.Single(refused.Items);
        Assert.Equal((Outcome.Failed, Reason.SystemError, 5), (item.Outcome, item.Reason, item.WindowsError));
        var reply = reason switch
        {
            "missing" => null,
            "wrong ticket" => _ops.Undo(attempt.Record with { }, new CancellationToken(true)),
            "wrong number" => refused with { Items = [item with { Number = 1 }] },
            "uncertain" => refused with { Items = [item with { Outcome = Outcome.Unknown, Reason = Reason.InUse }] },
            _ => refused,
        };
        Assert.Equal(reason is "denied" or "uncertain", _history.Finish(attempt, reply));
        Assert.False(_history.Busy);
        Assert.Null(_history.Next);
        Assert.Null(_history.Take(attempt.Row));
        Assert.Equal(before, _disk.Snapshot());
    }

    [Fact]
    public void APreviousRecoveryWithTheSameSpellingCannotStandInForTheCurrentFolder()
    {
        Run(Create("hazel"));
        var first = TakeNext();
        var previous = _ops.Undo(first.Record, default);
        Assert.True(_history.Finish(first, previous));
        var retained = Assert.Single(_history.Retained);
        Run(Create("hazel"));
        var second = TakeNext();
        var current = _ops.Undo(second.Record, default);
        Assert.NotNull(Assert.Single(current.Items).Retention?.Restore);
        Assert.True(_history.Finish(second, current with { Id = previous.Id, Items = previous.Items }));
        Assert.Same(retained, Assert.Single(_history.Retained));
        Assert.Null(_history.Next);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAnUnspentTransferCanBeSelectedAfterCancellation(bool afterTaking)
    {
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "other");
        _disk.AddFile(From, "seed").Streams[":bud:$DATA"] = [3, 5];
        var request = new OperationRequest(OperationKind.Move, _disk.Choose(From, "seed"), @"D:\other", null);
        var result = Run(_ops.PrepareVerifiedMove(request, default));
        var row = Assert.Single(_history.Batch);
        Assert.Same(row, _history.Next);
        Assert.Same(row, _history.Next);
        var attempt = TakeNext();
        Assert.Same(Assert.Single(result.Items).Undo, attempt.Record);
        var before = _disk.Snapshot();
        using var stop = new CancellationTokenSource();
        var faults = new Faulty(_disk, _journal);
        if (afterTaking) faults.Meanwhile = _ => { if (faults.Names[^1] == "Read") stop.Cancel(); };
        else stop.Cancel();
        var cancelled = new FileOperations(faults, _journal).Undo(attempt.Record, stop.Token);
        Assert.Equal(Outcome.Cancelled, Assert.Single(cancelled.Items).Outcome);
        Assert.True(_history.Finish(attempt, cancelled));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Equal(!afterTaking, row.Available);
        if (afterTaking) Assert.Null(_history.Next);
        else
        {
            var retry = TakeNext();
            var restored = _ops.Undo(retry.Record, default);
            Assert.Equal(Outcome.Done, Assert.Single(restored.Items).Outcome);
            Assert.True(_history.Finish(retry, restored));
            Assert.Null(_history.Next);
        }
    }

    [Theory]
    [InlineData(UndoHistory.BatchLimit)]
    [InlineData(UndoHistory.BatchLimit + 1)]
    public void AnOversizedBatchIsNeverSilentlyTruncated(int count)
    {
        Run(Create("earlier"));
        var names = Enumerable.Range(0, count).Select(i => $"tree-{i}").ToArray();
        foreach (var name in names) _disk.AddFile(From, name);
        Run(_ops.Prepare(new(OperationKind.Move, _disk.Choose(From, names), To, null), default));
        Assert.Equal(count, _history.CompletedCount);
        Assert.Equal(count > UndoHistory.BatchLimit, _history.TooLarge);
        var view = new FastFiles.App.UndoText(_history, false);
        Assert.Equal(count > UndoHistory.BatchLimit ? 0 : count, view.Count);
        for (var index = 0; index < count; index++)
        {
            if (count > UndoHistory.BatchLimit) Assert.Null(view.Choice(index));
            else Assert.Equal(names[count - 1 - index], view.Choice(index)?.SourceName);
        }
        if (_history.TooLarge)
        {
            Assert.Empty(_history.Batch);
            Assert.Null(_history.Next);
        }
        else
        {
            Assert.Equal(count, _history.Batch.Length);
            Assert.Equal(names[^1], _history.Next?.SourceName);
        }
    }

    [Fact]
    public void DroppingOldRestorationsNeverRemovesTheFolder()
    {
        UndoHistory.Row? first = null;
        for (var i = 0; i <= UndoHistory.RetentionLimit; i++)
        {
            Run(Create($"tree-{i}"));
            var attempt = TakeNext();
            Assert.True(_history.Finish(attempt, _ops.Undo(attempt.Record, default)));
            first ??= Assert.Single(_history.Retained);
        }
        Assert.NotNull(first);
        Assert.Equal(UndoHistory.RetentionLimit, _history.Retained.Length);
        Assert.Equal(1, _history.DroppedRetentions);
        Assert.False(first.Available);
        Assert.Null(_history.Take(first));
        Assert.NotNull(_disk.Find(first.Retention!.Location!));
        Assert.All(_history.Retained, row => Assert.True(row.Available));
        Assert.Null(_history.Next);
    }

    private UndoHistory.Row KeepFolder()
    {
        Run(Create("willow"));
        var creation = TakeNext();
        Assert.True(_history.Finish(creation, _ops.Undo(creation.Record, default)));
        return Assert.Single(_history.Retained);
    }

    [Theory]
    [InlineData("denied", Outcome.Failed)]
    [InlineData("changed", Outcome.Refused)]
    [InlineData("disconnected", Outcome.Unknown)]
    [InlineData("no reply before", Outcome.Unknown)]
    [InlineData("no reply after", Outcome.Unknown)]
    [InlineData("other ticket", Outcome.Unknown)]
    [InlineData("inconsistent", Outcome.Unknown)]
    [InlineData("unspent", Outcome.Unknown)]
    public void RestoreWithoutConfirmedSuccessKeepsOnlyHistoricalLocations(string cause, Outcome expected)
    {
        if (cause == "disconnected") _disk.MakeServer();
        var row = KeepFolder();
        var receipt = Assert.IsType<FolderRetention>(row.Retention);
        var location = Assert.IsType<string>(receipt.Location);
        var folder = Assert.IsType<FakeFiles.Node>(_disk.Find(location));
        var attempt = Assert.IsType<UndoHistory.Attempt>(_history.Take(row));
        var ticket = attempt.Record;
        OperationResult? reply;
        switch (cause)
        {
            case "denied":
                var denied = new Faulty(_disk, _journal, 1, Fault.Refused);
                reply = new FileOperations(denied, _journal).Undo(ticket, default);
                break;
            case "changed":
                folder.Created++;
                reply = _ops.Undo(ticket, default);
                break;
            case "disconnected":
                var lost = new Faulty(_disk, _journal);
                lost.Meanwhile = _ =>
                {
                    if (lost.Names[^1] == "Rename")
                        foreach (var handle in folder.Open) handle.Dead = true;
                };
                reply = new FileOperations(lost, _journal).Undo(ticket, default);
                Assert.Equal(Outcome.Unknown, Assert.Single(reply.Items).Outcome);
                break;
            case "no reply before":
                reply = null;
                break;
            case "no reply after":
                Assert.Equal(Outcome.Done, Assert.Single(_ops.Undo(ticket, default).Items).Outcome);
                reply = null;
                break;
            case "other ticket":
                reply = _ops.Undo(ticket with { }, new CancellationToken(true));
                break;
            case "inconsistent":
                reply = _ops.Undo(ticket, default) with { Items = [new(0, Outcome.Done, Reason.SystemError, 0, null)] };
                break;
            default:
                reply = _ops.Undo(ticket, new CancellationToken(true)) with { Items = [new(0, Outcome.Done, Reason.None, 0, null)] };
                break;
        }
        Assert.Equal(reply is not null && cause != "other ticket", _history.Finish(attempt, reply));
        Assert.Same(row, Assert.Single(_history.Retained));
        Assert.Equal(expected, row.RestoreOutcome);
        if (cause == "denied") Assert.Equal(5, row.RestoreWindowsError);
        Assert.False(row.Available);
        Assert.Null(_history.Take(row));
        Assert.Null(_history.Next);
        var hint = Assert.IsType<FolderRetention>(row.Retention);
        Assert.Equal(receipt.OriginalPath, hint.OriginalPath);
        Assert.Equal(location, row.LastRetainedPath);
        Assert.Equal(location, hint.ProposedPath);
        Assert.Null(hint.Location);
        Assert.Null(hint.Restore);
        Assert.Same(folder, _disk.Find(cause is "no reply after" or "inconsistent" ? receipt.OriginalPath : location));
    }

    private sealed class FailWrite(JournalStep step) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            if (record.Step == step) throw new IOException();
        }
    }

    [Fact]
    public void FailingTheLastJournalWriteDoesNotLoseTheOnlyRestorationTicket()
    {
        Run(Create("laurel"));
        var attempt = TakeNext();
        var undo = new FileOperations(_disk, new FailWrite(JournalStep.Finished)).Undo(attempt.Record, default);
        var item = Assert.Single(undo.Items);
        Assert.Equal((Outcome.Done, Reason.JournalFailed, 0), (item.Outcome, item.Reason, item.WindowsError));
        Assert.True(item.NotRecorded);
        Assert.True(_history.Finish(attempt, undo));
        var row = Assert.Single(_history.Retained);
        var folder = Assert.IsType<FakeFiles.Node>(_disk.Find(row.Retention!.Location!));
        Assert.Null(_disk.Find(From + @"\laurel"));
        var restore = Assert.IsType<UndoHistory.Attempt>(_history.Take(row));
        Assert.Same(item.Retention!.Restore, restore.Record);
        Assert.True(_history.Finish(restore, _ops.Undo(restore.Record, default)));
        Assert.Equal(Outcome.Done, row.RestoreOutcome);
        Assert.Same(folder, _disk.Find(From + @"\laurel"));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("busy")]
    [InlineData("intent")]
    public void RetryStaysExplicitAndConfirmedRestorationRetiresEvenWhenTheLastWriteFails(string cause)
    {
        var row = KeepFolder();
        var first = Assert.IsType<UndoHistory.Attempt>(_history.Take(row));
        var reply = cause switch
        {
            "cancelled" => _ops.Undo(first.Record, new CancellationToken(true)),
            "busy" => new FileOperations(new Faulty(_disk, _journal, 1, Fault.InUse), _journal).Undo(first.Record, default),
            _ => new FileOperations(_disk, new FailWrite(JournalStep.Intended)).Undo(first.Record, default),
        };
        Assert.True(_history.Finish(first, reply));
        Assert.Same(row, Assert.Single(_history.Retained));
        Assert.Null(row.RestoreOutcome);
        Assert.Same(first.Record, row.Retention?.Restore);
        Assert.Null(_disk.Find(From + @"\willow"));
        var retry = Assert.IsType<UndoHistory.Attempt>(_history.Take(row));
        var restored = new FileOperations(_disk, new FailWrite(JournalStep.Committed)).Undo(retry.Record, default);
        var item = Assert.Single(restored.Items);
        Assert.Equal((Outcome.Done, Reason.JournalFailed), (item.Outcome, item.Reason));
        Assert.True(_history.Finish(retry, restored));
        Assert.Empty(_history.Retained);
        Assert.Equal(Outcome.Done, row.RestoreOutcome);
        Assert.Null(row.Retention?.Restore);
        Assert.Null(row.Retention?.Location);
        Assert.NotNull(_disk.Find(From + @"\willow"));
    }
}

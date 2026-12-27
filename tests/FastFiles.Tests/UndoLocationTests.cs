using FastFiles.App;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class UndoLocationTests
{
    private const string From = @"C:\forest", To = @"C:\grove", Name = "ash.txt";
    private readonly FakeFiles _disk = new();
    private readonly FakeFiles.Node _source, _target, _file;
    private readonly MemoryJournal _journal = new();
    private readonly FileOperations _ops;

    public UndoLocationTests()
    {
        _source = _disk.AddFolder(@"C:\", "forest");
        _target = _disk.AddFolder(@"C:\", "grove");
        _file = _disk.AddFile(From, Name, "seed");
        _ops = new(_disk, _journal);
    }

    private UndoRecord Forward(bool move)
    {
        var items = _disk.Choose(From, Name);
        var plan = _ops.Prepare(move ? new(OperationKind.Move, items, To, null)
            : new(OperationKind.Rename, items, null, "oak.txt"), default);
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), Confirmed.KeepsOldPermissions);
        var done = Assert.Single(_ops.Execute(plan, answers, null, default).Items);
        Assert.Equal(Outcome.Done, done.Outcome);
        return Assert.IsType<UndoRecord>(done.Undo);
    }

    private void Change(string change)
    {
        switch (change)
        {
            case "spelling": _file.Name = _file.Name.ToUpperInvariant(); break;
            case "created": _file.Created++; break;
            case "file id": _file.Id += 500; break;
            case "current id": _target.Id += 500; break;
            case "return id": _source.Id += 500; break;
            case "normalized": _disk.NormalizedName = _file.Path.ToUpperInvariant(); break;
            case "return case": _source.Name = "Forest"; break;
            case "current case": _target.Name = "Grove"; break;
            case "server": _disk.MakeServer(); break;
            case "file server": _disk.MakeServer(_file.Path); break;
            case "return server": _disk.MakeServer(From); break;
            case "restricted": _source.Access = FakeFiles.Everyone(3, 1); break;
            case "unknown item": _file.Access = null; break;
            case "unknown folder": _source.Access = null; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
    }

    private sealed class DuringWrite(Action change) : IOperationJournal
    {
        public int Intents { get; private set; }
        public List<JournalStep> Steps { get; } = [];
        public void Write(JournalRecord record)
        {
            Steps.Add(record.Step);
            if (record.Step != JournalStep.Intended) return;
            Intents++;
            change();
        }
    }

    [Theory]
    [InlineData(false, "normalized")]
    [InlineData(true, "normalized")]
    [InlineData(true, "file id")]
    [InlineData(false, "file id")]
    [InlineData(true, "current id")]
    [InlineData(true, "return id")]
    [InlineData(false, "spelling")]
    [InlineData(false, "created")]
    [InlineData(false, "return case")]
    [InlineData(false, "server")]
    [InlineData(false, "file server")]
    [InlineData(true, "spelling")]
    [InlineData(true, "created")]
    [InlineData(true, "return case")]
    [InlineData(true, "current case")]
    [InlineData(true, "server")]
    [InlineData(true, "file server")]
    [InlineData(true, "return server")]
    [InlineData(true, "restricted")]
    [InlineData(true, "unknown item")]
    [InlineData(true, "unknown folder")]
    public void RecheckTheExactLocationsAndReturnPermissionsBeforeAndAfterTheIntent(bool move, string change)
    {
        foreach (var late in new[] { false, true })
        {
            var trial = new UndoLocationTests();
            var undo = trial.Forward(move);
            var parent = trial._file.Parent;
            var name = trial._file.Name;
            if (!late) trial.Change(change);
            var journal = new DuringWrite(() =>
            {
                if (late) trial.Change(change);
            });
            var result = new FileOperations(trial._disk, journal).Undo(undo, default);
            var item = Assert.Single(result.Items);
            if (item.Reason == Reason.CannotKeepPermissions)
            {
                var text = OperationText.Undo(undo, result);
                Assert.Contains("可能讓更多人存取", text);
                Assert.Contains("未移回原位置", text);
            }
            Assert.Equal(Outcome.Refused, item.Outcome);
            Assert.Equal(change switch
            {
                "return case" or "return server" or "return id" when move => Reason.TargetChanged,
                "current id" when !late => Reason.TargetChanged,
                "restricted" or "unknown item" or "unknown folder" => Reason.CannotKeepPermissions,
                _ => Reason.SourceChanged
            }, item.Reason);
            Assert.Equal(late ? 1 : 0, journal.Intents);
            if (late) Assert.Equal([JournalStep.Intended, JournalStep.Failed], journal.Steps);
            else Assert.Empty(journal.Steps);
            Assert.Same(parent, trial._file.Parent);
            Assert.Equal(change == "spelling" ? name.ToUpperInvariant() : name, trial._file.Name);
            Assert.Equal("seed", trial._disk.Text(trial._file));
            Assert.Null(trial._disk.Find(From + "\\" + Name));
            Assert.Equal(0, trial._disk.OpenHandles);
            Assert.DoesNotContain(trial._source.Children, child => child.Name.EndsWith(".hold", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACompletedUndoCannotBeReplayedEvenAfterTheSameItemReturns(bool move)
    {
        var undo = Forward(move);
        Assert.Equal(Outcome.Done, Assert.Single(_ops.Undo(undo with { }, default).Items).Outcome);
        var current = Forward(move);
        var before = _disk.Snapshot();
        var count = _journal.Records.Count;
        var replay = Assert.Single(_ops.Undo(undo, default).Items);
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (replay.Outcome, replay.Reason));
        Assert.Equal(count, _journal.Records.Count);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Equal(Outcome.Done, Assert.Single(_ops.Undo(current, default).Items).Outcome);
        Assert.Same(_file, _disk.Find(From + "\\" + Name));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARecordCopyCannotStartAnotherUndoWhileTheFirstIsWriting(bool move)
    {
        var undo = Forward(move);
        ItemResult? second = null;
        var journal = new DuringWrite(() => second = Assert.Single(_ops.Undo(undo with { }, default).Items));
        var result = new FileOperations(_disk, journal).Undo(undo, default);
        Assert.Equal(Outcome.Done, Assert.Single(result.Items).Outcome);
        Assert.NotNull(second);
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (second.Outcome, second.Reason));
        Assert.Same(_file, _disk.Find(From + "\\" + Name));
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnOccupiedOldNameCanBeResolvedBeforeTryingTheUndoAgain(bool move)
    {
        var undo = Forward(move);
        var occupant = _disk.AddFile(From, Name, "other");
        var blocked = Assert.Single(_ops.Undo(undo, default).Items);
        Assert.Equal((Outcome.Refused, Reason.NameTaken), (blocked.Outcome, blocked.Reason));
        Assert.Same(occupant, _disk.Find(From + "\\" + Name));
        FakeFiles.Remove(occupant);
        Assert.Equal(Outcome.Done, Assert.Single(_ops.Undo(undo with { }, default).Items).Outcome);
        Assert.Same(_file, _disk.Find(From + "\\" + Name));
        Assert.Equal(Reason.SourceChanged, Assert.Single(_ops.Undo(undo, default).Items).Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AConflictReportedByTheRenameCallDoesNotReleaseAnOrdinaryTicket(bool move)
    {
        var undo = Forward(move);
        FakeFiles.Node? late = null;
        var journal = new DuringWrite(() => late = _disk.AddFile(From, Name, "late"));
        var reply = new FileOperations(_disk, journal).Undo(undo, default);
        Assert.Equal(Reason.NameTaken, Assert.Single(reply.Items).Reason);
        Assert.NotNull(late);
        Assert.Same(late, _disk.Find(From + "\\" + Name));
        Assert.Equal("late", _disk.Text(late));
        FakeFiles.Remove(late);
        var before = _disk.Snapshot();
        Assert.Equal(Reason.SourceChanged, Assert.Single(_ops.Undo(undo with { }, default).Items).Reason);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConcurrentCopyCannotReachTheDiskWhileTheFirstIsPaused(bool move)
    {
        var undo = Forward(move);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var journal = new DuringWrite(() =>
        {
            entered.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
        });
        var first = Task.Run(() => new FileOperations(_disk, journal).Undo(undo, default));
        ItemResult other;
        var calls = new Faulty(_disk, _journal);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(first.IsCompleted);
            other = Assert.Single(new FileOperations(calls, _journal).Undo(undo with { }, default).Items);
            Assert.False(first.IsCompleted);
        }
        finally
        {
            resume.Set();
            await first;
        }
        Assert.Equal(0, calls.Calls);
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (other.Outcome, other.Reason));
        Assert.Equal(Outcome.Done, Assert.Single((await first).Items).Outcome);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoSimultaneousCopiesShareExactlyOneAttempt(bool move)
    {
        var undo = Forward(move);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<ItemResult> Take()
        {
            await start.Task;
            return Assert.Single(_ops.Undo(undo with { }, default).Items);
        }
        var first = Take();
        var second = Take();
        start.SetResult();
        var pair = await Task.WhenAll(first, second);
        Assert.Single(pair, r => r.Outcome == Outcome.Done);
        Assert.Single(pair, r => r is { Outcome: Outcome.Refused, Reason: Reason.SourceChanged });
        Assert.Same(_file, _disk.Find(From + "\\" + Name));
        Assert.Equal(0, _disk.OpenHandles);
    }
}

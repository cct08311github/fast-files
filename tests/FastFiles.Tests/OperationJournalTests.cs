using FastFiles.App;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class OperationJournalTests
{
    private const string Folder = @"C:\grove", Other = @"C:\forest";
    private readonly FakeFiles _disk = new();

    public OperationJournalTests()
    {
        _disk.AddFolder(@"C:\", "grove");
        _disk.AddFolder(@"C:\", "forest");
        _disk.AddFile(Folder, "ash");
        _disk.AddFile(Folder, "fir");
    }

    [Theory]
    [InlineData(OperationKind.Copy, false)]
    [InlineData(OperationKind.Copy, true)]
    [InlineData(OperationKind.Move, false)]
    [InlineData(OperationKind.Move, true)]
    [InlineData(OperationKind.Rename, false)]
    [InlineData(OperationKind.CreateFolder, false)]
    public void FailureToOpenStopsBeforeFirstChangeAndDoesNotRetry(OperationKind kind, bool replace)
    {
        if (replace) _disk.AddFile(Other, "ash", "maple");
        var calls = 0;
        using var journal = new OperationJournal(() => { calls++; throw new UnauthorizedAccessException(); }, null);
        var ops = new FileOperations(_disk, journal);
        var snapshot = _disk.Snapshot();
        var request = kind switch
        {
            OperationKind.CreateFolder => new OperationRequest(kind, null, Folder, "oak"),
            OperationKind.Rename => new(kind, _disk.Choose(Folder, "ash"), null, "oak"),
            _ => new(kind, _disk.Choose(Folder, "ash", "fir"), Other, null)
        };
        var plan = ops.PrepareInteractive(request, default);
        var choices = new Dictionary<int, ConflictChoice>();
        if (replace)
        {
            Assert.True(plan.Items[0].Conflict?.MayOverwrite);
            choices.Add(0, ConflictChoice.Overwrite);
        }
        Assert.Equal(0, calls);
        var result = ops.Execute(plan, Answers.ForPlan(plan, choices, Confirmed.KeepsOldPermissions), null, default);
        Assert.Equal(1, calls);
        Assert.Equal(plan.Items.Count, result.Items.Count);
        Assert.All(result.Items, item =>
        {
            Assert.Equal(Outcome.Failed, item.Outcome);
            Assert.Equal(Reason.JournalFailed, item.Reason);
            Assert.Null(item.Undo);
            Assert.Null(item.TempLeft);
        });
        Assert.Equal(snapshot, _disk.Snapshot());
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(true, ConflictChoice.KeepBoth)]
    [InlineData(true, ConflictChoice.Skip)]
    [InlineData(false, ConflictChoice.Skip)]
    public void CancelOrSkipDoesNotCreateAnEmptyJournal(bool cancel, ConflictChoice choice)
    {
        _disk.AddFile(Other, "ash");
        var calls = 0;
        var snapshot = _disk.Snapshot();
        var journal = new OperationJournal(() => { calls++; throw new IOException(); }, null);
        var ops = new FileOperations(_disk, journal);
        var plan = ops.PrepareInteractive(new(OperationKind.Copy, _disk.Choose(Folder, "ash"), Other, null), default);
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = choice });
        var result = ops.Execute(plan, answers, null, new CancellationToken(cancel));
        Assert.Equal(cancel ? Outcome.Cancelled : Outcome.Skipped, Assert.Single(result.Items).Outcome);
        journal.Dispose();
        Assert.Throws<ObjectDisposedException>(() => journal.Write(null!));
        Assert.Equal(0, calls);
        Assert.Equal(snapshot, _disk.Snapshot());
    }

    [Fact]
    public void AWholeBatchSharesOneReadableJournal()
    {
        using var box = Sandbox.Create();
        var folder = FileJournalTests.CreateSettings(box.Root);
        var id = Guid.NewGuid();
        var calls = 0;
        var journal = new OperationJournal(() => { calls++; return new FileJournal(box.Root, id); }, null);
        var ops = new FileOperations(_disk, journal);
        var plan = ops.PrepareInteractive(new(OperationKind.Copy, _disk.Choose(Folder, "ash", "fir"), Other, null), default);
        using (journal)
        {
            var result = ops.Execute(plan, Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>()), null, default);
            Assert.All(result.Items, item => Assert.Equal(Outcome.Done, item.Outcome));
        }
        journal.Dispose();
        Assert.Equal(1, calls);
        Assert.Single(Directory.GetFiles(folder, "*.ffj"));
        var page = FileJournal.ReadPages(box.Root, id, default).Single();
        Assert.Equal(JournalProblem.None, page.Problem);
        Assert.Empty(page.Unfinished);
        Assert.All(page.Records, record => Assert.Equal(plan.Id, record.Operation));
        Assert.Equal([0, 1], page.Records.Where(r => r.Step == JournalStep.Finished).Select(r => r.Number));
    }
}

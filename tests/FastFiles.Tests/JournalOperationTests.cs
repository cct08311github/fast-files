using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class JournalOperationTests
{
    private const string From = @"C:\from", To = @"C:\to";
    private static readonly Answers Nothing = new(new Dictionary<int, ConflictChoice>());

    private static FakeFiles Disk()
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "from");
        disk.AddFolder(@"C:\", "to");
        disk.AddFile(From, "a.txt", "the whole content");
        disk.AddFile(From, "b.txt", "second");
        return disk;
    }

    private sealed class Journal(Action<JournalStep> writing) : IOperationJournal
    {
        public List<JournalStep> Attempts { get; } = [];

        public void Write(JournalRecord record)
        {
            Attempts.Add(record.Step);
            writing(record.Step);
        }
    }

    [Fact]
    public void AnUnrecordedFailureStopsTheBatchAndKeepsBothReasons()
    {
        var disk = Disk();
        disk.Find(@"C:\")!.Volume.Free = 8;
        var before = disk.Snapshot();
        var journal = new Journal(step => { if (step == JournalStep.Failed) throw new IOException(); });
        var operations = new FileOperations(disk, journal);
        var request = new OperationRequest(OperationKind.Copy, disk.Choose(From, "a.txt", "b.txt"), To, null);
        var items = operations.Execute(operations.Prepare(request, default), Nothing, null, default).Items;
        Assert.Equal((Outcome.Failed, Reason.DiskFull, true), (items[0].Outcome, items[0].Reason, items[0].NotRecorded));
        Assert.Equal((Outcome.Failed, Reason.JournalFailed), (items[1].Outcome, items[1].Reason));
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], journal.Attempts);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(OperationKind.Rename, false)]
    [InlineData(OperationKind.CreateFolder, false)]
    [InlineData(OperationKind.Move, false)]
    [InlineData(OperationKind.Rename, true)]
    [InlineData(OperationKind.CreateFolder, true)]
    [InlineData(OperationKind.Move, true)]
    public void CancellationWhileWritingTheIntentPreventsTheChange(OperationKind kind, bool back)
    {
        var disk = Disk();
        var request = kind switch
        {
            OperationKind.Rename => new OperationRequest(kind, disk.Choose(From, "a.txt"), null, "new.txt"),
            OperationKind.Move => new OperationRequest(kind, disk.Choose(From, "a.txt"), To, null),
            _ => new OperationRequest(kind, null, To, "new")
        };
        using var stop = new CancellationTokenSource();
        var journal = new Journal(step => { if (step == JournalStep.Intended) stop.Cancel(); });
        var operations = new FileOperations(disk, journal);
        var plan = operations.Prepare(request, default);
        var undo = back ? new FileOperations(disk, new MemoryJournal()).Execute(plan, Nothing, null, default).Items[0].Undo : null;
        var before = disk.Snapshot();
        var result = back ? operations.Undo(undo!, stop.Token) : operations.Execute(plan, Nothing, null, stop.Token);
        var item = Assert.Single(result.Items);
        Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (item.Outcome, item.Reason));
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], journal.Attempts);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(JournalStep.Failed)]
    [InlineData(JournalStep.Finished)]
    public void AFailedLastWriteOnUndoIsReportedEvenWhenCancelled(JournalStep error)
    {
        var disk = Disk();
        var operations = new FileOperations(disk, new MemoryJournal());
        var request = new OperationRequest(OperationKind.CreateFolder, null, To, "new");
        var undo = operations.Execute(operations.Prepare(request, default), Nothing, null, default).Items[0].Undo!;
        using var stop = new CancellationTokenSource();
        var journal = new Journal(step =>
        {
            if (step == JournalStep.Intended && error == JournalStep.Failed) stop.Cancel();
            if (step == error) throw new IOException();
        });
        var item = Assert.Single(new FileOperations(disk, journal).Undo(undo, stop.Token).Items);
        Assert.True(item.NotRecorded);
        Assert.Equal([JournalStep.Intended, error], journal.Attempts);
        var cancelled = error == JournalStep.Failed;
        Assert.Equal(cancelled ? (Outcome.Cancelled, Reason.Cancelled) : (Outcome.Done, Reason.JournalFailed),
            (item.Outcome, item.Reason));
        Assert.Equal(cancelled, disk.Find(To + @"\new") is not null);
        Assert.Equal(cancelled ? Outcome.Done : Outcome.Refused, operations.Undo(undo, default).Items[0].Outcome);
    }
}

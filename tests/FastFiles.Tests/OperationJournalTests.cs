using FastFiles.App;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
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

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void ZipIntentPrecedesAnyChangeAndAnUnwrittenEndRemainsPending(bool pack, bool cancel, bool loseEnd)
    {
        using var box = Sandbox.Create();
        FileJournalTests.CreateSettings(box.Root);
        var id = Guid.NewGuid();
        using var stop = new CancellationTokenSource();
        var end = cancel ? JournalStep.Failed : JournalStep.Finished;
        var zip = new ZipBytes();
        zip.Add("oak.txt", "leaf");
        var unpacking = new ExtractRig(zip, mark: ExtractRig.Mark);
        var packing = PackRig.Tree();
        var disk = pack ? packing.Disk : unpacking.Disk;
        var before = disk.Snapshot();
        var created = new List<string>();
        disk.Added = node => created.Add(node.Name);
        string summary;
        using (var journal = new OperationJournal(() => new FileJournal(box.Root, id), null))
        {
            var calls = new Faulty(disk, journal) { Busy = call => loseEnd && call == $"Journal {end}" };
            calls.Meanwhile = n =>
            {
                if (cancel && calls.Names[n - 1] == "Journal Intended") stop.Cancel();
            };
            var engine = new FileOperations(calls, calls);
            if (pack)
            {
                var plan = packing.Plan(engine, packing.Choose("a.txt"));
                var result = engine.RunPack(plan, null, stop.Token);
                Assert.Equal(cancel ? PackOutcome.Cancelled : PackOutcome.Complete, result.Outcome);
                Assert.Equal(cancel ? Reason.Cancelled : Reason.None, result.Reason);
                Assert.Equal(loseEnd, result.NotRecorded);
                Assert.Null(result.Left);
                Assert.Equal(cancel || loseEnd, ZipText.Warns(plan, result));
                summary = ZipText.Summary(plan, result, n => n.ToString());
                packing.Kept();
            }
            else
            {
                using var archive = unpacking.Open(engine).Archive!;
                var plan = engine.PrepareExtract(archive, ExtractRig.Contents(archive), null, ExtractRig.Out, default);
                var result = engine.RunExtract(plan, null, stop.Token);
                Assert.Equal(cancel ? ExtractOutcome.Cancelled : ExtractOutcome.Complete, result.Outcome);
                Assert.Equal(cancel ? Reason.Cancelled : Reason.None, result.Reason);
                Assert.Equal(loseEnd, result.NotRecorded);
                Assert.Null(result.Left);
                Assert.Equal(cancel || loseEnd, ZipText.Warns(result));
                summary = ZipText.Summary(plan, result, n => n.ToString());
                unpacking.Kept();
            }
            Assert.Equal(["Journal Intended", $"Journal {end}"], calls.Names.Where(n => n.StartsWith("Journal ")));
            if (cancel) Assert.DoesNotContain(calls.Names, n => n is "CreateFile" or "CreateFolder" or "Rename" or "Delete");
        }
        Assert.Equal(0, disk.OpenHandles);
        Assert.Equal(loseEnd, summary.Contains("操作紀錄寫入失敗", StringComparison.Ordinal));
        var page = Assert.Single(JournalBrowser.ReadPages(box.Root, id));
        Assert.Equal(JournalProblem.None, page.Problem);
        var first = page.Records[0];
        Assert.Equal(JournalStep.Intended, first.Step);
        Assert.NotEqual(Guid.Empty, first.Attempt);
        Assert.Matches(@"^~ff-[0-9a-f]{32}\.tmp$", first.TempName);
        if (cancel)
        {
            Assert.Empty(created);
            Assert.Equal(before, disk.Snapshot());
        }
        else Assert.Equal(first.TempName, created[0]);
        if (loseEnd)
        {
            Assert.Single(page.Records);
            Assert.Equal(first, Assert.Single(page.Unfinished));
            Assert.Contains("待查", JournalText.Result(first, pending: true));
        }
        else
        {
            Assert.Empty(page.Unfinished);
            Assert.Equal(2, page.Records.Count);
            var last = page.Records[1];
            Assert.Equal((first.Operation, first.Attempt, first.TempName, end),
                (last.Operation, last.Attempt, last.TempName, last.Step));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ZipIntentStaysPendingWhenCancellationAfterCreationCannotBeRecorded(bool pack, bool addedStream)
    {
        using var box = Sandbox.Create();
        FileJournalTests.CreateSettings(box.Root);
        var id = Guid.NewGuid();
        using var stop = new CancellationTokenSource();
        var zip = new ZipBytes();
        zip.Add("oak.txt", "leaf");
        var unpacking = new ExtractRig(zip, mark: ExtractRig.Mark);
        var packing = PackRig.Tree();
        var disk = pack ? packing.Disk : unpacking.Disk;
        var expected = disk.Snapshot();
        var created = new List<(string Path, bool Folder, string State)>();
        disk.Added = node =>
        {
            if (addedStream) node.Streams.Add(":note:$DATA", "other"u8.ToArray());
            created.Add((node.Path, node.IsFolder, disk.Snapshot()[node.Path]));
            stop.Cancel();
        };
        string? left;
        string summary;
        using (var journal = new OperationJournal(() => new FileJournal(box.Root, id), null))
        {
            var calls = new Faulty(disk, journal)
            {
                Busy = call => call == "Journal Failed",
            };
            var engine = new FileOperations(calls, calls);
            if (pack)
            {
                var plan = packing.Plan(engine, packing.Choose("a.txt"));
                var result = engine.RunPack(plan, null, stop.Token);
                Assert.Equal((PackOutcome.Cancelled, Reason.Cancelled, true), (result.Outcome, result.Reason, result.NotRecorded));
                Assert.Null(result.Location);
                left = result.Left;
                summary = ZipText.Summary(plan, result, n => n.ToString());
            }
            else
            {
                using var archive = unpacking.Open(engine).Archive!;
                var plan = engine.PrepareExtract(archive, ExtractRig.Contents(archive), null, ExtractRig.Out, default);
                var result = engine.RunExtract(plan, null, stop.Token);
                Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled, true), (result.Outcome, result.Reason, result.NotRecorded));
                Assert.Null(result.Location);
                left = result.Left;
                summary = ZipText.Summary(plan, result, n => n.ToString());
            }
            Assert.Equal(["Journal Intended", pack ? "CreateFile" : "CreateFolder", "Journal Failed"],
                calls.Names.Where(n => n.StartsWith("Journal ") || n is "CreateFile" or "CreateFolder" or "Rename" or "Delete"));
        }
        Assert.Equal(0, disk.OpenHandles);
        var page = Assert.Single(JournalBrowser.ReadPages(box.Root, id));
        Assert.Equal(JournalProblem.None, page.Problem);
        var intent = Assert.Single(page.Records);
        Assert.Equal(JournalStep.Intended, intent.Step);
        Assert.NotEqual(Guid.Empty, intent.Attempt);
        Assert.Equal(intent, Assert.Single(page.Unfinished));
        Assert.Matches(@"^~ff-[0-9a-f]{32}\.tmp$", intent.TempName);
        var path = (pack ? PackRig.Out : ExtractRig.Out) + "\\" + intent.TempName;
        var temp = Assert.Single(created);
        Assert.Equal((path, !pack), (temp.Path, temp.Folder));
        Assert.Equal(path, left);
        Assert.Contains("操作紀錄寫入失敗", summary);
        Assert.Contains(path, summary);
        expected.Add(path, temp.State);
        Assert.Equal(expected, disk.Snapshot());
        if (addedStream) Assert.Equal("other"u8.ToArray(), disk.Find(path)!.Streams[":note:$DATA"]);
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

using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class CurrentSourceTests
{
    [Theory]
    [InlineData(OperationKind.Copy, false)]
    [InlineData(OperationKind.Move, false)]
    [InlineData(OperationKind.Rename, false)]
    [InlineData(OperationKind.Copy, true)]
    [InlineData(OperationKind.Move, true)]
    [InlineData(OperationKind.Rename, true)]
    public void AReplacementWithTheSameSizeAndWriteTimeCannotTakeTheListedPlace(OperationKind kind, bool beforePlanning)
    {
        const string from = @"C:\forest", to = @"C:\grove";
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "forest");
        disk.AddFolder(@"C:\", "grove");
        var original = disk.AddFile(from, "ash.txt", "first");
        var items = disk.Choose(from, "ash.txt");
        var request = new OperationRequest(kind, items, kind == OperationKind.Rename ? null : to,
            kind == OperationKind.Rename ? "sprout.txt" : null);
        var journal = new MemoryJournal();
        var engine = new FileOperations(disk, journal);
        var plan = beforePlanning ? null : engine.PrepareInteractive(request, default);
        if (beforePlanning)
        {
            FakeFiles.Remove(original);
            var replacement = disk.AddFile(from, "ash.txt", "later");
            replacement.Modified = original.Modified;
            Assert.NotEqual(original.Created, replacement.Created);
            plan = engine.PrepareInteractive(request, default);
            Assert.Equal(Reason.SourceChanged, Assert.Single(plan.Items).Refused);
        }
        else original.Created++;
        var before = disk.Snapshot();
        Assert.NotNull(plan);
        var result = engine.Execute(plan, Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(),
            Confirmed.KeepsOldPermissions), null, default);
        var item = Assert.Single(result.Items);
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (item.Outcome, item.Reason));
        Assert.Empty(journal.Records);
        Assert.Equal(before, disk.Snapshot());
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheMismatchedItemLosesItsQuestionAndItsPermissionWarning(bool invalidTime)
    {
        const string from = @"C:\forest", to = @"C:\grove";
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "forest");
        disk.AddFolder(@"C:\", "grove").Access = FakeFiles.Everyone(3, 1);
        var changed = disk.AddFile(from, "ash.txt", "first");
        var other = disk.AddFile(from, "fir.txt", "second");
        var occupied = disk.AddFile(to, "ash.txt", "third");
        var request = new OperationRequest(OperationKind.Move, disk.Choose(from, "ash.txt", "fir.txt"), to, null);
        var journal = new MemoryJournal();
        var engine = new FileOperations(disk, journal);
        changed.Created = invalidTime ? 0 : changed.Created + 1;
        var probe = engine.Prepare(request, default);
        Assert.Equal(changed.Created, probe.Items[0].Source.Created);
        Assert.Equal(2, probe.Warnings.Count);
        var plan = engine.PrepareInteractive(request, default);
        var reason = invalidTime ? Reason.NoValidTime : Reason.SourceChanged;
        Assert.Equal(reason, plan.Items[0].Refused);
        Assert.Null(plan.Items[0].Conflict);
        Assert.Equal(Reason.None, plan.Items[1].Refused);
        Assert.Equal(1, plan.Files);
        Assert.Equal(other.Data.Length, plan.Bytes);
        Assert.Equal(new Warning(WarningKind.KeepsOldPermissions, 1), Assert.Single(plan.Warnings));
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), Confirmed.KeepsOldPermissions);
        var result = engine.Execute(plan, answers, null, default);
        Assert.Equal(reason, result.Items[0].Reason);
        Assert.Equal(Outcome.Done, result.Items[1].Outcome);
        Assert.Same(other, disk.Find(to + @"\fir.txt"));
        Assert.Same(occupied, disk.Find(to + @"\ash.txt"));
        Assert.Same(changed, disk.Find(from + @"\ash.txt"));
        Assert.All(journal.Records, entry => Assert.Equal(1, entry.Number));
    }
}

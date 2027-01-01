using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>Where numbers are missing, equal numbers say nothing: the name, size and times decide.</summary>
public sealed class UnknownIdentityTests
{
    private static readonly Answers Nothing = new(new Dictionary<int, ConflictChoice>());

    /// <summary>A drive U: with no file numbers, or one without a volume number.</summary>
    private static FakeFiles Disk(bool volumeZero)
    {
        var disk = new FakeFiles();
        var drive = disk.AddVolume(@"U:\", volumeZero ? 0ul : 5);
        drive.Volume.GivesIds = volumeZero;
        disk.AddFolder(@"U:\", "from");
        disk.AddFolder(@"U:\", "to");
        disk.AddFile(@"U:\from", "a.txt", "mine");
        disk.AddFolder(@"U:\from", "dir");
        return disk;
    }

    private static OperationRequest Request(FakeFiles disk, OperationKind kind, string name) =>
        new(kind, disk.Choose(@"U:\from", name), @"U:\to", kind == OperationKind.Rename ? "b" : null);

    private static ItemResult Run(FakeFiles disk, OperationRequest request, Action<FakeFiles> meanwhile)
    {
        var operations = new FileOperations(disk, new MemoryJournal());
        var plan = operations.Prepare(request, default);
        Assert.Equal(Reason.None, plan.Items[0].Refused);
        meanwhile(disk);
        var confirmed = Nothing with { Confirmed = Confirmed.KeepsOldPermissions };
        return operations.Execute(plan, confirmed, null, default).Items[0];
    }

    [Theory]
    [InlineData(false, OperationKind.Rename, "a.txt")]
    [InlineData(true, OperationKind.Rename, "a.txt")]
    [InlineData(false, OperationKind.Move, "dir")]
    [InlineData(true, OperationKind.Copy, "a.txt")]
    public void WorkIsDoneWithoutOfferingUndo(bool volumeZero, OperationKind kind, string name)
    {
        var disk = Disk(volumeZero);
        var request = Request(disk, kind, name);
        var expected = disk.Snapshot();
        var source = @"U:\from\" + name;
        var target = kind == OperationKind.Rename ? @"U:\from\b" : @"U:\to\" + name;
        expected.Add(target, expected[source]);
        if (kind != OperationKind.Copy) expected.Remove(source);
        var item = Run(disk, request, _ => { });
        Assert.Equal((Outcome.Done, (UndoRecord?)null), (item.Outcome, item.Undo));
        // One item under its new name, or a second one for a copy, and nothing else anywhere.
        Assert.Equal(expected, disk.Snapshot());
    }

    [Theory]
    [InlineData(false, "a.txt")]
    [InlineData(true, "a.txt")]
    [InlineData(false, "dir")]
    [InlineData(true, "dir")]
    public void ALaterTimeAloneShowsThatItIsNotWhatWasSeen(bool volumeZero, string name)
    {
        var disk = Disk(volumeZero);
        var before = disk.Snapshot();
        var item = Run(disk, Request(disk, OperationKind.Rename, name), d => d.Find(@"U:\from\" + name)!.Changed = d.Now());
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (item.Outcome, item.Reason));
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void AFolderReplacedSinceTheListingIsNotTheFolderThatWasSeen()
    {
        var disk = Disk(volumeZero: false);
        var request = Request(disk, OperationKind.Move, "dir");
        FakeFiles.Remove(disk.Find(@"U:\from\dir")!);
        disk.AddFolder(@"U:\from", "dir");
        var before = disk.Snapshot();
        var operations = new FileOperations(disk, new MemoryJournal());
        var plan = operations.Prepare(request, default);
        Assert.Equal(Reason.SourceChanged, plan.Items[0].Refused);
        Assert.Equal(Outcome.Refused, operations.Execute(plan, Nothing, null, default).Items[0].Outcome);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFolderThatLeadsElsewhereIsRefused(bool volumeZero)
    {
        var disk = Disk(volumeZero);
        var elsewhere = disk.AddFolder(@"U:\", "elsewhere");
        SortedDictionary<string, string>? changed = null;
        var item = Run(disk, Request(disk, OperationKind.Copy, "a.txt"), d =>
        {
            d.MakeJunction(d.Find(@"U:\to")!, elsewhere);
            changed = d.Snapshot();
        });
        Assert.Equal((Outcome.Refused, Reason.TargetChanged), (item.Outcome, item.Reason));
        Assert.Empty(elsewhere.Children);
        Assert.Equal(changed!, disk.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOpenFileWhoseNameWentToAnotherDuringTheCopyIsNotTakenForCopied(bool volumeZero)
    {
        var disk = Disk(volumeZero);
        var file = disk.Find(@"U:\from\a.txt")!;
        using var writer = new FakeFiles.Handle(file, FakeFiles.Right.Write, FakeFiles.Right.All);
        SortedDictionary<string, string>? changed = null;
        var item = Run(disk, Request(disk, OperationKind.Copy, "a.txt"), d => d.WhileCopying = () =>
        {
            // What is there once the other program is done, without the copy that is being made.
            file.Name = "moved away";
            d.AddFile(@"U:\from", "a.txt", "othr").Modified = file.Modified;
            changed = d.Snapshot();
            foreach (var path in changed.Keys.Where(p => p.StartsWith(@"U:\to\", StringComparison.Ordinal)).ToList())
                changed.Remove(path);
        });
        Assert.Equal((Outcome.Failed, Reason.SourceChanged), (item.Outcome, item.Reason));
        var kept = Assert.Single(disk.Find(@"U:\to")!.Children);
        Assert.StartsWith("~ff-", item.TempLeft);
        Assert.Equal(item.TempLeft, kept.Name);
        Assert.Equal("mine", disk.Text(kept));
        Assert.Empty(kept.Streams);
        var after = disk.Snapshot();
        Assert.True(after.Remove(kept.Path));
        Assert.Equal(changed!, after);
        Assert.Equal(1, disk.OpenHandles); // The other writer.
    }

    [Fact]
    public void AVolumeWithoutANumberIsToldApartByWhereItsPathStarts()
    {
        var disk = Disk(volumeZero: true);
        disk.AddFolder(@"C:\", "other");
        var request = Request(disk, OperationKind.Move, "a.txt") with { TargetFolder = @"C:\other" };
        var plan = new FileOperations(disk, new MemoryJournal()).Prepare(request, default);
        Assert.Equal(Reason.OtherVolume, Assert.Single(plan.Items).Refused);
    }

    [Fact]
    public void TwoUnnumberedVolumesUnderOneDriveAreToldApartAtTheRename()
    {
        var disk = Disk(volumeZero: true);
        // The same drive letter hides a second volume mounted on the destination folder.
        disk.Find(@"U:\to")!.Body.Volume = new FakeFiles.Volume(@"U:\", 0);
        disk.AddFile(@"U:\to", "other", "leave alone");
        var before = disk.Snapshot();
        var result = Run(disk, Request(disk, OperationKind.Move, "a.txt"), _ => { });
        Assert.Equal((Outcome.Failed, Reason.OtherVolume), (result.Outcome, result.Reason));
        Assert.Null(result.Undo);
        Assert.Equal(before, disk.Snapshot());
        Assert.Equal(0, disk.OpenHandles);
    }
}

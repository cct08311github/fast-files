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
        var item = Run(disk, Request(disk, kind, name), _ => { });
        Assert.Equal((Outcome.Done, (UndoRecord?)null), (item.Outcome, item.Undo));
    }

    [Theory]
    [InlineData(false, "a.txt")]
    [InlineData(true, "a.txt")]
    [InlineData(false, "dir")]
    [InlineData(true, "dir")]
    public void ALaterTimeAloneShowsThatItIsNotWhatWasSeen(bool volumeZero, string name)
    {
        var disk = Disk(volumeZero);
        var item = Run(disk, Request(disk, OperationKind.Rename, name), d => d.Find(@"U:\from\" + name)!.Changed = d.Now());
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (item.Outcome, item.Reason));
    }

    [Fact]
    public void AFolderReplacedSinceTheListingIsNotTheFolderThatWasSeen()
    {
        var disk = Disk(volumeZero: false);
        var request = Request(disk, OperationKind.Move, "dir");
        FakeFiles.Remove(disk.Find(@"U:\from\dir")!);
        disk.AddFolder(@"U:\from", "dir");
        var plan = new FileOperations(disk, new MemoryJournal()).Prepare(request, default);
        Assert.Equal(Reason.SourceChanged, plan.Items[0].Refused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFolderThatLeadsElsewhereIsRefused(bool volumeZero)
    {
        var disk = Disk(volumeZero);
        var elsewhere = disk.AddFolder(@"U:\", "elsewhere");
        var source = disk.Find(@"U:\from\a.txt")!;
        var content = disk.Text(source);
        var item = Run(disk, Request(disk, OperationKind.Copy, "a.txt"), d => d.MakeJunction(d.Find(@"U:\to")!, elsewhere));
        Assert.Equal((Outcome.Refused, Reason.TargetChanged), (item.Outcome, item.Reason));
        Assert.Same(source, disk.Find(@"U:\from\a.txt"));
        Assert.Equal(content, disk.Text(source));
        Assert.Empty(elsewhere.Children);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOpenFileWhoseNameWentToAnotherDuringTheCopyIsNotTakenForCopied(bool volumeZero)
    {
        var disk = Disk(volumeZero);
        var file = disk.Find(@"U:\from\a.txt")!;
        using var writer = new FakeFiles.Handle(file, FakeFiles.Right.Write, FakeFiles.Right.All);
        var item = Run(disk, Request(disk, OperationKind.Copy, "a.txt"), d => d.WhileCopying = () =>
        {
            file.Name = "moved away";
            d.AddFile(@"U:\from", "a.txt", "othr").Modified = file.Modified;
        });
        Assert.Equal((Outcome.Failed, Reason.SourceChanged), (item.Outcome, item.Reason));
        Assert.Empty(disk.Find(@"U:\to")!.Children);
    }

    [Fact]
    public void AVolumeWithoutANumberDoesNotProveTwoVolumes()
    {
        var disk = Disk(volumeZero: true);
        disk.AddFolder(@"C:\", "other");
        var request = Request(disk, OperationKind.Move, "a.txt") with { TargetFolder = @"C:\other" };
        // Windows is left to say it, which it does at the rename.
        var item = Run(disk, request, _ => { });
        Assert.Equal((Outcome.Failed, Reason.OtherVolume), (item.Outcome, item.Reason));
    }
}

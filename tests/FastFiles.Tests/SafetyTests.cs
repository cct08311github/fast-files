using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>What must hold for every kind of operation, and for items that are not plain files.</summary>
public sealed class SafetyTests
{
    private const string From = @"C:\from", To = @"C:\to";
    private static readonly Answers Nothing = new(new Dictionary<int, ConflictChoice>());

    private static FakeFiles Disk()
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "from");
        disk.AddFolder(@"C:\", "to");
        disk.AddFolder(@"C:\", "elsewhere");
        disk.AddFile(From, "a.txt", "mine");
        return disk;
    }

    private static OperationRequest Request(FakeFiles disk, OperationKind kind, params string[] names) =>
        new(kind, kind == OperationKind.CreateFolder ? null : disk.Choose(From, names),
            kind == OperationKind.Rename ? null : To,
            kind == OperationKind.Rename ? "renamed" : kind == OperationKind.CreateFolder ? "new" : null);

    private static OperationResult Do(FileOperations operations, OperationRequest request) =>
        operations.Execute(operations.Prepare(request, default), Nothing, null, default);

    private static FileOperations Over(FakeFiles disk) => new(disk, new MemoryJournal());

    // Only an empty folder can be turned into a junction, so the one that changes is the empty one that gets something:
    // the target of a new folder, a move or a copy, and the old folder when a move is taken back.
    [Theory]
    [InlineData(OperationKind.CreateFolder, false)]
    [InlineData(OperationKind.Move, false)]
    [InlineData(OperationKind.Copy, false)]
    [InlineData(OperationKind.Move, true)]
    public void AHeldFolderThatBecomesAJunctionAtAnyCallGetsNothing(OperationKind kind, bool back)
    {
        var made = 0;
        for (var at = 1; ; at++)
        {
            var disk = Disk();
            var faulty = new Faulty(disk, new MemoryJournal());
            var operations = new FileOperations(faulty, faulty);
            var plan = operations.Prepare(Request(disk, kind, "a.txt"), default);
            var undo = back ? operations.Execute(plan, Nothing, null, default).Items[0].Undo! : null;
            var target = disk.Find(back ? From : To)!;
            var (start, moment, changed, turned) = (faulty.Calls, faulty.Calls + at, false, false);
            faulty.Meanwhile = call =>
            {
                // From when both folders are held.
                if (call == moment && call > start + 2 && target.Children.Count == 0 && !changed)
                {
                    disk.MakeJunction(target, disk.Find(@"C:\elsewhere")!);
                    turned = true;
                }
                changed |= faulty.Names[call - 1] is "CreateFolder" or "Rename" or "Copy";
            };
            var item = (back ? operations.Undo(undo!, default) : operations.Execute(plan, Nothing, null, default)).Items[0];
            Assert.Empty(disk.Find(@"C:\elsewhere")!.Children);
            if (turned)
            {
                made++;
                Assert.NotEqual(Outcome.Done, item.Outcome);
            }
            if (moment >= faulty.Calls) break;
        }
        Assert.True(made > 0);
    }

    private static void Link(FakeFiles.Node node, uint tag)
    {
        node.Tag = tag;
        node.Attributes |= FileAttributes.ReparsePoint;
    }

    [Theory]
    [InlineData(OperationKind.Rename, true)]
    [InlineData(OperationKind.Move, true)]
    [InlineData(OperationKind.Rename, false)]
    [InlineData(OperationKind.Move, false)]
    public void AJunctionOrALinkIsItselfRenamedMovedAndTakenBack(OperationKind kind, bool junction)
    {
        var disk = Disk();
        disk.AddFile(@"C:\elsewhere", "kept.txt");
        if (junction) disk.MakeJunction(disk.AddFolder(From, "link"), disk.Find(@"C:\elsewhere")!);
        else Link(disk.AddFile(From, "link", ""), 0xA000_000C);
        var before = disk.Snapshot();
        var operations = Over(disk);
        var item = Do(operations, Request(disk, kind, "link")).Items[0];
        Assert.Equal(Outcome.Done, item.Outcome);
        Assert.NotEqual(0u, disk.Find(kind == OperationKind.Move ? To + @"\link" : From + @"\renamed")!.Tag);
        Assert.NotNull(disk.Find(@"C:\elsewhere\kept.txt"));
        Assert.Equal(Outcome.Done, operations.Undo(item.Undo!, default).Items[0].Outcome);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(OperationKind.Rename)]
    [InlineData(OperationKind.Move)]
    [InlineData(OperationKind.Copy)]
    public void ANameWithATwinOfAnotherCaseIsRefused(OperationKind kind)
    {
        var disk = Disk();
        disk.AddFile(From, "A.TXT", "another");
        var before = disk.Snapshot();
        Assert.Equal(Reason.CaseTwin, Do(Over(disk), Request(disk, kind, "a.txt")).Items[0].Reason);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(OperationKind.Rename)]
    [InlineData(OperationKind.Move)]
    [InlineData(OperationKind.Copy)]
    public void AReparsePointOfAnUnknownKindIsRefused(OperationKind kind)
    {
        var disk = Disk();
        Link(disk.Find(From + @"\a.txt")!, 0x8000_0099);
        var before = disk.Snapshot();
        Assert.Equal(Reason.UnsupportedLink, Do(Over(disk), Request(disk, kind, "a.txt")).Items[0].Reason);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(OperationKind.Move)]
    [InlineData(OperationKind.Copy)]
    public void AfterALostConnectionNothingMoreOfTheBatchIsStarted(OperationKind kind)
    {
        OperationResult Run(FakeFiles disk, Faulty faulty) =>
            Do(new FileOperations(faulty, faulty), Request(disk, kind, "a.txt", "b.txt"));
        var first = Disk();
        first.AddFile(From, "b.txt", "second");
        var counting = new Faulty(first, new MemoryJournal());
        Run(first, counting);
        var rename = counting.Names.IndexOf("Rename") + 1;
        var disk = Disk();
        disk.AddFile(From, "b.txt", "second");
        var faulty = new Faulty(disk, new MemoryJournal(), rename, Fault.Lost);
        var items = Run(disk, faulty).Items;
        Assert.Equal((Outcome.Unknown, Reason.ConnectionLost), (items[0].Outcome, items[0].Reason));
        Assert.Equal((Outcome.Failed, Reason.ConnectionLost), (items[1].Outcome, items[1].Reason));
        Assert.Single(faulty.Names, n => n == "Rename");
        Assert.NotNull(disk.Find(From + @"\b.txt"));
        Assert.Null(disk.Find(To + @"\b.txt"));
    }

    [Theory]
    [InlineData(OperationKind.Rename)]
    [InlineData(OperationKind.Copy)]
    public void ATargetThatAppearsAtTheMomentOfTheRenameStays(OperationKind kind)
    {
        var disk = Disk();
        var faulty = new Faulty(disk, new MemoryJournal());
        var folder = kind == OperationKind.Rename ? From : To;
        var name = kind == OperationKind.Rename ? "renamed" : "a.txt";
        faulty.Meanwhile = call =>
        {
            if (faulty.Names[call - 1] == "Rename") disk.AddFile(folder, name, "theirs");
        };
        var item = Do(new FileOperations(faulty, faulty), Request(disk, kind, "a.txt")).Items[0];
        Assert.Equal((Outcome.Failed, Reason.NameTaken), (item.Outcome, item.Reason));
        Assert.Equal("theirs", disk.Text(disk.Find(folder + @"\" + name)!));
        Assert.Equal("mine", disk.Text(disk.Find(From + @"\a.txt")!));
    }

    [Fact]
    public void AFileWithTwoNamesIsCopiedWithAWarningAndTheOtherNameIsNotRenamedOnto()
    {
        var disk = Disk();
        var other = disk.HardLink(From, "other name", disk.Find(From + @"\a.txt")!);
        Assert.Equal(2u, other.Links);
        var operations = Over(disk);
        var plan = operations.Prepare(Request(disk, OperationKind.Copy, "a.txt"), default);
        Assert.Equal(new Warning(WarningKind.HardLinked, 0), Assert.Single(plan.Warnings));
        Assert.Equal(Outcome.Done, operations.Execute(plan, Nothing, null, default).Items[0].Outcome);
        var onto = new OperationRequest(OperationKind.Rename, disk.Choose(From, "a.txt"), null, "other name");
        Assert.Equal(Reason.SameFile, Do(operations, onto).Items[0].Reason);
        Assert.NotNull(disk.Find(From + @"\a.txt"));
    }

    // What the tests above rest on: the fake asks of a handle what Windows asks.
    [Fact]
    public void TheFakeRefusesWhatAHandleWasNotOpenedFor()
    {
        var disk = Disk();
        disk.HoldFolder(From, out var folder);
        using var held = folder!;
        disk.Open(held, "a.txt", Use.Look, out var looked);
        using (looked)
        {
            Assert.False(disk.Rename(looked!, null, "x").Ok);
            Assert.False(disk.Delete(looked!).Ok);
            Assert.False(disk.SetBasic(looked!, FileAttributes.Hidden, 0).Ok);
            Assert.False(disk.Flush(looked!).Ok);
        }
        disk.Find(From + @"\a.txt")!.Attributes = FileAttributes.ReadOnly;
        Assert.Equal(FsKind.AccessDenied, disk.Open(held, "a.txt", Use.Finish, out _).Kind);
    }
}

using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class MoveOperationTests
{
    private const string From = @"C:\from", To = @"C:\to";

    private static FakeFiles Disk()
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "from");
        disk.AddFolder(@"C:\", "to");
        disk.AddFile(From, "a.txt", "mine");
        disk.AddFolder(From, "dir");
        disk.AddFile(From + @"\dir", "inside.txt", "inside");
        disk.AddFile(To, "other.txt", "other");
        return disk;
    }

    private static readonly Answers Nothing = new(new Dictionary<int, ConflictChoice>());

    private static FileOperations Over(FakeFiles disk) => new(disk, new MemoryJournal());

    private static OperationRequest Moving(FakeFiles disk, string to, params string[] names) =>
        new(OperationKind.Move, disk.Choose(From, names), to, null);

    private static OperationResult Do(FileOperations operations, OperationRequest request, Answers? answers = null) =>
        operations.Execute(operations.Prepare(request, default), answers ?? Nothing, null, default);

    [Theory]
    [InlineData("a.txt")]
    [InlineData("dir")]
    public void MovedAndTakenBack(string name)
    {
        var disk = Disk();
        var before = disk.Snapshot();
        var operations = Over(disk);
        var item = Assert.Single(Do(operations, Moving(disk, To, name)).Items);
        Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
        Assert.NotNull(disk.Find(To + @"\" + name));
        Assert.Null(disk.Find(From + @"\" + name));
        Assert.Equal(Outcome.Done, operations.Undo(item.Undo!, default).Items[0].Outcome);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(From + @"\dir", "dir")]
    [InlineData(From + @"\dir\deeper", "dir")]
    public void AFolderIsNotMovedIntoItself(string to, string name)
    {
        var disk = Disk();
        disk.AddFolder(From + @"\dir", "deeper");
        var before = disk.Snapshot();
        Assert.Equal(Reason.IntoItself, Do(Over(disk), Moving(disk, to, name)).Items[0].Reason);
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void TheSameFolderAndAnotherVolumeAreRefused()
    {
        var disk = Disk();
        disk.AddVolume(@"D:\", 2);
        Assert.Equal(Reason.SameFile, Do(Over(disk), Moving(disk, From, "a.txt")).Items[0].Reason);
        Assert.Equal(Reason.OtherVolume, Do(Over(disk), Moving(disk, @"D:\", "a.txt")).Items[0].Reason);
        // A server can give one disk two numbers, so there Windows is asked; it refuses another volume itself.
        disk.Find(@"C:\")!.Volume.OnServer = true;
        disk.Find(@"D:\")!.Volume.OnServer = true;
        Assert.Equal(Reason.OtherVolume, Do(Over(disk), Moving(disk, @"D:\", "a.txt")).Items[0].Reason);
        Assert.NotNull(disk.Find(From + @"\a.txt"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTargetIsHeldByAnAnchorWhileSomethingMovesIntoIt(bool back)
    {
        var disk = Disk();
        var faulty = new Faulty(disk, new MemoryJournal());
        var operations = new FileOperations(faulty, faulty);
        var target = disk.Find(back ? From : To)!;
        var held = new List<bool>();
        faulty.Meanwhile = call =>
        {
            if (faulty.Names[call - 1] == "Rename")
                held.Add(target.Children.Any(c => c.Name.EndsWith(".hold", StringComparison.Ordinal)));
        };
        var item = Do(operations, Moving(disk, To, "a.txt")).Items[0];
        if (back)
        {
            held.Clear();
            operations.Undo(item.Undo!, default);
        }
        Assert.True(Assert.Single(held));
        Assert.DoesNotContain(target.Children, c => c.Name.EndsWith(".hold", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(OperationKind.Move)]
    [InlineData(OperationKind.Rename)]
    public void EveryWayOutAfterIntendedEndsOnTheJournal(OperationKind kind)
    {
        var disk = Disk();
        var journal = new MemoryJournal();
        var operations = new FileOperations(disk, new Changing(journal, disk.Find(From + @"\a.txt")!));
        var request = Moving(disk, To, "a.txt");
        if (kind == OperationKind.Rename) request = new(kind, request.Items, null, "b.txt");
        Assert.Equal(Reason.SourceChanged, Do(operations, request).Items[0].Reason);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], journal.Records.Select(r => r.Step));
    }

    /// <summary>The file changes while "intended" is written.</summary>
    private sealed class Changing(MemoryJournal journal, FakeFiles.Node file) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            journal.Write(record);
            if (record.Step == JournalStep.Intended) file.Modified++;
        }
    }

    [Theory]
    [InlineData(ConflictChoice.Unanswered, true, Outcome.Skipped, Reason.NoAnswer)]
    [InlineData(ConflictChoice.Skip, true, Outcome.Skipped, Reason.None)]
    [InlineData(ConflictChoice.Overwrite, true, Outcome.Refused, Reason.NotSupported)]
    [InlineData(ConflictChoice.Overwrite, false, Outcome.Refused, Reason.UnknownIdentity)]
    [InlineData(ConflictChoice.KeepBoth, false, Outcome.Refused, Reason.NotSupported)]
    public void NothingThatIsThereIsReplaced(ConflictChoice choice, bool ids, Outcome outcome, Reason reason)
    {
        var disk = Disk();
        disk.Find(@"C:\")!.Volume.GivesIds = ids;
        disk.AddFile(To, "a.txt", "theirs");
        var before = disk.Snapshot();
        var operations = Over(disk);
        var plan = operations.Prepare(Moving(disk, To, "a.txt"), default);
        Assert.False(plan.Items[0].Conflict!.MayOverwrite);
        var item = operations.Execute(plan, new(new Dictionary<int, ConflictChoice> { [0] = choice }), null, default).Items[0];
        Assert.Equal((outcome, reason), (item.Outcome, item.Reason));
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void RightsThatWouldBeKeptAreSaidAndMustBeConfirmed()
    {
        var disk = Disk();
        // The target lets everyone only read; the file came from a folder that lets everyone do everything.
        disk.Find(To)!.Access = FakeFiles.Everyone(AccessList.ObjectInherit | AccessList.ContainerInherit, 0x8000_0000);
        var operations = Over(disk);
        var plan = operations.Prepare(Moving(disk, To, "a.txt"), default);
        Assert.Equal(WarningKind.KeepsOldPermissions, Assert.Single(plan.Warnings).Kind);
        Assert.Equal(Reason.NotConfirmed, operations.Execute(plan, Nothing, null, default).Items[0].Reason);
        Assert.NotNull(disk.Find(From + @"\a.txt"));
        var confirmed = Nothing with { Confirmed = Confirmed.KeepsOldPermissions };
        Assert.Equal(Outcome.Done, operations.Execute(plan, confirmed, null, default).Items[0].Outcome);
    }

    [Fact]
    public void ARightThatCameToBeDueAfterTheQuestionStopsTheMove()
    {
        var disk = Disk();
        var operations = Over(disk);
        var plan = operations.Prepare(Moving(disk, To, "a.txt"), default);
        Assert.Empty(plan.Warnings);
        disk.Find(To)!.Access = null;
        Assert.Equal(Reason.NotConfirmed, operations.Execute(plan, Nothing, null, default).Items[0].Reason);
    }

    [Theory]
    [InlineData("S", 0x1F01FFu, 0x1F01FFu, false)] // the same
    [InlineData("S", 0x1F01FFu, 0x10000000u, false)] // "all" written the general way
    [InlineData("S", 0x1F01FFu, 0x80000000u, true)] // the new place would only let read
    [InlineData("T", 0x80000000u, 0x80000000u, true)] // somebody the new place does not name
    public void WhatIsKeptIsCompared(string who, uint has, uint would, bool more)
    {
        var item = new AccessList("O", [new Ace(false, 0, has, who)]);
        var folder = new AccessList("X", [new Ace(false, AccessList.ObjectInherit, would, "S")]);
        Assert.Equal(more, AccessList.MayKeepMore(item, folder, false, "O"));
    }

    [Fact]
    public void WhatIsInheritedDependsOnTheKindAndTheOwner()
    {
        var item = new AccessList("O", [new Ace(false, 0, 0x120089, "O")]);
        var creator = new AccessList("X", [new Ace(false, AccessList.ObjectInherit, 0x1F01FF, AccessList.CreatorOwner)]);
        Assert.False(AccessList.MayKeepMore(item, creator, false, "O"));
        Assert.True(AccessList.MayKeepMore(item, creator, true, "O")); // Passed to files only.
        var refusing = new AccessList("X", [.. creator.Aces, new Ace(true, AccessList.ObjectInherit, 0x2, "O")]);
        Assert.True(AccessList.MayKeepMore(item, refusing, false, "O")); // The refusal would be new.
        Assert.True(AccessList.MayKeepMore(null, creator, false, "O"));
        Assert.True(AccessList.MayKeepMore(item, null, false, "O"));
        Assert.True(AccessList.MayKeepMore(item, creator, false, null));
    }

    [Fact]
    public void WhatAFolderPassesOnIsComparedToo()
    {
        const byte both = AccessList.ObjectInherit | AccessList.ContainerInherit;
        var same = new Ace(false, both, 0x120089, "S");
        var target = new AccessList("O", [same]);
        // It only passes this on; on the folder itself the line does nothing.
        var item = new AccessList("O", [same, new Ace(false, both | AccessList.InheritOnly, 0x1F01FF, "T")]);
        Assert.True(AccessList.MayKeepMore(item, target, true, "O"));
        Assert.False(AccessList.MayKeepMore(new AccessList("O", [same]), target, true, "O"));
        // A line that the new place gives the folder but does not have it pass on.
        var once = new AccessList("O", [new Ace(false, both | AccessList.NoPropagate, 0x120089, "S")]);
        Assert.True(AccessList.MayKeepMore(new AccessList("O", [same]), once, true, "O"));
    }

    [Fact]
    public void AnotherOwnerIsSaidAndCreatorOwnerIsWhoeverMoves()
    {
        var item = new AccessList("A", [new Ace(false, 0, 0x1F01FF, "A")]);
        var creator = new AccessList("X", [new Ace(false, AccessList.ObjectInherit, 0x1F01FF, AccessList.CreatorOwner)]);
        // A new file there would be of the one who makes it, not of the owner of this one.
        Assert.True(AccessList.MayKeepMore(item, creator, false, "me"));
        Assert.True(AccessList.MayKeepMore(new AccessList("A", []), creator, false, "me"));
        Assert.False(AccessList.MayKeepMore(item, creator, false, "A"));
    }

    [Fact]
    public void AnAllowOfItsOwnBesideAnInheritedRefusalIsSaid()
    {
        const byte files = AccessList.ObjectInherit;
        var target = new AccessList("O", [new Ace(true, files, 0x2, "S"), new Ace(false, files, 0x3, "S")]);
        var inherited = new AccessList("O",
            [new Ace(true, AccessList.Inherited, 0x2, "S"), new Ace(false, AccessList.Inherited, 0x3, "S")]);
        Assert.False(AccessList.MayKeepMore(inherited, target, false, "O"));
        var own = new AccessList("O", [new Ace(false, 0, 0x3, "S"), new Ace(true, AccessList.Inherited, 0x2, "S")]);
        Assert.True(AccessList.MayKeepMore(own, target, false, "O"));
    }

    [Fact]
    public void TheTargetsListIsReadOnceForThePlan()
    {
        var disk = Disk();
        disk.AddFile(From, "b.txt", "two");
        var faulty = new Faulty(disk, new MemoryJournal());
        new FileOperations(faulty, faulty).Prepare(Moving(disk, To, "a.txt", "b.txt"), default);
        Assert.Equal(3, faulty.Names.Count(n => n == "ReadAccess"));
    }

    [Fact]
    public void AnAccessListIsReadAsWindowsStoresIt()
    {
        byte[] world = [1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0];
        byte[] acl = [2, 0, 28, 0, 1, 0, 0, 0, /* entry */ 0, 3, 20, 0, 0xFF, 0x01, 0x1F, 0, .. world];
        var read = AccessList.Read(world, acl)!;
        Assert.Equal(new Ace(false, 3, 0x1F01FF, Convert.ToHexString(world)), Assert.Single(read.Aces));
        acl[8] = 5; // A kind of entry that is not understood.
        Assert.Null(AccessList.Read(world, acl));
        Assert.Null(AccessList.Read(world, acl.AsSpan(0, 20)));
    }

    private static void WholeInOnePlace(Matrix.Run run, SortedDictionary<string, string> before, bool back)
    {
        var after = run.Disk.Snapshot();
        var (start, end) = back ? (To, From) : (From, To);
        var moved = after.ContainsKey(end + @"\dir");
        var (at, gone) = moved ? (end, start) : (start, end);
        Assert.Equal("inside", run.Disk.Text(run.Disk.Find(at + @"\dir\inside.txt")!));
        Assert.False(after.ContainsKey(gone + @"\dir"));
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before[To + @"\other.txt"], after[To + @"\other.txt"]);
        switch (run.Result?.Items[0].Outcome)
        {
            case Outcome.Done: Assert.True(moved); break;
            case Outcome.Refused or Outcome.Failed: Assert.False(moved); break;
        }
    }

    [Fact]
    public void AMoveBrokenAtAnyCallLeavesTheFolderWholeInOnePlace()
    {
        var before = Disk().Snapshot();
        Matrix.Every("move", Disk, (disk, operations) => Do(operations, Moving(disk, To, "dir")),
            run => WholeInOnePlace(run, before, back: false));
    }

    [Fact]
    public void AnUndoOfAMoveBrokenAtAnyCallLeavesTheFolderWholeInOnePlace()
    {
        UndoRecord? undo = null;
        FakeFiles Moved()
        {
            var disk = Disk();
            undo = Do(Over(disk), Moving(disk, To, "dir")).Items[0].Undo;
            return disk;
        }
        var before = Moved().Snapshot();
        Matrix.Every("undo move", Moved, (_, operations) => operations.Undo(undo!, default),
            run => WholeInOnePlace(run, before, back: true));
    }

    [Fact]
    public void WhatArrivesAtTheNameAtAnyMomentIsNeverReplaced()
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(counting, counting), Moving(first, To, "a.txt"));
        var happened = 0;
        for (var at = 1; at <= counting.Calls; at++)
        {
            var disk = Disk();
            var request = Moving(disk, To, "a.txt");
            var faulty = new Faulty(disk, new MemoryJournal());
            var moment = at;
            var arrived = false;
            faulty.Meanwhile = call =>
            {
                if (call != moment || disk.Find(To + @"\a.txt") is not null) return;
                disk.AddFile(To, "a.txt", "newer");
                arrived = true;
            };
            var item = Do(new FileOperations(faulty, faulty), request).Items[0];
            if (!arrived) continue;
            happened++;
            Assert.Equal("newer", disk.Text(disk.Find(To + @"\a.txt")!));
            if (item.Outcome != Outcome.Done) Assert.Equal("mine", disk.Text(disk.Find(From + @"\a.txt")!));
        }
        Assert.True(happened > 0);
    }
}

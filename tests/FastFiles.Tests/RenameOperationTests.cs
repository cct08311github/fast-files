using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class RenameOperationTests
{
    private const string Work = @"C:\work";
    private static readonly Answers Nothing = new(new Dictionary<int, ConflictChoice>());

    private static FakeFiles Disk()
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "work");
        disk.AddFile(Work, "a.txt", "mine");
        disk.AddFile(Work, "other.txt", "other");
        disk.AddFolder(Work, "dir");
        disk.AddFile(Work + @"\dir", "inside.txt", "inside");
        return disk;
    }

    private static FileOperations Over(FakeFiles disk) => new(disk, new MemoryJournal());

    private static OperationResult Do(FileOperations operations, OperationRequest request) =>
        operations.Execute(operations.Prepare(request, default), Nothing, null, default);

    private static OperationRequest Renaming(FakeFiles disk, string from, string to) =>
        new(OperationKind.Rename, disk.Choose(Work, from), null, to);

    private static OperationRequest Creating(string name) => new(OperationKind.CreateFolder, null, Work, name);

    private static Reason ReasonOf(OperationResult result) => Assert.Single(result.Items).Reason;

    [Theory]
    [InlineData("a.txt", "b.txt")]
    [InlineData("a.txt", "A.TXT")]
    [InlineData("a.txt", "中文 名稱.txt")]
    [InlineData("dir", "renamed")]
    public void RenamedAndTakenBack(string from, string to)
    {
        var disk = Disk();
        var before = disk.Snapshot();
        var operations = Over(disk);
        var item = Assert.Single(Do(operations, Renaming(disk, from, to)).Items);
        Assert.Equal(Outcome.Done, item.Outcome);
        Assert.NotNull(disk.Find(Work + @"\" + to));
        var back = Assert.Single(operations.Undo(item.Undo!, default).Items);
        Assert.Equal((Outcome.Done, Reason.None), (back.Outcome, back.Reason));
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(FileAttributes.ReadOnly)]
    [InlineData(FileAttributes.Normal)]
    public void TheMarkForBackupThatARenameSetsDoesNotStopItsUndo(FileAttributes attributes)
    {
        var disk = Disk();
        disk.Find(Work + @"\a.txt")!.Attributes = attributes;
        var operations = Over(disk);
        var undo = Assert.Single(Do(operations, Renaming(disk, "a.txt", "b.txt")).Items).Undo!;
        Assert.True(disk.Find(Work + @"\b.txt")!.Attributes.HasFlag(FileAttributes.Archive));
        Assert.Equal(Outcome.Done, operations.Undo(undo, default).Items[0].Outcome);
    }

    [Fact]
    public void ATakenNameIsRefusedAndNothingChanges()
    {
        var disk = Disk();
        var before = disk.Snapshot();
        var plan = Over(disk).Prepare(Renaming(disk, "a.txt", "other.txt"), default);
        Assert.Equal(Reason.NameTaken, plan.Items[0].Refused);
        Assert.Equal(Outcome.Refused, Over(disk).Execute(plan, Nothing, null, default).Items[0].Outcome);
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void AnotherNameOfTheSameFileIsNotRenamedOnto()
    {
        var disk = Disk();
        disk.HardLink(Work, "link.txt", disk.Find(Work + @"\a.txt")!);
        Assert.Equal(Reason.SameFile, ReasonOf(Do(Over(disk), Renaming(disk, "a.txt", "link.txt"))));
        Assert.NotNull(disk.Find(Work + @"\a.txt"));
    }

    [Theory]
    [InlineData("a.")]
    [InlineData("NUL")]
    [InlineData(@"dir\x")]
    public void ANameThatIsNotGivenIsRefused(string name)
    {
        var disk = Disk();
        Assert.Equal(Reason.InvalidName, ReasonOf(Do(Over(disk), Renaming(disk, "a.txt", name))));
        Assert.Equal(Reason.InvalidName, ReasonOf(Do(Over(disk), Creating(name))));
    }

    [Theory]
    [InlineData("content")]
    [InlineData("time")]
    [InlineData("replaced")]
    [InlineData("gone")]
    public void AFileThatIsNotAsListedIsNotRenamed(string change)
    {
        var disk = Disk();
        var request = Renaming(disk, "a.txt", "b.txt");
        var plan = Over(disk).Prepare(request, default);
        var file = disk.Find(Work + @"\a.txt")!;
        switch (change)
        {
            case "content": file.Data = [1]; break;
            case "time": file.Modified++; break;
            case "gone": FakeFiles.Remove(file); break;
            default:
                // Another file with the same size and time under the name.
                FakeFiles.Remove(file);
                disk.AddFile(Work, "a.txt", "mine").Modified = file.Modified;
                break;
        }
        var before = disk.Snapshot();
        Assert.Equal(Reason.SourceChanged, ReasonOf(Over(disk).Execute(plan, Nothing, null, default)));
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void AFileThatAProgramWritesToIsNotRenamed()
    {
        var disk = Disk();
        var request = Renaming(disk, "a.txt", "b.txt");
        using var writer = new FakeFiles.Handle(disk.Find(Work + @"\a.txt")!, FakeFiles.Right.Write, FakeFiles.Right.All);
        var item = Assert.Single(Do(Over(disk), request).Items);
        Assert.Equal((Outcome.Refused, Reason.InUse), (item.Outcome, item.Reason));
    }

    [Fact]
    public void ADeviceNameThatAServerRefusesIsSaidSoAndKept()
    {
        var disk = Disk();
        var volume = disk.Find(@"C:\")!.Volume;
        volume.OnServer = true;
        volume.Refused = ["NUL"];
        disk.AddFile(Work, "NUL");
        Assert.Equal(Reason.NameRefusedByServer, ReasonOf(Do(Over(disk), Renaming(disk, "NUL", "b.txt"))));
        // The same answer about an ordinary name stays what it is.
        volume.Refused = ["a.txt"];
        Assert.Equal(Reason.SystemError, ReasonOf(Do(Over(disk), Renaming(disk, "a.txt", "b.txt"))));
    }

    [Fact]
    public void ANewFolderIsMadeAndTakenBackOnlyWhileEmpty()
    {
        var disk = Disk();
        var operations = Over(disk);
        var undo = Assert.Single(Do(operations, Creating("新資料夾")).Items).Undo!;
        var folder = disk.Find(Work + @"\新資料夾")!;
        var (changed, modified) = (folder.Changed, folder.Modified);
        var file = disk.AddFile(Work + @"\新資料夾", "late.txt");
        // Should its times not tell, Windows still refuses a folder with something in it.
        (folder.Changed, folder.Modified) = (changed, modified);
        Assert.Equal(Reason.SourceChanged, ReasonOf(operations.Undo(undo, default)));
        FakeFiles.Remove(file);
        Assert.Equal(Outcome.Done, operations.Undo(undo, default).Items[0].Outcome);
        Assert.Null(disk.Find(Work + @"\新資料夾"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANewFolderThatSomethingHappenedToIsKept(bool madeAnew)
    {
        var disk = Disk();
        var operations = Over(disk);
        var undo = Assert.Single(Do(operations, Creating("new")).Items).Undo!;
        var folder = disk.Find(Work + @"\new")!;
        if (madeAnew) folder.Created++;
        else
        {
            var file = disk.AddFile(Work + @"\new", "late.txt");
            FakeFiles.Remove(file);
        }
        Assert.Equal(Reason.SourceChanged, ReasonOf(operations.Undo(undo, default)));
        Assert.NotNull(disk.Find(Work + @"\new"));
    }

    [Fact]
    public void AnotherFolderUnderTheNameIsSeenByWhenItWasMade()
    {
        var disk = Disk();
        var request = Renaming(disk, "dir", "renamed");
        FakeFiles.Remove(disk.Find(Work + @"\dir")!);
        disk.AddFolder(Work, "dir");
        Assert.Equal(Reason.SourceChanged, ReasonOf(Do(Over(disk), request)));
    }

    [Theory]
    [InlineData(OperationKind.Rename)]
    [InlineData(OperationKind.Move)]
    [InlineData(OperationKind.Copy)]
    public void AMissingSourceFolderIsAChangedSource(OperationKind kind)
    {
        var disk = Disk();
        disk.AddFolder(@"C:\", "to");
        var request = new OperationRequest(kind, disk.Choose(Work + @"\dir", "inside.txt"), @"C:\to",
            kind == OperationKind.Rename ? "x" : null);
        FakeFiles.Remove(disk.Find(Work + @"\dir")!);
        Assert.Equal(Reason.SourceChanged, ReasonOf(Do(Over(disk), request)));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("size")]
    [InlineData("time")]
    [InlineData("attributes")]
    [InlineData("name")]
    [InlineData("source folder")]
    [InlineData("target folder")]
    [InlineData("kind")]
    [InlineData("old name taken")]
    [InlineData("changed file")]
    [InlineData("unknown")]
    public void UndoRefusesWhenAnythingDoesNotFit(string what)
    {
        var disk = Disk();
        var operations = Over(disk);
        var undo = Assert.Single(Do(operations, Renaming(disk, "a.txt", "b.txt")).Items).Undo!;
        var result = undo.Result;
        var another = new FileIdentity(1, 9999);
        switch (what)
        {
            case "id": undo = undo with { Result = result with { Id = another } }; break;
            case "size": undo = undo with { Result = result with { Size = 1 } }; break;
            case "time": undo = undo with { Result = result with { Modified = 1 } }; break;
            case "attributes": undo = undo with { Result = result with { Attributes = FileAttributes.Hidden } }; break;
            case "name": undo = undo with { TargetName = "other.txt" }; break;
            case "source folder": undo = undo with { SourceFolder = undo.SourceFolder with { Id = another } }; break;
            case "target folder": undo = undo with { TargetFolder = undo.TargetFolder with { FinalPath = @"C:\" } }; break;
            case "kind": undo = undo with { Kind = OperationKind.Copy }; break;
            case "old name taken": disk.AddFile(Work, "a.txt", "newer"); break;
            case "changed file": disk.Find(Work + @"\b.txt")!.Data = [1]; break;
            default: undo = undo with { Result = result with { Id = default } }; break;
        }
        var before = disk.Snapshot();
        Assert.Equal(Outcome.Refused, operations.Undo(undo, default).Items[0].Outcome);
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void WithoutFileNumbersThereIsNoUndo()
    {
        var disk = Disk();
        disk.Find(@"C:\")!.Volume.GivesIds = false;
        var item = Assert.Single(Do(Over(disk), Renaming(disk, "a.txt", "b.txt")).Items);
        Assert.Equal(Outcome.Done, item.Outcome);
        Assert.Null(item.Undo);
    }

    [Theory]
    [InlineData(false, "b.txt", Outcome.Done)]
    [InlineData(true, "b.txt", Outcome.Done)]
    [InlineData(false, "A.TXT", Outcome.Unknown)] // Under either spelling the file is found.
    public void AServerThatAnswersWronglyAfterARenameIsNotBelieved(bool taken, string to, Outcome outcome)
    {
        var counting = Server(out var first);
        Do(new FileOperations(counting, counting), Renaming(first, "a.txt", to));
        var rename = counting.Names.IndexOf("Rename") + 1;
        var disk = Disk();
        disk.MakeServer();
        var faulty = new Faulty(disk, new MemoryJournal(), rename, taken ? Fault.TakenAfter : Fault.OtherAfter);
        var item = Assert.Single(Do(new FileOperations(faulty, faulty), Renaming(disk, "a.txt", to)).Items);
        Assert.Equal(outcome, item.Outcome);
        Assert.NotNull(disk.Find(Work + @"\" + to));

        static Faulty Server(out FakeFiles files)
        {
            files = Disk();
            files.MakeServer();
            return new Faulty(files, new MemoryJournal());
        }
    }

    // The rename itself is the only call that changes anything, so afterwards the file has one name or the other.
    private static void OneNameOrTheOther(Matrix.Run run, SortedDictionary<string, string> before, string from, string to)
    {
        var after = run.Disk.Snapshot();
        var renamed = after.ContainsKey(to);
        Assert.NotEqual(renamed, after.ContainsKey(from));
        var expected = new SortedDictionary<string, string>(before, StringComparer.Ordinal);
        if (renamed)
        {
            expected.Remove(from);
            expected[to] = before[from];
        }
        Assert.Equal(expected, after);
        switch (run.Result?.Items[0].Outcome)
        {
            case Outcome.Done: Assert.True(renamed); break;
            case Outcome.Refused or Outcome.Failed: Assert.False(renamed); break;
        }
        // Nothing was changed before the journal knew of it.
        if (renamed) Assert.Contains(run.Journal.Records, r => r.Step == JournalStep.Intended);
    }

    [Fact]
    public void ARenameBrokenAtAnyCallLeavesOneNameOrTheOther()
    {
        var before = Disk().Snapshot();
        Matrix.Every("rename", Disk, (disk, operations) => Do(operations, Renaming(disk, "a.txt", "b.txt")),
            run => OneNameOrTheOther(run, before, Work + @"\a.txt", Work + @"\b.txt"));
    }

    [Fact]
    public void AnUndoBrokenAtAnyCallLeavesOneNameOrTheOther()
    {
        UndoRecord? undo = null;
        FakeFiles Renamed()
        {
            var disk = Disk();
            undo = Do(Over(disk), Renaming(disk, "a.txt", "b.txt")).Items[0].Undo;
            return disk;
        }
        var before = Renamed().Snapshot();
        Matrix.Every("undo rename", Renamed, (_, operations) => operations.Undo(undo!, default),
            run => OneNameOrTheOther(run, before, Work + @"\b.txt", Work + @"\a.txt"));
    }

    [Fact]
    public void ANewFolderBrokenAtAnyCallChangesNothingElse()
    {
        var before = Disk().Snapshot();
        Matrix.Every("create folder", Disk, (_, operations) => Do(operations, Creating("new")), run =>
        {
            var after = run.Disk.Snapshot();
            var made = after.Remove(Work + @"\new");
            Assert.Equal(before, after);
            switch (run.Result?.Items[0].Outcome)
            {
                case Outcome.Done: Assert.True(made); break;
                case Outcome.Refused or Outcome.Failed: Assert.False(made); break;
            }
        });
    }

    [Fact]
    public void AFileReplacedAtAnyMomentIsNeverRenamed()
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(counting, counting), Renaming(first, "a.txt", "b.txt"));
        var happened = 0;
        for (var at = 1; at <= counting.Calls; at++)
        {
            var disk = Disk();
            var request = Renaming(disk, "a.txt", "b.txt");
            var replaced = false;
            var faulty = new Faulty(disk, new MemoryJournal());
            var moment = at;
            faulty.Meanwhile = call =>
            {
                if (call != moment || disk.Find(Work + @"\a.txt") is not { } file || !FakeFiles.Allows(file, FakeFiles.Right.Delete))
                    return;
                FakeFiles.Remove(file);
                disk.AddFile(Work, "a.txt", "newer content");
                replaced = true;
            };
            Do(new FileOperations(faulty, faulty), request);
            // The newcomer keeps its name, whenever it came.
            if (!replaced) continue;
            Assert.Equal("newer content", disk.Text(disk.Find(Work + @"\a.txt")!));
            happened++;
        }
        Assert.True(happened > 0);
    }

    [Fact]
    public void AFolderThatBecameAJunctionGetsNothing()
    {
        var disk = Disk();
        disk.AddFolder(@"C:\", "empty");
        var elsewhere = disk.AddFolder(@"C:\", "elsewhere");
        var operations = Over(disk);
        var plan = operations.Prepare(new(OperationKind.CreateFolder, null, @"C:\empty", "new"), default);
        disk.MakeJunction(disk.Find(@"C:\empty")!, elsewhere);
        Assert.Equal(Reason.TargetChanged, ReasonOf(operations.Execute(plan, Nothing, null, default)));
        Assert.Empty(elsewhere.Children);
    }

    [Fact]
    public void CancelledBeforeAnItemNothingHappens()
    {
        var disk = Disk();
        var operations = Over(disk);
        var plan = operations.Prepare(Renaming(disk, "a.txt", "b.txt"), default);
        var before = disk.Snapshot();
        Assert.Equal(Outcome.Cancelled, operations.Execute(plan, Nothing, null, new CancellationToken(true)).Items[0].Outcome);
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void ANewFolderThatMayBeElsewhereIsNeverRecordedAsDone()
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "to");
        disk.AddFolder(@"C:\", "elsewhere");
        var journal = new MemoryJournal();
        var faulty = new Faulty(disk, journal);
        var operations = new FileOperations(faulty, faulty);
        var plan = operations.Prepare(new(OperationKind.CreateFolder, null, @"C:\to", "new"), default);
        var made = false;
        faulty.Meanwhile = call =>
        {
            // The look after the new folder finds a junction, and removing it fails.
            if (made && faulty.Names[call - 1] == "Stamp") disk.MakeJunction(disk.Find(@"C:\to")!, disk.Find(@"C:\elsewhere")!);
            if (faulty.Names[call - 1] == "CreateFolder") made = true;
            if (faulty.Names[call - 1] == "Delete") disk.AddFile(@"C:\to\new", "inside");
        };
        var item = operations.Execute(plan, new(new Dictionary<int, ConflictChoice>()), null, default).Items[0];
        Assert.Equal(Outcome.Unknown, item.Outcome);
        Assert.Equal([JournalStep.Intended], journal.Records.Select(r => r.Step));
    }

    // The time of a folder may or may not have moved by the time of the undo, so both ways are forced here.
    [Theory]
    [InlineData(true, false)] // the time differs, the folder is empty
    [InlineData(true, true)] // both
    [InlineData(false, true)] // the time is as it was, the folder is not empty
    public void ANewFolderThatWasChangedIsRefusedForOneReasonHoweverThatIsSeen(bool timeMoved, bool hasAFile)
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "to");
        var journal = new MemoryJournal();
        var faulty = new Faulty(disk, journal);
        var operations = new FileOperations(faulty, faulty);
        var plan = operations.Prepare(new(OperationKind.CreateFolder, null, @"C:\to", "new"), default);
        var undo = operations.Execute(plan, new(new Dictionary<int, ConflictChoice>()), null, default).Items[0].Undo!;
        var made = disk.Find(@"C:\to\new")!;
        var (modified, changed) = (made.Modified, made.Changed);
        if (hasAFile) disk.AddFile(@"C:\to\new", "inside");
        (made.Modified, made.Changed) = timeMoved ? (modified + 1, changed + 1) : (modified, changed);
        var mark = faulty.Calls;
        var item = operations.Undo(undo, default).Items[0];
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (item.Outcome, item.Reason));
        // With the time as it was only Windows notices, when it is asked to delete.
        Assert.Equal(!timeMoved, faulty.Names.Skip(mark).Contains("Delete"));
        Assert.NotNull(disk.Find(@"C:\to\new"));
    }
}

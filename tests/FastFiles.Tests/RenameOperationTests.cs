using FastFiles.Core;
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
        var copy = undo with { };
        var folder = disk.Find(Work + @"\新資料夾")!;
        var (changed, modified) = (folder.Changed, folder.Modified);
        var file = disk.AddFile(Work + @"\新資料夾", "late.txt");
        // A listing of the same held folder must still detect its children when times do not.
        (folder.Changed, folder.Modified) = (changed, modified);
        Assert.Equal(Reason.SourceChanged, ReasonOf(operations.Undo(undo, default)));
        FakeFiles.Remove(file);
        // F34. The folder is empty again and the times still agree. The refusal is evidence that it was used.
        Assert.Equal(Reason.SourceChanged, ReasonOf(operations.Undo(undo, default)));
        Assert.Equal(Reason.SourceChanged, ReasonOf(Over(disk).Undo(copy, default)));
        Assert.Same(folder, disk.Find(Work + @"\新資料夾"));

        // A fresh creation under the same name can still be undone.
        FakeFiles.Remove(folder);
        undo = Assert.Single(Do(operations, Creating("新資料夾")).Items).Undo!;
        Assert.Equal(Outcome.Done, operations.Undo(undo, default).Items[0].Outcome);
        Assert.Null(disk.Find(Work + @"\新資料夾"));
    }

    [Theory]
    [InlineData("created")]
    [InlineData("modified")]
    [InlineData("changed")]
    public void AFolderKnownToHaveChangedStaysEvenIfItsTimesMatchAgain(string time)
    {
        var disk = Disk();
        var undo = Assert.Single(Do(Over(disk), Creating("new")).Items).Undo!;
        var folder = disk.Find(Work + @"\new")!;
        switch (time)
        {
            case "created": folder.Created++; break;
            case "modified": folder.Modified++; break;
            case "changed": folder.Changed++; break;
        }
        Assert.Equal(Reason.SourceChanged, ReasonOf(Over(disk).Undo(undo with { }, default)));
        (folder.Created, folder.Modified, folder.Changed) = (undo.Result.Created, undo.Result.Modified, undo.Result.Changed);
        Assert.Equal(Reason.SourceChanged, ReasonOf(Over(disk).Undo(undo, default)));
        Assert.Same(folder, disk.Find(Work + @"\new"));
    }

    [Theory]
    [InlineData("file", Reason.SourceChanged)]
    [InlineData("folder", Reason.SourceChanged)]
    [InlineData("parent", Reason.TargetChanged)]
    [InlineData("stream", Reason.SourceChanged)]
    [InlineData("empty stream", Reason.SourceChanged)]
    public void AFolderUsedWhileTheUndoIsBeingWrittenStays(string change, Reason reason)
    {
        var disk = Disk();
        var undo = Assert.Single(Do(Over(disk), Creating("new")).Items).Undo!;
        var folder = disk.Find(Work + @"\new")!;
        var journal = new MemoryJournal();
        var faulty = new Faulty(disk, journal);
        faulty.Meanwhile = n =>
        {
            if (faulty.Names[n - 1] != "Journal Intended") return;
            switch (change)
            {
                case "file": FakeFiles.Remove(disk.AddFile(folder.Path, "brief.txt")); break;
                case "folder": folder.Id++; break;
                case "parent": folder.Parent!.Id++; break;
                case "stream": folder.Streams[":note:$DATA"] = [1, 2]; break;
                case "empty stream": folder.Streams[":note:$DATA"] = []; break;
            }
        };
        var result = new FileOperations(faulty, faulty).Undo(undo, default);
        Assert.Equal(reason, ReasonOf(result));
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], journal.Records.Select(r => r.Step));
        Assert.Same(folder, disk.Find(Work + @"\new"));
        if (change.EndsWith("stream", StringComparison.Ordinal))
        {
            Assert.Equal(change == "stream" ? 2 : 0, folder.Streams[":note:$DATA"].Length);
            folder.Streams.Clear();
            Assert.Equal(Reason.SourceChanged, ReasonOf(Over(disk).Undo(undo, default)));
            Assert.Same(folder, disk.Find(Work + @"\new"));
        }
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void CancellationWhileWritingTheFolderUndoStopsBeforeDelete()
    {
        var disk = Disk();
        var undo = Assert.Single(Do(Over(disk), Creating("new")).Items).Undo!;
        var journal = new MemoryJournal();
        var faulty = new Faulty(disk, journal);
        using var stop = new CancellationTokenSource();
        faulty.Meanwhile = n =>
        {
            if (faulty.Names[n - 1] == "Journal Intended") stop.Cancel();
        };
        var result = new FileOperations(faulty, faulty).Undo(undo, stop.Token).Items[0];
        Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], journal.Records.Select(r => r.Step));
        Assert.NotNull(disk.Find(Work + @"\new"));
        Assert.Equal(Outcome.Done, Over(disk).Undo(undo, default).Items[0].Outcome);
    }

    [Fact]
    public void OnlyTheIssuedFolderUndoCanRemoveIt()
    {
        var disk = Disk();
        var operations = Over(disk);
        var undo = Assert.Single(Do(operations, Creating("new")).Items).Undo!;
        var other = Assert.Single(Do(operations, Creating("other")).Items).Undo!;
        var rebuilt = new UndoRecord(undo.Kind, undo.SourceFolder, undo.TargetFolder, undo.SourceName, undo.TargetName, undo.Result);
        Assert.Equal(Reason.SourceChanged, ReasonOf(operations.Undo(rebuilt, default)));
        Assert.Equal(Reason.SourceChanged, ReasonOf(operations.Undo(undo with
        {
            SourceName = other.SourceName, TargetName = other.TargetName, Result = other.Result
        }, default)));
        var elsewhere = undo.SourceFolder with { FinalPath = @"C:\elsewhere" };
        foreach (var changed in new[]
        {
            undo with { SourceName = "other" }, undo with { TargetName = "other" },
            undo with { SourceFolder = elsewhere }, undo with { TargetFolder = elsewhere },
            undo with { Kind = OperationKind.Rename }, undo with { Result = other.Result }
        }) Assert.Equal(Reason.SourceChanged, ReasonOf(operations.Undo(changed, default)));
        Assert.Equal(Outcome.Done, operations.Undo(undo, default).Items[0].Outcome);
        Assert.NotNull(disk.Find(Work + @"\other"));
    }

    [Fact]
    public void UnknownFolderTimesCannotAuthoriseRemoval()
    {
        foreach (var unknown in new[] { 0L, ItemStamp.Ticks(0) })
        foreach (var field in new[] { "created", "modified", "changed" })
        {
            var disk = Disk();
            var faulty = new Faulty(disk, new MemoryJournal());
            faulty.Meanwhile = n =>
            {
                if (faulty.Names[n - 1] != "Stamp" || disk.Find(Work + @"\new") is not { } folder) return;
                switch (field)
                {
                    case "created": folder.Created = unknown; break;
                    case "modified": folder.Modified = unknown; break;
                    case "changed": folder.Changed = unknown; break;
                }
            };
            var item = Assert.Single(Do(new FileOperations(faulty, faulty), Creating("new")).Items);
            Assert.Equal(Outcome.Done, item.Outcome);
            Assert.Null(item.Undo);
            Assert.NotNull(disk.Find(Work + @"\new"));
        }
    }

    [Fact]
    public void AFolderUndoCanBeRetriedAfterCancellationOrABusyHandle()
    {
        var disk = Disk();
        var operations = Over(disk);
        var undo = Assert.Single(Do(operations, Creating("new")).Items).Undo!;
        var folder = disk.Find(Work + @"\new")!;
        Assert.Equal(Outcome.Cancelled, operations.Undo(undo, new CancellationToken(true)).Items[0].Outcome);
        using (new FakeFiles.Handle(folder, FakeFiles.Right.Read, FakeFiles.Right.Read))
            Assert.Equal(Reason.InUse, ReasonOf(operations.Undo(undo, default)));
        Assert.Equal(Outcome.Done, operations.Undo(undo, default).Items[0].Outcome);
        Assert.Null(disk.Find(Work + @"\new"));
    }

    [Fact]
    public void OnlyOneFolderUndoCanStartAndACompletedOneCannotBeRepeated()
    {
        var disk = Disk();
        var undo = Assert.Single(Do(Over(disk), Creating("new")).Items).Undo!;
        var faulty = new Faulty(disk, new MemoryJournal());
        ItemResult? second = null;
        faulty.Meanwhile = n =>
        {
            if (n == 1) second = Over(disk).Undo(undo with { }, default).Items[0];
        };
        var result = new FileOperations(faulty, faulty).Undo(undo, default);
        Assert.Equal(Outcome.Done, result.Items[0].Outcome);
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (second!.Outcome, second.Reason));
        var after = faulty.Calls;
        var again = new FileOperations(faulty, faulty).Undo(undo, default).Items[0];
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (again.Outcome, again.Reason));
        Assert.Equal(after, faulty.Calls);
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
    [InlineData("changed")]
    [InlineData("created")]
    [InlineData("server")]
    [InlineData("attributes")]
    [InlineData("name")]
    [InlineData("original name")]
    [InlineData("original path")]
    [InlineData("source folder")]
    [InlineData("target folder")]
    [InlineData("kind")]
    [InlineData("move")]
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
            case "changed": undo = undo with { Result = result with { Changed = result.Changed + 1 } }; break;
            case "created": undo = undo with { Result = result with { Created = result.Created + 1 } }; break;
            case "server": undo = undo with { Result = result with { Id = result.Id with { OnServer = true } } }; break;
            case "attributes": undo = undo with { Result = result with { Attributes = FileAttributes.Hidden } }; break;
            case "name": undo = undo with { TargetName = "other.txt" }; break;
            case "original name": undo = undo with { SourceName = "unrelated.txt" }; break;
            case "original path": undo = undo with { SourceFolder = undo.SourceFolder with { FinalPath = @"C:\" } }; break;
            case "source folder": undo = undo with { SourceFolder = undo.SourceFolder with { Id = another } }; break;
            case "target folder": undo = undo with { TargetFolder = undo.TargetFolder with { FinalPath = @"C:\" } }; break;
            case "kind": undo = undo with { Kind = OperationKind.Copy }; break;
            case "move": undo = undo with { Kind = OperationKind.Move }; break;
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
    [InlineData(false, "b.txt", true, Outcome.Done)]
    [InlineData(true, "b.txt", true, Outcome.Done)]
    [InlineData(false, "A.TXT", true, Outcome.Unknown)] // Under either spelling the file is found.
    [InlineData(true, "A.TXT", true, Outcome.Unknown)]
    [InlineData(true, "b.txt", false, Outcome.Unknown)]
    public void AServerThatAnswersWronglyAfterARenameIsNotBelieved(bool taken, string to, bool ids, Outcome outcome)
    {
        var counting = Server(out var first);
        first.Find(@"C:\")!.Volume.GivesIds = ids;
        Do(new FileOperations(counting, counting), Renaming(first, "a.txt", to));
        var rename = counting.Names.IndexOf("Rename") + 1;
        var disk = Disk();
        disk.MakeServer();
        disk.Find(@"C:\")!.Volume.GivesIds = ids;
        var journal = new MemoryJournal();
        var faulty = new Faulty(disk, journal, rename, taken ? Fault.TakenAfter : Fault.OtherAfter);
        var item = Assert.Single(Do(new FileOperations(faulty, faulty), Renaming(disk, "a.txt", to)).Items);
        Assert.Equal(outcome, item.Outcome);
        Assert.Equal(to, disk.Find(Work + @"\" + to)!.Name);
        if (outcome == Outcome.Unknown)
        {
            Assert.Null(item.Undo);
            Assert.Equal(JournalStep.Intended, Assert.Single(journal.Records).Step);
        }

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
        FakeFiles Renamed(bool server)
        {
            var disk = Disk();
            if (server) disk.MakeServer();
            undo = Do(Over(disk), Renaming(disk, "a.txt", "b.txt")).Items[0].Undo;
            Assert.NotNull(undo);
            Assert.Equal(server, undo.Result.Id.OnServer);
            return disk;
        }
        var before = Renamed(false).Snapshot();
        Matrix.Every("undo rename", Renamed, (_, operations) => operations.Undo(undo!, default),
            run => OneNameOrTheOther(run, before, Work + @"\b.txt", Work + @"\a.txt"));
    }

    // Only the original item, with its identity and all its contents, may have moved to the recorded name.
    private static bool CheckRetention(Matrix.Run run, SortedDictionary<string, string> after, bool remains)
    {
        var intent = run.Journal.Records.SingleOrDefault(r =>
            r.RetainsFolder && r.Step is JournalStep.Intended or JournalStep.Retaining);
        var result = run.Result?.Items[0];
        if (intent is null)
        {
            Assert.Null(result?.Retention?.Location);
            return false;
        }
        Assert.Equal(Work, intent.SourceFolder.FinalPath);
        Assert.Equal(intent.SourceFolder, intent.TargetFolder);
        Assert.True(intent.SourceFolder.Id.IsKnown && intent.Source.Id.IsKnown && intent.SameVolume && !intent.DidReplace);
        Assert.Equal("new", intent.SourceName);
        Assert.True(SafeNames.IsNewName(intent.TargetName));
        Assert.StartsWith("FastFiles-保留-", intent.TargetName, StringComparison.Ordinal);
        var kept = Work + @"\" + intent.TargetName;
        var original = Work + @"\new";
        var found = after.Remove(kept, out var actual);
        Assert.NotEqual(remains, found);
        var path = found ? kept : original;
        var folder = run.Disk.Find(path);
        Assert.NotNull(folder);
        Assert.Equal(intent.Source.Id.File, (UInt128)folder.Id);
        Assert.Equal(intent.Source.Id.Volume, folder.Volume.Serial);
        var pristine = Disk();
        pristine.AddFolder(Work, "new");
        Assert.Equal(pristine.Snapshot()[original], found ? actual : run.Disk.Snapshot()[original]);
        if (result?.Retention?.Location is { } where)
        {
            Assert.True(found);
            Assert.Equal(kept, where);
            Assert.NotNull(result.Retention.Restore);
        }
        if (found && result is not null && result.Outcome != Outcome.Unknown)
            Assert.Equal(kept, result.Retention?.Location);
        return found;
    }

    [Fact]
    public void UndoOfANewFolderBrokenAtAnyCallLeavesEverythingElseAlone()
    {
        UndoRecord? undo = null;
        FakeFiles Created(bool server)
        {
            var disk = Disk();
            if (server) disk.MakeServer();
            undo = Assert.Single(Do(Over(disk), Creating("new")).Items).Undo!;
            Assert.NotNull(undo);
            Assert.Equal(server, undo.Result.Id.OnServer);
            return disk;
        }

        var before = Disk().Snapshot();
        Matrix.Every("undo new folder", Created, (_, operations) => operations.Undo(undo!, default), run =>
        {
            var after = run.Disk.Snapshot();
            var remains = after.Remove(Work + @"\new");
            Assert.Equal(!remains, CheckRetention(run, after, remains));
            Assert.Equal(before, after);
            if (!remains) Assert.Contains(run.Journal.Records, r => r.Step == JournalStep.Intended);
            var result = run.Result?.Items[0];
            if (result is null) return;
            if (run.Call is "Streams" or "CheckEmpty")
            {
                Assert.True(remains);
                // LostFrom also prevents the journal from receiving the final entry.
                JournalStep[] written = run.Fault == Fault.LostFrom
                    ? [JournalStep.Intended] : [JournalStep.Intended, JournalStep.Failed];
                Assert.Equal(written, run.Journal.Records.Select(r => r.Step));
            }
            if (run.Call == "Rename" && run.Fault is Fault.LostAfter or Fault.OtherAfter or Fault.TakenAfter)
            {
                Assert.Equal(Outcome.Unknown, result.Outcome);
                Assert.Equal(Work + @"\new", result.Retention?.OriginalPath);
                Assert.Equal(Work + @"\" + Assert.Single(run.Journal.Records).TargetName, result.Retention?.ProposedPath);
                Assert.Null(result.Retention?.Restore);
                Assert.Equal([JournalStep.Intended], run.Journal.Records.Select(r => r.Step));
            }
            if (result.Outcome == Outcome.Done) Assert.False(remains);
            if (result.Outcome is Outcome.Failed or Outcome.Refused) Assert.True(remains);
            if (result.Reason == Reason.JournalFailed && result.Outcome == Outcome.Failed
                || result.Reason == Reason.InUse && run.Call != "Rename")
            {
                Assert.Equal(Outcome.Done, Over(run.Disk).Undo(undo!, default).Items[0].Outcome);
                Assert.Null(run.Disk.Find(Work + @"\new"));
            }
            else
            {
                var retry = Over(run.Disk).Undo(undo!, default).Items[0];
                Assert.Equal((Outcome.Refused, Reason.SourceChanged), (retry.Outcome, retry.Reason));
                Assert.Equal(remains, run.Disk.Find(Work + @"\new") is not null);
            }
            Assert.Equal(0, run.Disk.OpenHandles);
        });
    }

    [Fact]
    public void ANewFolderBrokenAtAnyCallChangesNothingElse()
    {
        var before = Disk().Snapshot();
        Matrix.Every("create folder", Disk, (_, operations) => Do(operations, Creating("new")), run =>
        {
            var after = run.Disk.Snapshot();
            var made = after.Remove(Work + @"\new");
            var kept = CheckRetention(run, after, made);
            if (kept) Assert.Contains(run.Journal.Records, r => r.Step == JournalStep.Retaining);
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
            var item = Do(new FileOperations(faulty, faulty), request).Items[0];
            // The newcomer keeps its name, whenever it came, and nothing is said to be done or offered to be undone.
            if (!replaced) continue;
            Assert.NotEqual(Outcome.Done, item.Outcome);
            Assert.Null(item.Undo);
            Assert.Equal("newer content", disk.Text(disk.Find(Work + @"\a.txt")!));
            Assert.Null(disk.Find(Work + @"\b.txt"));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANewFolderThatMayBeElsewhereIsNeverRecordedAsDone(bool withStream)
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "to");
        disk.AddFolder(@"C:\", "elsewhere");
        var journal = new MemoryJournal();
        var faulty = new Faulty(disk, journal);
        var operations = new FileOperations(faulty, faulty);
        var plan = operations.Prepare(new(OperationKind.CreateFolder, null, @"C:\to", "new"), default);
        var made = false;
        var added = false;
        faulty.Meanwhile = call =>
        {
            // The look after the new folder finds a junction. Even a relative rename is withheld.
            if (made && !added && faulty.Names[call - 1] == "Stamp")
            {
                if (withStream) disk.Find(@"C:\to\new")!.Streams[":note:$DATA"] = [3];
                else disk.AddFile(@"C:\to\new", "inside", "new data");
                added = true;
                disk.MakeJunction(disk.Find(@"C:\to")!, disk.Find(@"C:\elsewhere")!);
            }
            if (faulty.Names[call - 1] == "CreateFolder") made = true;
        };
        var item = operations.Execute(plan, new(new Dictionary<int, ConflictChoice>()), null, default).Items[0];
        Assert.Equal(Outcome.Unknown, item.Outcome);
        Assert.Equal([JournalStep.Intended], journal.Records.Select(r => r.Step));
        Assert.True(added);
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.DoesNotContain("Rename", faulty.Names);
        Assert.Equal(@"C:\to\new", item.Retention?.OriginalPath);
        Assert.Null(item.Retention?.ProposedPath);
        Assert.Null(item.Retention?.Restore);
        if (withStream) Assert.Equal(new byte[] { 3 }, disk.Find(@"C:\to\new")!.Streams[":note:$DATA"]);
        else Assert.Equal("new data", disk.Text(disk.Find(@"C:\to\new\inside")!));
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
        // When the time did not change, a separate enumeration must still prove that this is a used folder.
        Assert.Equal(!timeMoved, faulty.Names.Skip(mark).Contains("CheckEmpty"));
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.DoesNotContain("Rename", faulty.Names);
        Assert.NotNull(disk.Find(@"C:\to\new"));
    }
}

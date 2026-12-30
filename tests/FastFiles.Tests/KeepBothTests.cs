using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class KeepBothTests
{
    private const string From = @"C:\plants", To = @"C:\trees", Name = "spruce.txt", Second = "spruce (2).txt";

    private static FakeFiles Disk(string name = Name)
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "plants");
        disk.AddFolder(@"C:\", "trees");
        disk.AddFile(From, name, "mine").Streams[":bud:$DATA"] = [1, 2, 3];
        disk.AddFile(To, name, "prior").Streams[":leaf:$DATA"] = [4, 5];
        return disk;
    }

    private static OperationResult Keep(FakeFiles disk, FileOperations engine, OperationKind kind, params string[] names)
    {
        var plan = engine.Prepare(new(kind, disk.Choose(From, names), To, null), default);
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.KeepBoth },
            Confirmed.KeepsOldPermissions);
        return engine.Execute(plan, answers, null, default);
    }

    [Theory]
    [InlineData(OperationKind.Copy, "reed", "reed (2)")]
    [InlineData(OperationKind.Copy, ".seed", ".seed (2)")]
    [InlineData(OperationKind.Move, "seed.TXT", "seed (2).TXT")]
    [InlineData(OperationKind.Copy, "map.tar.gz", "map.tar (2).gz")]
    [InlineData(OperationKind.Move, "芽🌱.log", "芽🌱 (2).log")]
    [InlineData(OperationKind.Copy, "report.docx.exe", "report.docx (2).exe")]
    [InlineData(OperationKind.Move, ".exe", "(2).exe")]
    public void ChooseOneNewNameAndReportWhatWasDone(OperationKind kind, string name, string expected)
    {
        var disk = Disk(name);
        var source = disk.Find(From + "\\" + name)!;
        var old = disk.Find(To + "\\" + name)!;
        var before = disk.Snapshot();
        var journal = new MemoryJournal();
        var engine = new FileOperations(disk, journal);
        var result = Assert.Single(Keep(disk, engine, kind, name).Items);

        Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
        Assert.Equal(expected, result.AlternateName);
        Assert.Same(old, disk.Find(To + "\\" + name));
        Assert.Equal("prior"u8.ToArray(), old.Data);
        Assert.Equal(new byte[] { 4, 5 }, old.Streams[":leaf:$DATA"]);
        var made = disk.Find(To + "\\" + expected);
        Assert.NotNull(made);
        Assert.Equal("mine"u8.ToArray(), made.Data);
        Assert.Equal(new byte[] { 1, 2, 3 }, made.Streams[":bud:$DATA"]);
        Assert.Equal(SafeNames.IsProgram(name), SafeNames.IsProgram(expected));
        Assert.Equal(2, disk.Find(To)!.Children.Count);
        Assert.Equal(JournalStep.Finished, journal.Records.Last().Step);
        Assert.All(journal.Records, r =>
        {
            Assert.Equal((name, expected), (r.SourceName, r.TargetName));
            Assert.False(r.DidReplace);
            Assert.Null(r.Replaced);
        });
        if (kind == OperationKind.Copy)
        {
            Assert.Null(result.Undo);
            Assert.NotSame(source, made);
            Assert.Same(source, disk.Find(From + "\\" + name));
        }
        else
        {
            Assert.Same(source, made);
            Assert.Null(disk.Find(From + "\\" + name));
            Assert.NotNull(result.Undo);
            Assert.Equal(expected, result.Undo.TargetName);
            Assert.Equal(Outcome.Done, Assert.Single(engine.Undo(result.Undo, default).Items).Outcome);
            Assert.Equal(before, disk.Snapshot());
        }
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void NeverTakeAnExistingNameOrTheNameOfALaterSelection(OperationKind kind)
    {
        var disk = Disk();
        var occupied = disk.AddFolder(To, "SPRUCE (2).TXT");
        disk.AddFile(From, "Spruce (3).TXT", "other");
        var engine = new FileOperations(disk, new MemoryJournal());
        var results = Keep(disk, engine, kind, Name, "Spruce (3).TXT");
        Assert.Equal(2, results.Items.Count);
        Assert.All(results.Items, result => Assert.Equal(Outcome.Done, result.Outcome));
        Assert.Same(occupied, disk.Find(To + "\\" + Second));
        Assert.Equal("other"u8.ToArray(), disk.Find(To + @"\Spruce (3).TXT")!.Data);
        Assert.Equal("mine"u8.ToArray(), disk.Find(To + @"\spruce (4).txt")!.Data);
    }

    [Fact]
    public void AFolderWithADotKeepsItsChildrenAndTheWholeOriginalName()
    {
        var disk = Disk();
        var folder = disk.AddFolder(From, "tree.v1");
        var node = disk.AddFile(folder.Path, "inside.txt");
        var prior = disk.AddFile(To, "tree.v1");
        var engine = new FileOperations(disk, new MemoryJournal());
        var result = Assert.Single(Keep(disk, engine, OperationKind.Move, "tree.v1").Items);
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Same(prior, disk.Find(To + @"\tree.v1"));
        Assert.Same(node, disk.Find(To + @"\tree.v1 (2)\inside.txt"));
        Assert.NotNull(result.Undo);
        Assert.Equal(Outcome.Done, Assert.Single(engine.Undo(result.Undo, default).Items).Outcome);
        Assert.Same(node, disk.Find(From + @"\tree.v1\inside.txt"));
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void AnUnknownFileNumberNeverPermitsOverwritingEvenOnTheAlternateName(OperationKind kind)
    {
        var disk = Disk();
        disk.Find(From)!.Volume.GivesIds = false;
        var prior = disk.AddFile(To, Second, "other");
        var engine = new FileOperations(disk, new MemoryJournal());
        var result = Assert.Single(Keep(disk, engine, kind, Name).Items);
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Null(result.Undo);
        Assert.Same(prior, disk.Find(To + "\\" + Second));
        Assert.Equal("prior"u8.ToArray(), disk.Find(To + "\\" + Name)!.Data);
        Assert.Equal("mine"u8.ToArray(), disk.Find(To + @"\spruce (3).txt")!.Data);
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void AcrossEveryFaultTheExistingFileAndTheSourceDataSurvive(OperationKind kind)
    {
        Matrix.Every("keep both " + kind, () => Disk(), (disk, engine) => Keep(disk, engine, kind, Name), run =>
        {
            var old = run.Disk.Find(To + "\\" + Name)!;
            Assert.Equal("prior"u8.ToArray(), old.Data);
            Assert.Equal(new byte[] { 4, 5 }, old.Streams[":leaf:$DATA"]);
            var left = run.Disk.Find(From + "\\" + Name);
            // A sharing refusal while probing (2) reserves it. Only that fault can lead to (3).
            var third = run.Disk.Find(To + @"\spruce (3).txt");
            var second = run.Disk.Find(To + "\\" + Second);
            if (third is not null)
            {
                Assert.Equal((Fault.InUse, "Open Look"), (run.Fault, run.Call));
                Assert.Null(second);
            }
            var right = second ?? third;
            if (right is not null)
            {
                Assert.NotEmpty(run.Journal.Records);
                Assert.All(run.Journal.Records, r => Assert.Equal(right.Name, r.TargetName));
            }
            Assert.True(left is not null || right is not null);
            if (kind == OperationKind.Copy) Assert.NotNull(left);
            else Assert.True(left is null || right is null);
            foreach (var item in new[] { left, right }.OfType<FakeFiles.Node>())
            {
                Assert.Equal("mine"u8.ToArray(), item.Data);
                Assert.Equal(new byte[] { 1, 2, 3 }, item.Streams[":bud:$DATA"]);
            }
            if (run.Result?.Items[0] is { Outcome: Outcome.Done } done)
            {
                Assert.NotNull(right);
                Assert.Equal(right.Name, done.AlternateName);
            }
        });
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void IfTheNameWasFreeAtPlanningTheAnswerCannotApplyToALaterConflict(OperationKind kind)
    {
        var disk = Disk();
        FakeFiles.Remove(disk.Find(To + "\\" + Name)!);
        var engine = new FileOperations(disk, new MemoryJournal());
        var plan = engine.Prepare(new(kind, disk.Choose(From, Name), To, null), default);
        Assert.Null(Assert.Single(plan.Items).Conflict);
        var answer = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.KeepBoth });
        disk.AddFile(To, Name, "later");
        var before = disk.Snapshot();
        var result = Assert.Single(engine.Execute(plan, answer, null, default).Items);
        Assert.Equal((Outcome.Refused, Reason.NameTaken), (result.Outcome, result.Reason));
        Assert.Null(result.AlternateName);
        Assert.Equal(before, disk.Snapshot());
    }

    private sealed class OnWrite(Action<JournalRecord> write) : IOperationJournal
    {
        public void Write(JournalRecord record) => write(record);
    }

    [Theory]
    [InlineData(OperationKind.Copy, false)]
    [InlineData(OperationKind.Copy, true)]
    [InlineData(OperationKind.Move, false)]
    [InlineData(OperationKind.Move, true)]
    public void TheChosenNameCanBecomeOccupiedBeforeTheRename(OperationKind kind, bool link)
    {
        var disk = Disk();
        var source = disk.Find(From + "\\" + Name)!;
        var prior = disk.Find(To + "\\" + Name)!;
        FakeFiles.Node? later = null;
        var journal = new OnWrite(record =>
        {
            if (record.Step != (kind == OperationKind.Copy ? JournalStep.TempComplete : JournalStep.Intended)) return;
            later = link ? disk.HardLink(To, Second, source) : disk.AddFile(To, Second, "later");
        });
        var result = Assert.Single(Keep(disk, new FileOperations(disk, journal), kind, Name).Items);
        // A copy is another file than its source, so a link to the source that took the name is only a taken name.
        var why = link && kind == OperationKind.Move ? Reason.SameFile : Reason.NameTaken;
        Assert.Equal((Outcome.Refused, why), (result.Outcome, result.Reason));
        Assert.Null(result.AlternateName);
        Assert.Null(result.Undo);
        Assert.NotNull(later);
        Assert.Same(later, disk.Find(To + "\\" + Second));
        Assert.Same(source, disk.Find(From + "\\" + Name));
        Assert.Same(prior, disk.Find(To + "\\" + Name));
        Assert.Equal(link ? "mine"u8.ToArray() : "later"u8.ToArray(), later.Data);
        Assert.Null(disk.Find(To + @"\spruce (3).txt"));
    }

    [Theory]
    [InlineData("🌱")]
    [InlineData("e\u0301")]
    [InlineData("👩‍💻")]
    public void LongNamesKeepTheProgramEndingAndWholeTextElements(string plant)
    {
        var prefix = new string('a', 246);
        var name = prefix + plant + ".exe";
        var disk = Disk(name);
        var result = Assert.Single(Keep(disk, new FileOperations(disk, new MemoryJournal()), OperationKind.Copy, name).Items);
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Equal(prefix + " (2).exe", result.AlternateName);
        Assert.NotNull(disk.Find(To + "\\" + result.AlternateName));
    }

    [Theory]
    [InlineData("reed\u200d.txt")]
    [InlineData("reed\ufe0f.log")]
    [InlineData("reed\u202e.pdf")]
    [InlineData("reed. ")]
    public void NeverInventAnUnsafeName(string name)
    {
        var disk = Disk(name);
        var before = disk.Snapshot();
        var result = Assert.Single(Keep(disk, new FileOperations(disk, new MemoryJournal()), OperationKind.Copy, name).Items);
        Assert.Equal((Outcome.Refused, Reason.InvalidName), (result.Outcome, result.Reason));
        Assert.Null(result.AlternateName);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void CancellationWhileSearchingLeavesBothOriginals(OperationKind kind)
    {
        var disk = Disk();
        var before = disk.Snapshot();
        using var stop = new CancellationTokenSource();
        var journal = new MemoryJournal();
        var files = new Faulty(disk, journal);
        var engine = new FileOperations(files, journal);
        var plan = engine.Prepare(new(kind, disk.Choose(From, Name), To, null), default);
        var answer = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.KeepBoth });
        files.Meanwhile = _ =>
        {
            if (files.Names.Last() == "Open Look") stop.Cancel();
        };
        var result = Assert.Single(engine.Execute(plan, answer, null, stop.Token).Items);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
        Assert.Null(result.AlternateName);
        Assert.Empty(journal.Records);
        Assert.Equal(before, disk.Snapshot());
    }
}

using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F99_AConfirmedCopyUsesTheOriginalSelectionOnlyOnce(bool cancel)
    {
        var source = Box.Folder("fruit");
        var to = Box.Folder("basket");
        var pear = Box.File(source, "pear.bin", "green");
        var apple = Box.File(source, "apple.bin", "red");
        File.WriteAllText(apple + ":twig", "leaf");
        var journal = new MemoryJournal();
        var operations = FileOperations.ForWindows(journal);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var offered = ExplorerDropTests.Files(pear, apple);
        var plan = operations.PrepareDrop(offered, to, stop.Token);
        Assert.NotNull(plan);
        offered.AsSpan().Clear();
        Assert.Empty(journal.Records);
        Assert.Empty(Directory.GetFileSystemEntries(to));
        Expect("two files", "original order", "checked", plan.Files == 2 && plan.Bytes == 8
            && plan.Items.Select(i => i.RelativePath).SequenceEqual(["pear.bin", "apple.bin"]));
        // There must be no locks during confirmation.
        ReleasedDrop("before confirmation", source, to, apple, pear);
        var stolen = plan.Request.Items;
        Assert.NotNull(stolen);
        foreach (var kind in Enum.GetValues<OperationKind>())
        {
            var request = plan.Request with { Kind = kind };
            var refused = operations.PrepareInteractive(request, stop.Token);
            Expect($"selection reused for {kind}", "no plan for any item", "checked",
                refused.SourceFolder is null && refused.TargetFolder is null && refused.Items.Count == 2
                && refused.Items.All(item => item.Refused == Reason.NotSupported));
            Expect($"clipboard for {kind}", "no publication", "checked",
                PasteTicket.Begin(kind, stolen, 1, 1) is null
                && operations.CapturePasteSelection(kind, stolen, stop.Token, out var why) is null && why == Reason.NotSupported);
        }
        Expect("unbound confirmation", "refused", "checked", Refused(operations.Execute(plan, Nothing, null, stop.Token)));
        var answers = operations.DecideConflicts(plan).Confirm();
        Expect("copied plan", "refused", "checked", Refused(operations.Execute(plan with { }, answers, null, stop.Token)));
        Expect("copied answer", "refused", "checked", Refused(operations.Execute(plan, answers with { }, null, stop.Token)));
        Assert.Empty(journal.Records);
        Assert.Empty(Directory.GetFileSystemEntries(to));
        var probed = false;
        var progress = new Heard(value =>
        {
            if (probed || value.Phase != OperationPhase.Copying) return;
            probed = true;
            ExpectError("first source pinned during first copy", 32, Other.TryOpen(pear, Native.Delete));
            ExpectError("last source pinned during first copy", 32, Other.TryOpen(apple, Native.Delete));
            ExpectError("source folder pinned", 32, Other.TryOpen(source, Native.Delete));
            ExpectError("target folder pinned", 32, Other.TryOpen(to, Native.Delete));
            if (cancel) stop.Cancel();
        });
        var result = FileOperations.ForWindows(journal).Execute(plan, answers, progress, stop.Token);
        Expect("batch held", "observed before copying", "checked", probed);
        CheckDrop(result, cancel ? Outcome.Cancelled : Outcome.Done);
        Expect("no removal", "no removal step", "checked", journal.Records.Count != 0
            && !journal.Records.Any(record => record.Step == JournalStep.SourceRemoved));
        var recorded = journal.Records.Count;
        var replay = operations.Execute(plan, answers, null, TestContext.Current.CancellationToken);
        Expect("replay", "no new operation", "checked", Refused(replay) && journal.Records.Count == recorded);
        ReleasedDrop("after operation", source, to, apple, pear);
        ExpectNames("selected names", source, "apple.bin", "pear.bin");
        Check(source);
        if (cancel) ExpectNames("no changes", to);
        else
        {
            ExpectNames("copies", to, "apple.bin", "pear.bin");
            Check(to);
        }

        static bool Refused(OperationResult answer) => answer.Items.Count == 2
            && answer.Items.All(i => i is { Outcome: Outcome.Refused, Reason: Reason.NotConfirmed });

        void Check(string folder)
        {
            var item = Path.Combine(folder, "apple.bin");
            Expect(folder == source ? "originals" : "contents", "both files and stream intact", "checked",
                File.ReadAllText(item) == "red" && File.ReadAllText(item + ":twig") == "leaf"
                && File.ReadAllText(Path.Combine(folder, "pear.bin")) == "green");
        }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("parent")]
    [InlineData("target")]
    [InlineData("writer")]
    [InlineData("link")]
    [InlineData("cancel")]
    public void F100_RecheckBeforeSuggestingAndBeforeSubmitting(string change)
    {
        var from = Box.Folder("fruit");
        var to = Box.Folder("basket");
        var first = Box.File(from, "prune.bin", "purple");
        var next = Box.File(from, "pear.bin", "green");
        var prior = Box.File(to, "prune.bin", "old");
        var held = Path.Combine(Box.Root, "held");
        var journal = new MemoryJournal();
        var operations = FileOperations.ForWindows(journal);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var stop = cancel.Token;
        var plan = operations.PrepareDrop(ExplorerDropTests.Files(first, next), to, stop);
        Assert.NotNull(plan);
        var choices = operations.DecideConflicts(plan);
        Assert.Equal("prune (2).bin", choices.SuggestName(stop));
        using var writer = change == "writer"
            ? File.Open(next, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete) : null;
        switch (change)
        {
            case "file":
            case "link":
                File.Move(next, held);
                if (change == "link") File.CreateSymbolicLink(next, held);
                else
                {
                    var stamp = plan.Items[1].Source;
                    File.WriteAllText(next, "brown");
                    File.SetCreationTimeUtc(next, new DateTime(stamp.Created, DateTimeKind.Utc));
                    File.SetLastWriteTimeUtc(next, new DateTime(stamp.Modified, DateTimeKind.Utc));
                }
                break;
            case "target":
                Directory.Move(to, held);
                Directory.CreateDirectory(to);
                File.Move(Path.Combine(held, "prune.bin"), prior);
                break;
            case "parent":
                Directory.Move(from, held);
                Directory.CreateDirectory(from);
                File.Move(Path.Combine(held, "prune.bin"), first);
                File.Move(Path.Combine(held, "pear.bin"), next);
                break;
            case "writer": break;
            case "cancel": cancel.Cancel(); break;
            default: throw new InvalidOperationException();
        }
        if (change == "cancel") Assert.Throws<OperationCanceledException>(() => choices.SuggestName(stop));
        else Expect("suggestion after change", "refused", "checked", choices.SuggestName(stop) is null);
        Assert.Equal(Reason.None, choices.Choose(ConflictChoice.KeepBoth, true));
        var answers = choices.Confirm();
        var result = operations.Execute(plan, answers, null, stop);
        writer?.Dispose();
        CheckDrop(result, change == "cancel" ? Outcome.Cancelled : Outcome.Refused);
        Assert.All(result.Items, item => Assert.Equal(change == "cancel" ? Reason.Cancelled : Reason.DropChanged, item.Reason));
        ReleasedDrop("after refusal", from, to, first, next);
        if (change is "file" or "link" or "parent" or "target")
            ExpectError("original also released", 0, Other.TryOpen(held, Native.Delete));
        Expect("batch refused before journaling", "no records", "checked", journal.Records.Count == 0);
        ExpectNames("target intact", to, "prune.bin");
        ExpectNames("source intact", from, "prune.bin", "pear.bin");
        Expect("prior contents", "unchanged", "checked", File.ReadAllText(first) == "purple" && File.ReadAllText(prior) == "old"
            && File.ReadAllText(next) == (change == "file" ? "brown" : "green")
            && (change is not ("file" or "link") || File.ReadAllText(held) == "green"));
    }

    [Theory]
    [InlineData(ConflictChoice.KeepBoth, false)]
    [InlineData(ConflictChoice.KeepBoth, true)]
    [InlineData(ConflictChoice.Skip, false)]
    [InlineData(ConflictChoice.Skip, true)]
    [InlineData(ConflictChoice.Overwrite, false)]
    [InlineData(ConflictChoice.Overwrite, true)]
    public void F101_OneDecisionPerDropWithoutRemovingEitherSource(ConflictChoice choice, bool across)
    {
        var from = Box.Folder("fruit");
        var disk = across ? Keep(new TestDisk(Box, "ntfs", 512, direct: true)) : null;
        var to = disk is null ? Box.Folder("basket")
            : Directory.CreateDirectory(Path.Combine(disk.Root, "basket")).FullName;
        var target = to;
        if (disk is not null)
        {
            Assert.NotNull(disk.Drive);
            var mounted = Hold(disk.Root);
            var direct = Hold(disk.Drive);
            Assert.True(FixedDirectory.VolumeRoot(FinalPath(mounted), out var root, out var volume)
                && root == FinalPath(mounted) && FinalPath(direct) == root && volume != Guid.Empty);
            var identity = Stamp(mounted).Id;
            Assert.True(identity is { IsKnown: true, OnServer: false } && identity.IsSameAs(Stamp(direct).Id)
                && identity.Volume != Stamp(Hold(Box.Root)).Id.Volume);
            var drive = new DriveInfo(disk.Drive);
            Assert.True(drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS"
                && drive.VolumeLabel.Equals("fftest", StringComparison.OrdinalIgnoreCase));
            target = Path.Combine(disk.Drive, "basket");
            Assert.True(Stamp(Hold(to)).Id.IsSameAs(Stamp(Hold(target)).Id));
        }
        var names = new[] { "apple.bin", "pear.bin" };
        foreach (var name in names)
        {
            var original = Box.File(from, name, "fruit-" + name);
            File.WriteAllText(original + ":twig", "leaf-" + name);
            var prior = Box.File(to, name, "basket-" + name);
            File.WriteAllText(prior + ":twig", "branch-" + name);
        }
        var journal = new MemoryJournal();
        var engine = FileOperations.ForWindows(journal);
        var stop = TestContext.Current.CancellationToken;
        var plan = engine.PrepareDrop(ExplorerDropTests.Files(names.Select(n => Path.Combine(from, n)).ToArray()), target, stop);
        Assert.NotNull(plan);
        Assert.Equal(across, plan.SourceFolder!.Id.Volume != plan.TargetFolder!.Id.Volume);
        Assert.True(plan.TargetFolder.Id.IsSameAs(Stamp(Hold(to)).Id));
        Assert.All(plan.Items, item => Assert.True(item.Conflict?.MayOverwrite));
        var decisions = engine.DecideConflicts(plan);
        Assert.Equal(1, decisions.Remaining);
        var typed = choice == ConflictChoice.KeepBoth ? "picked.bin" : null;
        Assert.Equal(Reason.None, decisions.Choose(choice, true, typed));
        Assert.Null(decisions.Current);
        var result = engine.Execute(plan, decisions.Confirm(), null, stop);
        CheckDrop(result, choice == ConflictChoice.Skip ? Outcome.Skipped : Outcome.Done);
        ExpectNames("two original files", from, names);
        var copies = new[] { "picked.bin", "pear (2).bin" };
        ExpectNames("destination names", to, choice == ConflictChoice.KeepBoth ? [.. names, .. copies] : names);
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            Check("original", Path.Combine(from, name), true);
            Check("same name", Path.Combine(to, name), choice == ConflictChoice.Overwrite);
            if (choice == ConflictChoice.KeepBoth) Check("extra", Path.Combine(to, copies[i]), true);

            void Check(string role, string path, bool copied) =>
                Expect($"{role} {i}", "main and named streams intact", "checked",
                    File.ReadAllText(path) == (copied ? "fruit-" : "basket-") + name
                    && File.ReadAllText(path + ":twig") == (copied ? "leaf-" : "branch-") + name);
        }
        Expect("journal", "replacements only as chosen", "checked", journal.Records.All(r => r.Step != JournalStep.SourceRemoved)
            && journal.Records.Count(r => r is { Step: JournalStep.Finished, DidReplace: true })
                == (choice == ConflictChoice.Overwrite ? 2 : 0));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("destination")]
    [InlineData("writer")]
    public void F102_ChangesAfterTheLastConfirmationCannotStartAnOverwrite(string change)
    {
        const string name = "pear.bin";
        var from = Box.Folder("fruit");
        var to = Box.Folder("basket");
        var source = Box.File(from, name, "green");
        var target = Box.File(to, name, "prior");
        var saved = Path.Combine(Box.Root, "saved");
        File.WriteAllText(target + ":twig", "leaf");
        var journal = new MemoryJournal();
        var engine = FileOperations.ForWindows(journal);
        var stop = TestContext.Current.CancellationToken;
        var plan = engine.PrepareDrop(ExplorerDropTests.Files(source), to, stop);
        Assert.NotNull(plan);
        var item = Assert.Single(plan.Items);
        Assert.True(item.Conflict?.MayOverwrite);
        var decisions = engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, decisions.Choose(ConflictChoice.Overwrite, true));
        var answers = decisions.Confirm();

        using var writer = change == "writer"
            ? File.Open(target, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete) : null;
        switch (change)
        {
            case "file": Swap(source, item.Source); break;
            case "destination": Swap(target, item.Conflict!.Target); break;
            case "folder":
                Directory.Move(to, saved);
                Directory.CreateDirectory(to);
                File.Move(Path.Combine(saved, name), target);
                break;
            case "writer": break;
            default: throw new InvalidOperationException();
        }
        var result = engine.Execute(plan, answers, null, stop);
        writer?.Dispose();
        var stopped = Assert.Single(result.Items);
        Expect("late change", "copy refused before any write", $"{stopped.Outcome}, {stopped.Reason}, {stopped.WindowsError}",
            stopped.Outcome == Outcome.Refused && (change == "writer"
                ? stopped.Reason == Reason.InUse : stopped.Reason == Reason.DropChanged));
        Expect("no journal", "nothing started", "checked", journal.Records.Count == 0);
        ReleasedDrop("after late change", from, to, source, target);
        ExpectNames("one source", from, name);
        ExpectNames("one destination", to, name);
        Expect("source contents", "unchanged", "checked", File.ReadAllText(source) == (change == "file" ? "brown" : "green")
            && (change != "file" || File.ReadAllText(saved) == "green"));
        var original = change == "destination" ? saved : target;
        Expect("old destination", "unchanged including named stream", "checked", File.ReadAllText(original) == "prior"
            && File.ReadAllText(original + ":twig") == "leaf"
            && File.ReadAllText(target) == (change == "destination" ? "brown" : "prior"));

        void Swap(string path, ItemStamp old)
        {
            File.Move(path, saved);
            File.WriteAllText(path, "brown");
            File.SetCreationTimeUtc(path, new DateTime(old.Created, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(path, new DateTime(old.Modified, DateTimeKind.Utc));
            var info = new FileInfo(path);
            Assert.True(info.Length == old.Size && info.CreationTimeUtc.Ticks == old.Created
                && info.LastWriteTimeUtc.Ticks == old.Modified);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F103_CancellingAfterOneSuccessKeepsTheActualOutcome(bool overwrite)
    {
        var from = Box.Folder("fruit");
        var to = Box.Folder("basket");
        var first = Box.File(from, "pine.bin", "tree");
        var last = Box.File(from, "elm.bin", "green");
        File.WriteAllText(first + ":twig", "leaf");
        var a = Path.Combine(to, "pine.bin");
        var b = Path.Combine(to, "elm.bin");
        if (overwrite)
        {
            File.WriteAllText(a, "old");
            File.WriteAllText(b, "prior");
        }
        var journal = new MemoryJournal();
        var engine = FileOperations.ForWindows(journal);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var plan = engine.PrepareDrop(ExplorerDropTests.Files(first, last), to, cancel.Token);
        Assert.NotNull(plan);
        var decisions = engine.DecideConflicts(plan);
        if (overwrite) Assert.Equal(Reason.None, decisions.Choose(ConflictChoice.Overwrite, true));
        var answers = decisions.Confirm();
        var checkedStreams = false;
        var completed = false;
        var progress = new Heard(value =>
        {
            if (overwrite && value.Phase == OperationPhase.Copying && !checkedStreams)
            {
                ExpectError("transaction protects the named stream", 32, Other.TryOpen(first + ":twig", Native.FileWriteData));
                checkedStreams = true;
            }
            if (value.Files == 1 && !completed)
            {
                completed = true;
                cancel.Cancel();
            }
        });
        var result = engine.Execute(plan, answers, progress, cancel.Token);
        Assert.True(completed && cancel.IsCancellationRequested && checkedStreams == overwrite);
        Assert.False(result.WorkerRestoreFailed);
        Assert.Equal(2, result.Items.Count);
        Expect("first committed", "done", $"{result.Items[0].Outcome}, {result.Items[0].Reason}",
            result.Items[0] is { Outcome: Outcome.Done, Reason: Reason.None, NotRecorded: false }
            && journal.Records.Any(r => r.Number == 0 && r.Step == JournalStep.Finished && r.DidReplace == overwrite));
        Expect("second cancelled", "no request", $"{result.Items[1].Outcome}, {result.Items[1].Reason}",
            result.Items[1] is { Outcome: Outcome.Cancelled, Reason: Reason.Cancelled }
            && journal.Records.All(r => r.Number == 0 && r.Step != JournalStep.SourceRemoved));
        ReleasedDrop("after partial completion", from, to, first, last, a);
        if (overwrite) ReleasedDrop("untouched destination", b);
        ExpectNames("originals", from, "pine.bin", "elm.bin");
        ExpectNames("one change", to, overwrite ? ["pine.bin", "elm.bin"] : ["pine.bin"]);
        Expect("all contents", "intact", "checked", File.ReadAllText(first) == "tree" && File.ReadAllText(last) == "green"
            && File.ReadAllText(first + ":twig") == "leaf" && File.ReadAllText(a) == "tree"
            && File.ReadAllText(a + ":twig") == "leaf" && (!overwrite || File.ReadAllText(b) == "prior"));
    }

    [Theory]
    [InlineData("later source")]
    [InlineData("source folder")]
    [InlineData("later writer")]
    public void F104_RecheckEveryFileBeforeTheFirstWrite(string change)
    {
        var from = Box.Folder("orchard");
        var to = Box.Folder("basket");
        var first = Box.File(from, "pear.bin", "green");
        var next = Box.File(from, "lime.bin", "small");
        var aside = Path.Combine(Box.Root, "aside");
        var journal = new MemoryJournal();
        var engine = FileOperations.ForWindows(journal);
        var stop = TestContext.Current.CancellationToken;
        var plan = engine.PrepareDrop(ExplorerDropTests.Files(first, next), to, stop);
        Assert.NotNull(plan);
        var answers = engine.DecideConflicts(plan).Confirm();
        using var writer = change == "later writer"
            ? File.Open(next, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete) : null;
        if (change == "later source")
        {
            File.Move(next, aside);
            File.WriteAllText(next, "large");
            var old = plan.Items[1].Source;
            File.SetCreationTimeUtc(next, new DateTime(old.Created, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(next, new DateTime(old.Modified, DateTimeKind.Utc));
            var info = new FileInfo(next);
            Assert.True(info.Length == old.Size && info.CreationTimeUtc.Ticks == old.Created
                && info.LastWriteTimeUtc.Ticks == old.Modified);
        }
        if (change == "source folder")
        {
            Directory.Move(from, aside);
            Directory.CreateDirectory(from);
            File.Move(Path.Combine(aside, "pear.bin"), first);
            File.Move(Path.Combine(aside, "lime.bin"), next);
        }
        var result = engine.Execute(plan, answers, null, stop);
        writer?.Dispose();
        CheckDrop(result, Outcome.Refused);
        Expect("change after confirmation", "whole batch refused", "checked",
            result.Items.All(i => i.Reason == Reason.DropChanged) && journal.Records.Count == 0);
        ExpectNames("no earlier copy", to);
        ExpectNames("source names", from, "pear.bin", "lime.bin");
        ReleasedDrop("after rejecting the batch", from, to, first, next);
        Expect("two sources", "untouched", "checked", File.ReadAllText(first) == "green"
            && File.ReadAllText(next) == (change == "later source" ? "large" : "small")
            && (change != "later source" || File.ReadAllText(aside) == "small"));
    }

    [Fact]
    public void F105_AnUnexpectedWorkerModeAfterCommitCannotEraseTheResult()
    {
        var from = Box.Folder("orchard");
        var to = Box.Folder("basket");
        var file = Box.File(from, "pear.bin", "green");
        var journal = new MemoryJournal();
        var engine = FileOperations.ForWindows(journal);
        var stop = TestContext.Current.CancellationToken;
        var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(1);
        Assert.InRange((int)previous, 0, 2);
        try
        {
            var plan = engine.PrepareDrop(ExplorerDropTests.Files(file), to, stop);
            Assert.NotNull(plan);
            var answers = engine.DecideConflicts(plan).Confirm();
            var changed = false;
            var progress = new Heard(value =>
            {
                if (!changed && value.Files == 1 && value.Phase == OperationPhase.Working)
                    changed = Native.RtlSetThreadPlaceholderCompatibilityMode(1) == 2;
            });
            var result = engine.Execute(plan, answers, progress, stop);
            var item = Assert.Single(result.Items);
            Expect("worker mode", "reported independently", "checked", changed && result.WorkerRestoreFailed
                && Native.RtlSetThreadPlaceholderCompatibilityMode(1) == 1);
            Expect("completed result", "recorded once", "checked", item is { Outcome: Outcome.Done, Reason: Reason.None }
                && journal.Records.Count(r => r.Step == JournalStep.Finished) == 1);
            Expect("completed data", "both files intact", "checked", File.ReadAllText(file) == "green"
                && File.ReadAllText(Path.Combine(to, "pear.bin")) == "green");
            Assert.Equal(Reason.NotConfirmed, Assert.Single(engine.Execute(plan, answers, null, stop).Items).Reason);
        }
        finally { Native.RtlSetThreadPlaceholderCompatibilityMode(previous); }
    }

    private void ReleasedDrop(string stage, params string[] paths)
    {
        for (var i = 0; i < paths.Length; i++)
            ExpectError($"{stage} {i}", 0, Other.TryOpen(paths[i], Native.Delete));
    }

    private void CheckDrop(OperationResult result, Outcome expected)
    {
        Assert.False(result.WorkerRestoreFailed);
        Assert.Equal(2, result.Items.Count);
        foreach (var item in result.Items)
            Expect($"drop {item.Number}", expected.ToString(), $"{item.Outcome}, {item.Reason}, error {item.WindowsError}",
                item.Outcome == expected && item.Undo is null && !item.NotRecorded && item.TempLeft is null
                && !item.SourceChangedAfterCopy);
    }
}

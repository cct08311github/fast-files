using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class FolderRetentionTests
{
    private const string Parent = @"C:\grove", Name = "aspen", Path = Parent + @"\" + Name;
    private static readonly Answers Nothing = new(new Dictionary<int, ConflictChoice>());
    private static readonly OperationRequest Request = new(OperationKind.CreateFolder, null, Parent, Name);

    private static FakeFiles Disk(bool share = false)
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "grove");
        disk.AddFile(Parent, "birch.txt", "untouched");
        if (share) disk.MakeServer();
        return disk;
    }

    private static ItemResult Create(FileOperations operations) =>
        Assert.Single(operations.Execute(operations.Prepare(Request, default), Nothing, null, default).Items);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Last_moment_writes_stay_with_the_same_folder(bool recovery, bool stream)
    {
        var disk = Disk();
        var journal = new MemoryJournal();
        var actions = new Faulty(disk, journal) { RefuseCreatedCheck = recovery };
        var operations = new FileOperations(actions, actions);
        FakeFiles.Node? original = null;
        byte[] bytes = [8, 4, 1, 7];
        actions.Meanwhile = call =>
        {
            if (actions.Names[call - 1] is not ("Delete" or "Rename")) return;
            original = disk.Find(Path)!;
            if (stream) original.Streams[":note:$DATA"] = [.. bytes];
            else disk.AddFile(Path, "late.txt", "leaf");
        };
        var made = Create(operations);
        var result = recovery ? made : Assert.Single(operations.Undo(made.Undo!, default).Items);
        Assert.Equal(recovery, actions.RefusedCreatedCheck);
        Assert.NotNull(original);
        var retained = disk.Find(original.Path);
        Assert.NotNull(retained);
        Assert.Same(original, retained);
        if (stream) Assert.Equal(bytes, retained.Streams[":note:$DATA"]);
        else Assert.Equal("leaf", disk.Text(Assert.Single(retained.Children)));
        Assert.Equal("untouched", disk.Text(disk.Find(Parent + @"\birch.txt")!));
        Assert.DoesNotContain("Delete", actions.Names);
        Assert.Single(actions.Names, n => n == "Rename");
        Assert.Null(disk.Find(Path));
        Assert.Null(result.Undo);
        Assert.Equal(recovery ? (Outcome.Failed, Reason.SystemError) : (Outcome.Done, Reason.None), (result.Outcome, result.Reason));
        var receipt = result.Retention;
        Assert.NotNull(receipt);
        Assert.Equal(Path, receipt.OriginalPath);
        Assert.Equal(retained.Path, receipt.Location);
        Assert.Equal(retained.Path, receipt.ProposedPath);
        Assert.NotNull(receipt.Restore);
        Assert.Equal(retained.Name, receipt.Restore.TargetName);
        Assert.Equal(Name, receipt.Restore.SourceName);
        Assert.Same(disk.Find(Parent), retained.Parent);
        Assert.Equal(retained.Id, (ulong)receipt.Restore.Result.Id.File);
        JournalStep[] stages = recovery
            ? [JournalStep.Intended, JournalStep.Retaining, JournalStep.Retained]
            : [JournalStep.Intended, JournalStep.Committed, JournalStep.Finished, JournalStep.Intended, JournalStep.Finished];
        Assert.Equal(stages, journal.Records.Select(r => r.Step));
        Assert.All(journal.Records.TakeLast(2), r =>
        {
            Assert.True(r.RetainsFolder && r.SameVolume && !r.DidReplace);
            Assert.Equal(Name, r.SourceName);
            Assert.Equal(retained.Name, r.TargetName);
            Assert.Equal(receipt.Restore.Result.Id, r.Source.Id);
            Assert.Equal(r.SourceFolder, r.TargetFolder);
        });

        actions.Meanwhile = null;
        var neighbor = disk.AddFile(Parent, Name, "neighbor");
        var blocked = operations.Undo(receipt.Restore, default).Items[0];
        Assert.Equal((Outcome.Refused, Reason.NameTaken), (blocked.Outcome, blocked.Reason));
        Assert.Equal("neighbor", disk.Text(neighbor));
        Assert.Same(original, disk.Find(receipt.Location!));
        FakeFiles.Remove(neighbor);
        var restored = operations.Undo(receipt.Restore, default).Items[0];
        Assert.Equal((Outcome.Done, Reason.None), (restored.Outcome, restored.Reason));
        Assert.Same(original, disk.Find(Path));
        Assert.Null(disk.Find(receipt.Location!));
        if (stream) Assert.Equal(bytes, original.Streams[":note:$DATA"]);
        else Assert.Equal("leaf", disk.Text(Assert.Single(original.Children)));
        Assert.DoesNotContain("Delete", actions.Names);
        var calls = actions.Calls;
        Assert.Equal(Outcome.Refused, operations.Undo(receipt.Restore with { }, default).Items[0].Outcome);
        Assert.Equal(calls, actions.Calls);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData("collision")]
    [InlineData("busy")]
    [InlineData("lost")]
    public void Only_a_definite_local_refusal_of_the_restore_rename_allows_retry(string cause)
    {
        var disk = Disk(cause == "lost");
        var ops = new FileOperations(disk, new MemoryJournal());
        var kept = ops.Undo(Create(ops).Undo!, default).Items[0].Retention!;
        var original = disk.Find(kept.Location!)!;
        var actions = new Faulty(disk, new MemoryJournal());
        FakeFiles.Node? obstacle = null;
        FakeFiles.Handle? busy = null;
        var tried = false;
        actions.Meanwhile = n =>
        {
            if (actions.Names[n - 1] != "Rename") return;
            tried = true;
            if (cause == "collision") obstacle = disk.AddFile(Parent, Name, "occupied");
            if (cause == "busy")
            {
                var inside = disk.AddFile(original.Path, "late.txt", "inside");
                busy = new FakeFiles.Handle(inside, FakeFiles.Right.Read, FakeFiles.Right.All);
            }
            if (cause == "lost")
            {
                foreach (var handle in original.Open) handle.Dead = true;
            }
        };
        var first = new FileOperations(actions, actions).Undo(kept.Restore!, default).Items[0];
        Assert.True(tried);
        Assert.Same(original, disk.Find(kept.Location!));
        Assert.Equal(cause switch
        {
            "collision" => Reason.NameTaken, "busy" => Reason.InUse, _ => Reason.SystemError,
        }, first.Reason);
        if (obstacle is not null)
        {
            Assert.Equal("occupied", disk.Text(obstacle));
            FakeFiles.Remove(obstacle);
        }
        busy?.Dispose();
        if (cause == "lost") Assert.Equal(Outcome.Unknown, first.Outcome);
        var retry = ops.Undo(kept.Restore!, default).Items[0];
        Assert.Equal(cause == "lost" ? Outcome.Refused : Outcome.Done, retry.Outcome);
        Assert.Same(original, disk.Find(cause == "lost" ? kept.Location! : Path));
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData("object")]
    [InlineData("name")]
    [InlineData("parent")]
    [InlineData("creation")]
    [InlineData("link")]
    [InlineData("record")]
    [InlineData("copy")]
    public void Restoration_needs_the_same_folder_and_issued_record(string change)
    {
        var disk = Disk();
        var operations = new FileOperations(disk, new MemoryJournal());
        var kept = operations.Undo(Create(operations).Undo!, default).Items[0].Retention!;
        var original = disk.Find(kept.Location!)!;
        var restore = kept.Restore!;
        switch (change)
        {
            case "object": original.Id++; break;
            case "name": original.Name = original.Name.ToUpperInvariant(); break;
            case "parent": original.Parent!.Id++; break;
            case "creation": original.Created++; break;
            case "link": disk.MakeJunction(original, disk.AddFolder(Parent, "maple")); break;
            case "record": restore = restore with { SourceName = "maple" }; break;
            case "copy": restore = new(restore.Kind, restore.SourceFolder, restore.TargetFolder,
                restore.SourceName, restore.TargetName, restore.Result); break;
        }
        var before = disk.Snapshot();
        var result = operations.Undo(restore, default).Items[0];
        Assert.Equal(Outcome.Refused, result.Outcome);
        Assert.Equal(before, disk.Snapshot());
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(false, "file")]
    [InlineData(false, "stream")]
    [InlineData(false, "junction")]
    [InlineData(false, "collision")]
    [InlineData(true, "file")]
    [InlineData(true, "stream")]
    [InlineData(true, "junction")]
    [InlineData(true, "collision")]
    public void A_change_after_the_intent_never_overwrites_or_removes_anything(bool recovery, string change)
    {
        var disk = Disk();
        var journal = new MemoryJournal();
        var actions = new Faulty(disk, journal) { RefuseCreatedCheck = recovery };
        var operations = new FileOperations(actions, actions);
        FakeFiles.Node? original = null;
        FakeFiles.Node? occupied = null;
        actions.Meanwhile = n =>
        {
            if (original is not null || journal.Records.LastOrDefault() is not { RetainsFolder: true } intent) return;
            original = disk.Find(Path)!;
            switch (change)
            {
                case "file": disk.AddFile(Path, "late.txt", "leaf"); break;
                case "stream": original.Streams[":note:$DATA"] = [7]; break;
                case "junction": disk.MakeJunction(original.Parent!, disk.AddFolder(@"C:\", "pine")); break;
                case "collision": occupied = disk.AddFile(Parent, intent.TargetName, "existing"); break;
            }
        };
        var made = Create(operations);
        var result = recovery ? made : operations.Undo(made.Undo!, default).Items[0];
        Assert.NotNull(original);
        Assert.Same(original, disk.Find(Path));
        Assert.Null(result.Retention?.Restore);
        Assert.DoesNotContain("Delete", actions.Names);
        if (change == "collision")
        {
            Assert.NotNull(occupied);
            Assert.Null(result.Retention?.ProposedPath);
            Assert.Same(occupied, disk.Find(occupied.Path));
            Assert.Equal("existing", disk.Text(occupied));
        }
        else Assert.DoesNotContain("Rename", actions.Names);
        Assert.Equal(recovery ? Outcome.Unknown : change == "collision" ? Outcome.Failed : Outcome.Refused, result.Outcome);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(false, "cancel")]
    [InlineData(false, "identity")]
    [InlineData(false, "time")]
    [InlineData(false, "parent")]
    [InlineData(true, "cancel")]
    [InlineData(true, "identity")]
    [InlineData(true, "time")]
    [InlineData(true, "parent")]
    public void A_last_check_is_required_after_the_list_and_streams(bool recovery, string change)
    {
        var disk = Disk();
        var actions = new Faulty(disk, new MemoryJournal()) { RefuseCreatedCheck = recovery };
        var engine = new FileOperations(actions, actions);
        using var stop = new CancellationTokenSource();
        FakeFiles.Node? seen = null;
        actions.Meanwhile = n =>
        {
            if (n < 2 || actions.Names[n - 2] != "Streams") return;
            seen = disk.Find(Path)!;
            switch (change)
            {
                case "cancel": stop.Cancel(); break;
                case "identity": seen.Id++; break;
                case "time": seen.Changed++; break;
                case "parent": seen.Parent!.Id++; break;
            }
        };
        var created = engine.Execute(engine.Prepare(Request, default), Nothing, null, stop.Token).Items[0];
        var result = recovery ? created : engine.Undo(created.Undo!, stop.Token).Items[0];
        Assert.NotNull(seen);
        Assert.Same(seen, disk.Find(Path));
        Assert.Null(result.Retention?.Restore);
        Assert.Equal(recovery ? Outcome.Unknown : change == "cancel" ? Outcome.Cancelled : Outcome.Refused, result.Outcome);
        Assert.DoesNotContain("Rename", actions.Names);
        Assert.DoesNotContain("Delete", actions.Names);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(false, "lost")]
    [InlineData(true, "lost")]
    [InlineData(false, "reply")]
    [InlineData(true, "reply")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    public void No_recovery_attempt_after_losing_the_parent_or_cancelling(bool share, string fault)
    {
        var count = new Faulty(Disk(share), new MemoryJournal());
        Assert.Equal(Outcome.Done, Create(new FileOperations(count, count)).Outcome);
        var check = count.Names.IndexOf("CreateFolder") + 2;
        Assert.True(check > 1);
        Assert.Equal("Stamp", count.Names[check - 1]);
        var disk = Disk(share);
        var journal = new MemoryJournal();
        var broken = new Faulty(disk, journal, check, fault switch
        {
            "lost" => Fault.Lost,
            "reply" => Fault.LostAfter,
            _ => Fault.Refused,
        });
        var engine = new FileOperations(broken, broken);
        using var stop = new CancellationTokenSource();
        FakeFiles.Node? made = null;
        broken.Meanwhile = at =>
        {
            if (at != check) return;
            made = disk.Find(Path);
            if (fault == "cancel") stop.Cancel();
        };
        var result = Assert.Single(engine.Execute(engine.Prepare(Request, default), Nothing, null, stop.Token).Items);
        Assert.NotNull(made);
        Assert.Equal(Outcome.Unknown, result.Outcome);
        Assert.Equal(fault == "cancel" ? Reason.SystemError : Reason.ConnectionLost, result.Reason);
        Assert.Equal(Path, result.Retention?.OriginalPath);
        Assert.Null(result.Retention?.ProposedPath);
        Assert.Null(result.Retention?.Restore);
        Assert.Same(made, disk.Find(Path));
        Assert.Equal(check, broken.Calls);
        Assert.Equal(JournalStep.Intended, Assert.Single(journal.Records).Step);
        Assert.DoesNotContain("Delete", broken.Names);
        Assert.DoesNotContain("Rename", broken.Names);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_call_in_recovery_preserves_the_only_directory(bool share)
    {
        var counted = new Faulty(Disk(share), new MemoryJournal()) { RefuseCreatedCheck = true };
        var normal = Create(new FileOperations(counted, counted));
        Assert.True(counted.RefusedCreatedCheck);
        Assert.NotNull(normal.Retention?.Location);
        var start = counted.Names.IndexOf("CreateFolder") + 3;
        Assert.True(start > 2 && start < counted.Calls);
        foreach (var fault in Enum.GetValues<Fault>())
        {
            if (!share && fault is Fault.OtherAfter or Fault.TakenAfter) continue;
            for (var at = start; at <= counted.Calls; at++)
            {
                var disk = Disk(share);
                var journal = new MemoryJournal();
                var broken = new Faulty(disk, journal, at, fault) { RefuseCreatedCheck = true };
                FakeFiles.Node? created = null;
                broken.Meanwhile = n =>
                {
                    if (n == start - 1) created = disk.Find(Path);
                };
                ItemResult? result = null;
                try { result = Create(new FileOperations(broken, broken)); }
                catch (Crash) { }
                Assert.True(broken.RefusedCreatedCheck && broken.Calls >= at, $"{at}: {fault}");
                Assert.NotNull(created);
                Assert.Equal(0, disk.OpenHandles);
                Assert.DoesNotContain("Delete", broken.Names);
                Assert.Same(created, disk.Find(created.Path));
                Assert.Same(disk.Find(Parent), created.Parent);
                var rest = disk.Snapshot();
                Assert.True(rest.Remove(created.Path));
                Assert.Equal(Disk(share).Snapshot(), rest);
                var moved = created.Path != Path;
                if (moved)
                {
                    var intent = Assert.Single(journal.Records, r => r.Step == JournalStep.Retaining);
                    Assert.True(intent.RetainsFolder && intent.SameVolume && !intent.DidReplace);
                    Assert.Equal(created.Id, (ulong)intent.Source.Id.File);
                    Assert.Equal(created.Name, intent.TargetName);
                }
                if (broken.Crashed) continue;
                Assert.NotNull(result);
                Assert.Equal(Reason.SystemError, result.Reason);
                Assert.Equal(5, result.WindowsError);
                if (result.Outcome == Outcome.Unknown) Assert.Null(result.Retention?.Restore);
                else
                {
                    Assert.True(moved && result.Outcome == Outcome.Failed);
                    Assert.Equal(created.Path, result.Retention?.Location);
                }
                if (fault != Fault.FilesLostFrom && broken.Names[at - 1].StartsWith("Journal", StringComparison.Ordinal))
                    Assert.True(result.NotRecorded);
            }
        }
    }
}

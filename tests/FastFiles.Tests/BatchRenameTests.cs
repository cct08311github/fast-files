using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class BatchRenameTests
{
    private const string Root = @"C:\grove";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _log = new();
    private readonly FileOperations _ops;
    private readonly RenamePair[] _pairs = [new("oak", "OAK"), new("ash", "青松"), new("fir", "pine")];
    private readonly FakeFiles.Node _a, _b, _c;

    public BatchRenameTests()
    {
        _disk.AddFolder(@"C:\", "grove");
        _a = _disk.AddFile(Root, "oak", "a");
        _b = _disk.AddFile(Root, "ash", "b");
        _c = _disk.AddFile(Root, "fir", "c");
        _c.Streams[":leaf:$DATA"] = [1, 2, 3];
        _ops = new(_disk, _log);
    }

    private Selection Selection() => _disk.Choose(Root, "oak", "ash", "fir");
    private OperationPlan Plan(FileOperations? engine = null) =>
        (engine ?? _ops).PrepareBatchRename(Selection(), _pairs, default);

    private static Answers Confirm(OperationPlan plan) => Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());
    private OperationResult Execute(OperationPlan plan) => _ops.Execute(plan, Confirm(plan), null, default);

    private void Refused(OperationPlan plan, Reason why)
    {
        var unchanged = _disk.Snapshot();
        Assert.NotEmpty(plan.Items);
        Assert.All(plan.Items, item => Assert.Equal(why, item.Refused));
        var result = Execute(plan);
        Assert.Equal(plan.Items.Count, result.Items.Count);
        Assert.All(result.Items, i => Assert.Equal((Outcome.Refused, why), (i.Outcome, i.Reason)));
        Assert.Empty(_log.Records);
        Assert.Equal(unchanged, _disk.Snapshot());
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void Exact_pairs_are_frozen_and_each_completed_item_uses_the_original_journal_and_undo()
    {
        var before = _disk.Snapshot();
        var selection = Selection();
        var plan = _ops.PrepareBatchRename(selection, _pairs, default);
        Assert.Same(selection, plan.Request.Items);
        Assert.Equal(3, plan.Files);
        Assert.Equal(0, plan.Bytes);
        Assert.All(plan.Items, i => Assert.Equal(1, i.Source.Size));
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Empty(_log.Records);
        Assert.Equal(before, _disk.Snapshot());
        _pairs[1] = new("ash", "unconfirmed");
        Assert.Equal(["oak", "ash", "fir"], plan.Items.Select(i => i.RelativePath).ToArray());
        Assert.Equal(["OAK", "青松", "pine"], plan.Items.Select(i => i.RenameTo).ToArray());
        var history = new UndoHistory();
        Assert.True(history.Begin(plan));
        var result = Execute(plan);
        Assert.True(history.Finish(plan, result));
        Assert.Equal(("OAK", "青松", "pine"), (_a.Name, _b.Name, _c.Name));
        Assert.All(result.Items, i =>
        {
            Assert.Equal((Outcome.Done, Reason.None), (i.Outcome, i.Reason));
            Assert.Equal(plan.Items[i.Number].RenameTo, i.AlternateName);
            Assert.NotNull(i.Undo);
            Assert.Equal(i.AlternateName, i.Undo.TargetName);
            var log = _log.Records.Where(r => r.Number == i.Number).ToArray();
            Assert.Equal([JournalStep.Intended, JournalStep.Committed, JournalStep.Finished], log.Select(r => r.Step).ToArray());
            Assert.All(log, r =>
            {
                Assert.Equal((plan.Id, i.Undo.SourceName, i.Undo.TargetName), (r.Operation, r.SourceName, r.TargetName));
                Assert.Equal(plan.Items[i.Number].Source, r.Source);
                Assert.False(r.DidReplace);
                Assert.Null(r.TempName);
                Assert.Equal(log[0].Attempt, r.Attempt);
            });
        });
        Assert.Equal(3, _log.Records.Select(r => r.Attempt).Distinct().Count());
        Assert.Equal(3, history.CompletedCount);
        foreach (var row in history.Batch.Reverse())
        {
            var attempt = history.Take(row);
            Assert.NotNull(attempt);
            var back = _ops.Undo(attempt.Record, default);
            Assert.Equal(Outcome.Done, Assert.Single(back.Items).Outcome);
            Assert.True(history.Finish(attempt, back));
            Assert.Equal(Outcome.Refused, Assert.Single(_ops.Undo(attempt.Record, default).Items).Outcome);
        }
        Assert.Equal(before, _disk.Snapshot());
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("wrong source", Reason.SourceChanged)]
    [InlineData("repeated source", Reason.SourceChanged)]
    [InlineData("unselected", Reason.SourceChanged)]
    [InlineData("reordered", Reason.SourceChanged)]
    [InlineData("missing", Reason.NothingSelected)]
    [InlineData("extra", Reason.NothingSelected)]
    [InlineData("exact duplicate", Reason.NameTaken)]
    [InlineData("case duplicate", Reason.NameTaken)]
    [InlineData("chain", Reason.NameTaken)]
    [InlineData("reverse chain", Reason.NameTaken)]
    [InlineData("cycle", Reason.NameTaken)]
    [InlineData("unchanged", Reason.InvalidName)]
    [InlineData("occupied", Reason.NameTaken)]
    public void One_ambiguous_mapping_refuses_every_row(string problem, Reason why)
    {
        var map = _pairs;
        switch (problem)
        {
            case "wrong source": map[2] = new("FIR", "pine"); break;
            case "repeated source": map[2] = new("ash", "pine"); break;
            case "unselected": _disk.AddFile(Root, "leaf"); map[2] = new("leaf", "pine"); break;
            case "reordered": (map[0], map[2]) = (map[2], map[0]); break;
            case "missing": map = map[..2]; break;
            case "extra": map = [.. map, new("tree", "wood")]; break;
            case "exact duplicate": map[1] = new("ash", "pine"); break;
            case "case duplicate": map[1] = new("ash", "PINE"); break;
            case "chain": map[1] = new("ash", "FIR"); break;
            case "reverse chain": map[2] = new("fir", "ASH"); break;
            case "cycle": map[1] = new("ash", "fir"); map[2] = new("fir", "ash"); break;
            case "unchanged": map[2] = new("fir", "fir"); break;
            case "occupied": _disk.AddFile(Root, "PINE"); break;
        }
        Refused(_ops.PrepareBatchRename(Selection(), map, default), why);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("..")]
    [InlineData(@"..\elm")]
    [InlineData("NUL.bin")]
    [InlineData("leaf:twig")]
    [InlineData("leaf.")]
    [InlineData("tree ")]
    [InlineData("pine.ExE")]
    [InlineData("pine.txt.cmd")]
    [InlineData("a\u202eb")]
    public void Invalid_target_never_reaches_the_disk(string? name)
    {
        _pairs[2] = new("fir", name!);
        Refused(Plan(), Reason.InvalidName);
    }

    [Fact]
    public void Empty_or_single_selection_is_refused_without_touching_the_folder()
    {
        var empty = FastFiles.Core.Operations.Selection.From(_disk.List(Root), [], out var why);
        Assert.Null(empty);
        Assert.Equal(Reason.NothingSelected, why);
        Refused(_ops.PrepareBatchRename(empty!, [], default), why);
        Refused(_ops.PrepareBatchRename(_disk.Choose(Root, "oak"), _pairs[..1], default), why);
        Assert.Equal(0, _disk.RenameFolderCalls);
    }

    [Theory]
    [InlineData(@"C:\missing", false)]
    [InlineData(@"C:\grove\oak", false)]
    [InlineData(Root, true)]
    public void A_folder_never_entered_has_no_cleanup_or_restore_fault(string path, bool cancel)
    {
        _disk.FailRenameCleanup = _disk.FailRenameRestore = true;
        var result = _disk.WithRenameFolder<object>(path, new(cancel), _ => throw new InvalidOperationException(), out var restored);
        Assert.Null(result);
        Assert.True(restored);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("Refused")]
    [InlineData("CrashBefore")]
    [InlineData("CrashAfter")]
    public void A_failed_folder_acquisition_does_not_start_a_scan_or_write(string problem)
    {
        var failure = Enum.Parse<Fault>(problem);
        var fault = new Faulty(_disk, _log, 1, failure);
        var engine = new FileOperations(fault, _log);
        var plan = Plan(engine);
        var why = failure == Fault.Refused ? Reason.NotSupported : Reason.SystemError;
        Assert.All(engine.Execute(plan, Confirm(plan), null, default).Items,
            item => Assert.Equal((Outcome.Refused, why), (item.Outcome, item.Reason)));
        Assert.Equal("WithRenameFolder", Assert.Single(fault.Names));
        Assert.Equal(0, _disk.RenameFolderCalls);
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Losing_access_to_the_folder_after_confirmation_cannot_start_a_change(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var fault = new Faulty(_disk, _log);
        var engine = new FileOperations(fault, fault);
        var plan = Plan(engine);
        Assert.All(plan.Items, i => Assert.Equal(Reason.None, i.Refused));
        var answer = Confirm(plan);
        if (!cancel) FakeFiles.Remove(_disk.Find(Root)!);
        var before = _disk.Snapshot();
        var calls = fault.Calls;
        fault.Meanwhile = _ => { if (cancel) stop.Cancel(); };
        var result = engine.Execute(plan, answer, null, stop.Token);
        var expected = cancel ? (Outcome.Cancelled, Reason.Cancelled) : (Outcome.Refused, Reason.SourceChanged);
        Assert.All(result.Items, item => Assert.Equal(expected, (item.Outcome, item.Reason)));
        Assert.Equal(calls + 1, fault.Calls);
        Assert.Equal("WithRenameFolder", fault.Names[^1]);
        Assert.Equal(2, _disk.RenameFolderCalls);
        Assert.All(engine.Execute(plan, answer, null, default).Items, i => Assert.Equal(Reason.NotConfirmed, i.Reason));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void A_verified_move_undo_is_not_a_batch_and_still_requires_its_own_confirmation()
    {
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "garden");
        var request = new OperationRequest(OperationKind.Move, _disk.Choose(Root, "oak"), @"D:\garden", null);
        var move = _ops.PrepareVerifiedMove(request, default);
        var undo = Assert.Single(Execute(move).Items).Undo;
        Assert.NotNull(undo);
        var selection = FastFiles.Core.Operations.Selection.ForVerifiedUndo(undo);
        var before = _log.Records.Count;
        var plan = _ops.PrepareBatchRename(selection, [new("oak", "maple")], default);
        Assert.Equal(Reason.NotSupported, Assert.Single(Execute(plan).Items).Reason);
        Assert.Equal(before, _log.Records.Count);
        Assert.Equal(0, _disk.RenameFolderCalls);
        Assert.Equal(Outcome.Done, Assert.Single(_ops.Undo(undo, default).Items).Outcome);
        Assert.NotNull(_disk.Find(Root + @"\oak"));
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void A_program_can_stay_a_program()
    {
        var app = _disk.AddFile(Root, "willow.exe", "seed");
        var plan = _ops.PrepareBatchRename(_disk.Choose(Root, "willow.exe", "ash"),
            [new("willow.exe", "elm.EXE"), _pairs[1]], default);
        Assert.All(Execute(plan).Items, item => Assert.Equal(Outcome.Done, item.Outcome));
        Assert.Equal("elm.EXE", app.Name);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_restore_during_planning_is_reported_even_when_scan_refuses(bool occupied)
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new DiagnosticEvents(() => { attempted.TrySetResult(); throw new IOException(); });
        var engine = new FileOperations(_disk, _log, reports: reports);
        if (occupied) _disk.AddFile(Root, "pine");
        _disk.FailRenameRestore = true;
        var plan = Plan(engine);
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var why = occupied ? Reason.NameTaken : Reason.NotSupported;
        Assert.All(plan.Items, i => Assert.Equal(why, i.Refused));
        Assert.All(engine.Execute(plan, Confirm(plan), null, default).Items, i => Assert.Equal(why, i.Reason));
        Assert.Equal(1, _disk.RenameFolderCalls);
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task A_worker_fault_does_not_hide_refusals_or_completed_rows(bool occupied, bool cleanup, bool restore)
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new DiagnosticEvents(() => { attempted.TrySetResult(); throw new IOException(); });
        var engine = new FileOperations(_disk, _log, reports: reports);
        var plan = Plan(engine);
        if (occupied) _disk.AddFile(Root, "pine");
        _disk.FailRenameRestore = restore;
        _disk.FailRenameCleanup = cleanup;
        var answers = Confirm(plan);
        var result = engine.Execute(plan, answers, null, default);
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(restore, result.WorkerRestoreFailed);
        Assert.Equal(3, result.Items.Count);
        if (occupied)
        {
            Assert.All(result.Items, i => Assert.Equal((Outcome.Refused, Reason.NameTaken), (i.Outcome, i.Reason)));
            Assert.Empty(_log.Records);
            Assert.Equal(("oak", "ash", "fir"), (_a.Name, _b.Name, _c.Name));
        }
        else
        {
            Assert.All(result.Items, i => { Assert.Equal(Outcome.Done, i.Outcome); Assert.NotNull(i.Undo); });
            Assert.Equal(("OAK", "青松", "pine"), (_a.Name, _b.Name, _c.Name));
            Assert.Equal(9, _log.Records.Count);
        }
        Assert.All(engine.Execute(plan, answers, null, default).Items, i => Assert.Equal(Reason.NotConfirmed, i.Reason));
        Assert.Equal(2, _disk.RenameFolderCalls);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_setup_failure_keeps_all_sources_and_reports_a_local_error(bool duringPlanning)
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new DiagnosticEvents(() => { attempted.TrySetResult(); throw new IOException(); });
        var engine = new FileOperations(_disk, _log, reports: reports);
        var before = _disk.Snapshot();
        _disk.FailRenameSetup = duringPlanning;
        var plan = Plan(engine);
        Assert.All(plan.Items, i => Assert.Equal(duringPlanning ? Reason.SystemError : Reason.None, i.Refused));
        _disk.FailRenameSetup = true;
        var result = engine.Execute(plan, Confirm(plan), null, default);
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(result.WorkerRestoreFailed);
        Assert.Equal(3, result.Items.Count);
        Assert.All(result.Items, item => Assert.Equal((Outcome.Refused, Reason.SystemError), (item.Outcome, item.Reason)));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void A_progress_listener_that_throws_after_the_first_rename_cannot_lose_an_undo()
    {
        var plan = Plan();
        var numbers = new List<int>();
        var result = _ops.Execute(plan, Confirm(plan), new Progress(p =>
        {
            numbers.Add(p.Number);
            throw new IOException();
        }), default);
        Assert.Equal([0, 1, 2], numbers);
        Assert.Equal(3, result.Items.Count);
        foreach (var item in result.Items.Reverse())
        {
            Assert.Equal(Outcome.Done, item.Outcome);
            Assert.NotNull(item.Undo);
            Assert.Equal(Outcome.Done, Assert.Single(_ops.Undo(item.Undo, default).Items).Outcome);
        }
        Assert.Equal(("oak", "ash", "fir"), (_a.Name, _b.Name, _c.Name));
        Assert.Equal(18, _log.Records.Count);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void Exactly_the_batch_limit_can_be_planned_executed_and_released()
    {
        Assert.Equal(1024, FileOperations.BatchRenameLimit);
        var names = Enumerable.Range(0, 1024).Select(i => $"twig-{i}").ToArray();
        var nodes = names.Select(n => _disk.AddFile(Root, n)).ToArray();
        var pairs = names.Select(n => new RenamePair(n, n + "-new")).ToArray();
        var plan = _ops.PrepareBatchRename(_disk.Choose(Root, names), pairs, default);
        Assert.Equal(1024, plan.Items.Count);
        Assert.All(plan.Items, item => Assert.Equal(Reason.None, item.Refused));
        Assert.Equal(0, _disk.OpenHandles);
        var result = Execute(plan);
        Assert.Equal(1024, result.Items.Count);
        Assert.All(result.Items, (item, i) =>
        {
            Assert.Equal((i, Outcome.Done, Reason.None), (item.Number, item.Outcome, item.Reason));
            Assert.NotNull(item.Undo);
            Assert.Equal(pairs[i].TargetName, nodes[i].Name);
        });
        Assert.Equal(3072, _log.Records.Count);
        Assert.Equal(0, _disk.OpenHandles);
    }

    private sealed class Progress(Action<OperationProgress> report) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => report(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Progress_counts_each_finished_row_once_and_no_skipped_rows(bool interfere)
    {
        var plan = Plan();
        var updates = new List<OperationProgress>();
        var progress = new Progress(value =>
        {
            updates.Add(value);
            if (interfere && value.Number == 0) _disk.AddFile(Root, "青松");
        });
        var result = _ops.Execute(plan, Confirm(plan), progress, default);
        Assert.Equal([0, 1, 2], updates.Select(u => u.Number).ToArray());
        Assert.Equal(new long[] { 1, interfere ? 1 : 2, interfere ? 1 : 3 }, updates.Select(u => u.Files).ToArray());
        Assert.Equal(result.Items.Count(i => i.Outcome == Outcome.Done), updates[^1].Files);
        if (interfere) Assert.Equal(Outcome.Skipped, result.Items[^1].Outcome);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void Over_the_handle_limit_or_an_incomplete_read_cannot_be_used()
    {
        var listing = _disk.List(Root);
        var partial = Listing.Create(listing.Entries, default, true, problem: "busy", folder: Root);
        var selected = FastFiles.Core.Operations.Selection.From(partial,
            _pairs.Select(p => Enumerable.Range(0, partial.Count).First(i => partial[i].Name == p.SourceName)), out _);
        Assert.NotNull(selected);
        Refused(_ops.PrepareBatchRename(selected, _pairs, default), Reason.IncompleteListing);
        var names = Enumerable.Range(0, 1025).Select(i => $"twig-{i}").ToArray();
        foreach (var name in names) _disk.AddFile(Root, name);
        var big = _disk.Choose(Root, names);
        Refused(_ops.PrepareBatchRename(big, names.Select(n => new RenamePair(n, n + "-new")).ToArray(), default),
            Reason.NotSupported);
    }

    [Theory]
    [InlineData("case twin", Reason.CaseTwin)]
    [InlineData("hard link", Reason.NotSupported)]
    [InlineData("link", Reason.NotSupported)]
    [InlineData("offline", Reason.NotSupported)]
    [InlineData("directory", Reason.NotSupported)]
    [InlineData("server", Reason.NotSupported)]
    [InlineData("other volume type", Reason.NotSupported)]
    [InlineData("no identity", Reason.UnknownIdentity)]
    [InlineData("no creation time", Reason.NoValidTime)]
    [InlineData("no change time", Reason.NoValidTime)]
    [InlineData("normalized", Reason.SourceChanged)]
    public void Unprovable_sources_are_refused_as_a_whole(string problem, Reason why)
    {
        switch (problem)
        {
            case "case twin": _disk.AddFile(Root, "OAK"); break;
            case "hard link": _disk.HardLink(Root, "elm", _c); break;
            case "link": _c.Attributes |= FileAttributes.ReparsePoint; _c.Tag = 0xA000000C; break;
            case "offline": _c.Attributes |= FileAttributes.Offline; break;
            case "directory": _c.Attributes = FileAttributes.Directory; break;
            case "server": _disk.MakeServer(); break;
            case "other volume type": _c.Volume.FileSystem = "exFAT"; break;
            case "no identity": _c.Id = 0; break;
            case "no creation time": _c.Created = 0; break;
            case "no change time": _c.Changed = 0; break;
            case "normalized": _disk.NormalizedName = Root + @"\OAK"; break;
        }
        Refused(Plan(), why);
    }

    [Fact]
    public void Creation_time_is_checked_at_planning_for_the_exact_selection()
    {
        var selected = Selection();
        _c.Created++;
        Refused(_ops.PrepareBatchRename(selected, _pairs, default), Reason.SourceChanged);
    }

    [Theory]
    [InlineData("case")]
    [InlineData("identity")]
    [InlineData("replaced")]
    [InlineData("created")]
    [InlineData("changed")]
    [InlineData("attributes")]
    [InlineData("modified")]
    [InlineData("links")]
    [InlineData("folder")]
    [InlineData("collision")]
    [InlineData("case collision")]
    [InlineData("new source twin")]
    public void A_late_change_to_the_last_row_stops_the_whole_batch_before_intent(string change)
    {
        var plan = Plan();
        Assert.All(plan.Items, i => Assert.Equal(Reason.None, i.Refused));
        switch (change)
        {
            case "case": _c.Name = "FIR"; break;
            case "identity": _c.Id++; break;
            case "replaced":
                FakeFiles.Remove(_c);
                var other = _disk.AddFile(Root, "fir", "x");
                (other.Created, other.Modified, other.Changed) = (_c.Created, _c.Modified, _c.Changed);
                break;
            case "created": _c.Created++; break;
            case "changed": _c.Changed++; break;
            case "attributes": _c.Attributes |= FileAttributes.Hidden; break;
            case "modified": _c.Modified++; break;
            case "links": _disk.HardLink(Root, "elm", _c); break;
            case "folder": _disk.Find(Root)!.Id++; break;
            case "collision": _disk.AddFile(Root, "pine"); break;
            case "case collision": _disk.AddFile(Root, "OAK"); break;
            case "new source twin": _disk.AddFile(Root, "FIR"); break;
        }
        var before = _disk.Snapshot();
        var result = Execute(plan);
        Assert.All(result.Items, i => Assert.Equal(Outcome.Refused, i.Outcome));
        Assert.Empty(_log.Records);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void Only_the_issuing_engine_and_first_bound_answer_can_run_once()
    {
        var selection = Selection();
        var plan = _ops.PrepareBatchRename(selection, _pairs, default);
        var bare = new Answers(new Dictionary<int, ConflictChoice>());
        void Denied(OperationResult result) =>
            Assert.All(result.Items, i => Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (i.Outcome, i.Reason)));
        Denied(_ops.Execute(plan, bare, null, default));
        var yes = Confirm(plan);
        var another = new FileOperations(_disk, _log);
        Denied(another.Execute(plan, yes, null, default));
        Denied(_ops.Execute(plan with { }, yes, null, default));
        Denied(_ops.Execute(plan with { Items = [plan.Items[0] with { RenameTo = "other" }] }, yes, null, default));
        Denied(_ops.Execute(plan, yes with { }, null, default));
        Denied(_ops.Execute(plan, Confirm(plan), null, default));
        Denied(_ops.Execute(Plan(), yes, null, default));
        Assert.Empty(_log.Records);
        Assert.All(_ops.Execute(plan, yes, null, default).Items, i => Assert.Equal(Outcome.Done, i.Outcome));
        Denied(_ops.Execute(plan, yes, null, default));
        Assert.Equal(9, _log.Records.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_different_folder_scope_cannot_hide_a_refused_directory_scan(bool execution)
    {
        int scan;
        {
            var probe = new Faulty(_disk, _log);
            var observed = Plan(new FileOperations(probe, probe));
            Assert.All(observed.Items, row => Assert.Equal(Reason.None, row.Refused));
            scan = probe.Names.IndexOf("ScanRenameNames") + 1;
            Assert.True(scan > 0);
            if (execution) scan += probe.Calls;
        }

        // A real scoped view is distinct. Observe the calls that make it through the outer fault injector.
        var view = new Faulty(_disk, _log);
        _disk.RenameScope = view;
        var fault = new Faulty(_disk, _log, scan, Fault.Refused);
        var engine = new FileOperations(fault, fault);
        var plan = Plan(engine);
        var expected = execution ? Reason.None : Reason.IncompleteListing;
        Assert.All(plan.Items, row => Assert.Equal(expected, row.Refused));
        var result = engine.Execute(plan, Confirm(plan), null, default);
        Assert.Equal(3, result.Items.Count);
        Assert.All(result.Items, row =>
            Assert.Equal((Outcome.Refused, Reason.IncompleteListing), (row.Outcome, row.Reason)));
        Assert.Equal("ScanRenameNames", fault.Names[scan - 1]);
        Assert.Equal(execution ? 1 : 0, view.Names.Count(n => n == "ScanRenameNames"));
        Assert.Contains("Stamp", view.Names);
        Assert.Equal(("oak", "ash", "fir"), (_a.Name, _b.Name, _c.Name));
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void Conflict_decisions_and_the_single_name_route_cannot_authorize_a_batch()
    {
        var plan = Plan();
        var answer = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [1] = ConflictChoice.Overwrite });
        Assert.All(_ops.Execute(plan, answer, null, default).Items, i => Assert.Equal(Reason.NotConfirmed, i.Reason));
        var direct = _ops.Prepare(plan.Request with { NewName = "other" }, default);
        Assert.All(Execute(direct).Items, i => Assert.Equal(Outcome.Refused, i.Outcome));
        Assert.Empty(_log.Records);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_last_page_must_be_checked_for_case_twins_in_both_phases(bool duringPlanning)
    {
        var fault = new Faulty(_disk, _log);
        var engine = new FileOperations(fault, fault);
        var listing = Selection();
        for (var i = 0; i < 800; i++) _disk.AddFile(Root, $"other-{i}");
        if (duringPlanning) _disk.AddFile(Root, "FIR");
        var plan = engine.PrepareBatchRename(listing, _pairs, default);
        if (!duringPlanning) _disk.AddFile(Root, "FIR");
        var result = engine.Execute(plan, Confirm(plan), null, default);
        Assert.All(result.Items, i => Assert.Equal((Outcome.Refused, Reason.CaseTwin), (i.Outcome, i.Reason)));
        Assert.Equal(duringPlanning ? 1 : 2, fault.Names.Count(n => n == "ScanRenameNames"));
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_or_cancelled_scan_never_writes_intent(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var fault = new Faulty(_disk, _log);
        var engine = new FileOperations(fault, fault);
        var plan = Plan(engine);
        fault.Meanwhile = _ =>
        {
            if (fault.Names[^1] != "ScanRenameNames") return;
            if (cancel) stop.Cancel();
            else throw new IOException();
        };
        var result = engine.Execute(plan, Confirm(plan), null, stop.Token);
        Assert.All(result.Items, i => Assert.Equal(cancel ? Outcome.Cancelled : Outcome.Refused, i.Outcome));
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cancellation_at_the_end_of_a_name_scan_does_not_report_success(bool empty)
    {
        using var stop = new CancellationTokenSource();
        var folder = empty ? _disk.AddFolder(Root, "empty").Path : Root;
        var names = new RenameNames(empty ? [] : [.. Plan().Items]);
        if (empty) stop.Cancel();
        else _disk.AfterRenameScan = stop.Cancel;
        Assert.True(_disk.HoldFolder(folder, out var held).Ok);
        Assert.NotNull(held);
        using (held) Assert.False(_disk.ScanRenameNames(held, names, stop.Token));
        Assert.True(stop.IsCancellationRequested);
        Assert.True(names.Complete);
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void A_stamp_change_during_enumeration_is_seen_before_the_first_intent()
    {
        var fault = new Faulty(_disk, _log);
        var engine = new FileOperations(fault, fault);
        var plan = Plan(engine);
        fault.Meanwhile = _ =>
        {
            if (fault.Names[^1] == "ScanRenameNames") _c.Changed++;
        };
        var result = engine.Execute(plan, Confirm(plan), null, default);
        Assert.All(result.Items, i => Assert.Equal((Outcome.Refused, Reason.SourceChanged), (i.Outcome, i.Reason)));
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    private sealed class Journal(Action<JournalRecord> write) : IOperationJournal
    {
        public void Write(JournalRecord record) => write(record);
    }

    [Theory]
    [InlineData("changed", Reason.SourceChanged)]
    [InlineData("case", Reason.SourceChanged)]
    [InlineData("collision", Reason.NameTaken)]
    [InlineData("cancel", Reason.Cancelled)]
    public void Recheck_after_intent_and_keep_the_completed_undo(string when, Reason reason)
    {
        using var stop = new CancellationTokenSource();
        var held = false;
        var engine = new FileOperations(_disk, new Journal(record =>
        {
            _log.Write(record);
            if (record is not { Number: 1, Step: JournalStep.Intended }) return;
            held = new[] { _a, _b, _c }.All(n => !_disk.MayWrite(n.Path) && !FakeFiles.Allows(n, FakeFiles.Right.Delete));
            switch (when)
            {
                case "changed": _b.Changed++; break;
                case "case": _b.Name = "ASH"; break;
                case "collision": _disk.AddFile(Root, "青松", "other"); break;
                case "cancel": stop.Cancel(); break;
            }
        }));
        var plan = Plan(engine);
        var history = new UndoHistory();
        Assert.True(history.Begin(plan));
        var answer = Confirm(plan);
        var result = engine.Execute(plan, answer, null, stop.Token);
        Assert.True(held);
        Assert.True(history.Finish(plan, result));
        Assert.Equal(Outcome.Done, result.Items[0].Outcome);
        Assert.Equal(reason, result.Items[1].Reason);
        var cancelled = reason == Reason.Cancelled;
        Assert.Equal(cancelled ? Outcome.Cancelled : Outcome.Refused, result.Items[1].Outcome);
        Assert.Equal(cancelled ? Outcome.Cancelled : Outcome.Skipped, result.Items[2].Outcome);
        Assert.Null(result.Items[1].Undo);
        Assert.Null(result.Items[2].Undo);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed],
            _log.Records.Where(r => r.Number == 1).Select(r => r.Step).ToArray());
        Assert.DoesNotContain(_log.Records, r => r.Number == 2);
        Assert.Equal("fir", _c.Name);
        if (when == "collision") Assert.Equal("other", _disk.Text(_disk.Find(Root + @"\青松")!));
        Assert.All(engine.Execute(plan, answer, null, default).Items, i => Assert.Equal(Reason.NotConfirmed, i.Reason));
        var undo = history.Take(Assert.Single(history.Batch));
        Assert.NotNull(undo);
        var back = engine.Undo(undo.Record, default);
        Assert.True(history.Finish(undo, back));
        Assert.Equal("oak", _a.Name);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(JournalStep.Intended, Outcome.Failed)]
    [InlineData(JournalStep.Committed, Outcome.Done)]
    [InlineData(JournalStep.Finished, Outcome.Done)]
    [InlineData(JournalStep.Failed, Outcome.Refused)]
    public void A_journal_fault_stops_the_batch_and_preserves_the_original_result(JournalStep step, Outcome outcome)
    {
        var engine = new FileOperations(_disk, new Journal(record =>
        {
            if (record.Number == 1 && record.Step == step) throw new IOException();
            if (record is { Number: 1, Step: JournalStep.Intended } && step == JournalStep.Failed) _b.Changed++;
            _log.Write(record);
        }));
        var plan = Plan(engine);
        var result = engine.Execute(plan, Confirm(plan), null, default);
        Assert.Equal(Outcome.Done, result.Items[0].Outcome);
        Assert.NotNull(result.Items[0].Undo);
        Assert.Equal(outcome, result.Items[1].Outcome);
        Assert.True(result.Items[1].NotRecorded);
        Assert.Equal(step == JournalStep.Failed ? Reason.SourceChanged : Reason.JournalFailed, result.Items[1].Reason);
        Assert.Equal(outcome == Outcome.Done, result.Items[1].Undo is not null);
        Assert.Equal(Outcome.Skipped, result.Items[2].Outcome);
        Assert.Equal(Reason.JournalFailed, result.Items[2].Reason);
        Assert.DoesNotContain(_log.Records, r => r.Number == 2);
        Assert.Equal(outcome == Outcome.Done ? "青松" : "ash", _b.Name);
        Assert.Equal("fir", _c.Name);
        Assert.Equal(0, _disk.OpenHandles);
    }

    private int RenameCall(int number)
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "grove");
        foreach (var pair in _pairs) disk.AddFile(Root, pair.SourceName);
        var fault = new Faulty(disk, new MemoryJournal());
        var engine = new FileOperations(fault, fault);
        var selection = disk.Choose(Root, "oak", "ash", "fir");
        var plan = engine.PrepareBatchRename(selection, _pairs, default);
        var result = engine.Execute(plan, Confirm(plan), null, default);
        Assert.All(result.Items, i => Assert.Equal(Outcome.Done, i.Outcome));
        return fault.Names.Select((call, i) => (call, i)).Where(t => t.call == "Rename").ElementAt(number).i + 1;
    }

    [Theory]
    [InlineData("Refused", 1, false, Outcome.Failed, false)]
    [InlineData("InUse", 1, false, Outcome.Refused, false)]
    [InlineData("Lost", 1, false, Outcome.Unknown, false)]
    [InlineData("CrashAfter", 1, false, Outcome.Unknown, true)]
    [InlineData("Refused", 1, true, Outcome.Unknown, true)]
    [InlineData("LostAfter", 0, false, Outcome.Unknown, true)]
    public void A_failed_or_uncertain_change_never_retries_or_starts_another_row(string failure, int number,
        bool after, Outcome expected, bool changed)
    {
        var fault = new Faulty(_disk, _log, RenameCall(number) + (after ? 1 : 0), Enum.Parse<Fault>(failure));
        var engine = new FileOperations(fault, fault);
        var plan = Plan(engine);
        var result = engine.Execute(plan, Confirm(plan), null, default);
        Assert.Equal(expected, result.Items[number].Outcome);
        Assert.Null(result.Items[number].Undo);
        Assert.All(result.Items.Take(number), i => Assert.NotNull(i.Undo));
        Assert.All(result.Items.Skip(number + 1), i => Assert.Equal(Outcome.Skipped, i.Outcome));
        Assert.DoesNotContain(_log.Records, r => r.Number > number);
        Assert.Equal(expected == Outcome.Unknown ? JournalStep.Intended : JournalStep.Failed, _log.Records[^1].Step);
        Assert.Equal(number + 1, fault.Names.Count(n => n == "Rename"));
        Assert.Equal(changed ? _pairs[number].TargetName : _pairs[number].SourceName, (number == 0 ? _a : _b).Name);
        Assert.Equal("fir", _c.Name);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void A_busy_last_file_stops_before_any_intent()
    {
        var plan = Plan();
        var before = _disk.Snapshot();
        using (var writer = new FakeFiles.Handle(_c, FakeFiles.Right.Write, FakeFiles.Right.All))
        {
            Assert.All(Execute(plan).Items, i => Assert.Equal(Reason.InUse, i.Reason));
            Assert.Empty(_log.Records);
            Assert.Equal(before, _disk.Snapshot());
        }
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void Cancellation_during_preflight_drops_every_handle_and_consumes_only_the_confirmed_attempt()
    {
        using var stop = new CancellationTokenSource();
        var fault = new Faulty(_disk, _log);
        var engine = new FileOperations(fault, fault);
        var plan = Plan(engine);
        var answer = Confirm(plan);
        fault.Meanwhile = _ =>
        {
            if (fault.Names[^1] == "Open ReadForMove") stop.Cancel();
        };
        var result = engine.Execute(plan, answer, null, stop.Token);
        Assert.All(result.Items, i => Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (i.Outcome, i.Reason)));
        Assert.All(engine.Execute(plan, answer, null, default).Items, i => Assert.Equal(Reason.NotConfirmed, i.Reason));
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Throws<OperationCanceledException>(() => engine.PrepareBatchRename(Selection(), _pairs, stop.Token));
    }

    [Fact]
    public async Task Concurrent_execution_consumes_one_confirmation_once()
    {
        var plan = Plan();
        var answer = Confirm(plan);
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => _ops.Execute(plan, answer, null, default))));
        Assert.Single(results, r => r.Items.All(i => i.Outcome == Outcome.Done));
        Assert.Equal(7, results.Count(r => r.Items.All(i => i.Reason == Reason.NotConfirmed)));
        Assert.Equal(9, _log.Records.Count);
        Assert.Equal(0, _disk.OpenHandles);
    }
}

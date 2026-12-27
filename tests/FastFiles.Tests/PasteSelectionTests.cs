using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class PasteSelectionTests
{
    private const string From = @"C:\orchard", To = @"C:\garden", First = "pear.txt", Last = "apple.txt";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly FileOperations _operations;
    private readonly Selection _items;
    private readonly FakeFiles.Node _parent, _last;

    public PasteSelectionTests()
    {
        _parent = _disk.AddFolder(@"C:\", "orchard");
        _disk.AddFolder(@"C:\", "garden");
        _disk.AddFile(From, First);
        _last = _disk.AddFile(From, Last, "green");
        _disk.AddFile(To, First);
        _items = _disk.Choose(From, First, Last);
        _operations = new FileOperations(_disk, _journal);
    }

    private FileOperations.PasteSelection Capture(OperationKind kind = OperationKind.Copy)
    {
        var saved = _operations.CapturePasteSelection(kind, _items, default, out var why);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(saved);
        Assert.Equal(kind, saved.Kind);
        Assert.Same(_items, saved.Items);
        Assert.Equal(0, _disk.OpenHandles);
        return saved;
    }

    private OperationPlan Plan(OperationKind kind = OperationKind.Copy, Selection? items = null) =>
        _operations.Prepare(new(kind, items ?? _items, To, null), default);

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void Checking_is_read_only_and_leaves_all_choices_to_the_caller(OperationKind kind)
    {
        var before = _disk.Snapshot();
        var saved = Capture(kind);
        var plan = Plan(kind);
        Assert.Equal(Reason.None, saved.Validate(plan, default));
        Assert.Equal(Reason.None, saved.Validate(Plan(kind), default));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);

        var dialog = _operations.DecideConflicts(plan);
        Assert.Equal(First, dialog.Current!.RelativePath);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Skip, false));
        var answer = dialog.Confirm(Confirmed.KeepsOldPermissions);
        var result = _operations.Execute(plan, answer, null, default);
        Assert.Equal(Outcome.Skipped, result.Items[0].Outcome);
        Assert.Equal(Outcome.Done, result.Items[1].Outcome);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void A_paste_needs_a_complete_selection_and_a_transfer_kind()
    {
        var incomplete = Listing.Create([], default, false, folder: From);
        var missing = Selection.From(incomplete, [0], out var why);
        Assert.Equal(Reason.IncompleteListing, why);
        var seen = new Faulty(_disk, _journal);
        var operations = new FileOperations(seen, seen);
        Assert.Null(operations.CapturePasteSelection(OperationKind.Copy, missing, default, out why));
        Assert.Equal(Reason.NothingSelected, why);
        Assert.Null(operations.CapturePasteSelection(OperationKind.Delete, _items, default, out why));
        Assert.Equal(Reason.NotSupported, why);
        Assert.Empty(seen.Names);
    }

    [Theory]
    [InlineData("parent id", Reason.UnknownIdentity)]
    [InlineData("file id", Reason.UnknownIdentity)]
    [InlineData("server", Reason.NotSupported)]
    [InlineData("server child", Reason.NotSupported)]
    [InlineData("case twin", Reason.CaseTwin)]
    [InlineData("missing", Reason.SourceChanged)]
    [InlineData("spelling", Reason.SourceChanged)]
    [InlineData("creation", Reason.SourceChanged)]
    [InlineData("attributes", Reason.SourceChanged)]
    [InlineData("time", Reason.NoValidTime)]
    public void No_partial_selection_when_a_source_is_in_doubt(string change, Reason expected)
    {
        var items = _items;
        switch (change)
        {
            case "parent id": _parent.Id = 0; break;
            case "file id": _last.Id = 0; break;
            case "server": _disk.MakeServer(From); break;
            case "server child": _disk.MakeServer(_last.Path); break;
            case "case twin":
                _disk.AddFile(From, "APPLE.txt");
                items = _disk.Choose(From, First, Last);
                break;
            case "missing": FakeFiles.Remove(_last); break;
            case "spelling": _last.Name = "APPLE.txt"; break;
            case "creation": _last.Created++; break;
            case "attributes": _last.Attributes |= FileAttributes.Hidden; break;
            case "time": _last.Changed = 0; break;
        }
        Assert.Null(_operations.CapturePasteSelection(OperationKind.Move, items, default, out var why));
        Assert.Equal(expected, why);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public void Only_the_same_selection_and_an_original_plan_for_the_same_action_match()
    {
        var saved = Capture();
        var plan = Plan();
        var rebuilt = new OperationPlan(plan.Id, plan.Request, plan.Items, plan.Files, plan.Bytes, plan.Warnings)
            { SourceFolder = plan.SourceFolder, TargetFolder = plan.TargetFolder };
        Assert.Equal(Reason.NotConfirmed, saved.Validate(rebuilt, default));
        Assert.Equal(Reason.NotConfirmed, saved.Validate(plan with { }, default));
        Assert.Equal(Reason.NotConfirmed, saved.Validate(Plan(OperationKind.Move), default));
        Assert.Equal(Reason.NotConfirmed, saved.Validate(Plan(items: _disk.Choose(From, First, Last)), default));
        Assert.Equal(Reason.None, saved.Validate(plan, default));
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(OperationKind.Copy, false)]
    [InlineData(OperationKind.Copy, true)]
    [InlineData(OperationKind.Move, false)]
    [InlineData(OperationKind.Move, true)]
    public void A_same_size_same_time_replacement_fails_even_after_planning(OperationKind kind, bool planned)
    {
        var saved = Capture(kind);
        var earlier = planned ? Plan(kind) : null;
        var times = (_parent.Modified, _parent.Changed);
        FakeFiles.Remove(_last);
        var other = _disk.AddFile(From, Last, "brown");
        (other.Created, other.Modified, other.Changed) = (_last.Created, _last.Modified, _last.Changed);
        (_parent.Modified, _parent.Changed) = times;
        var plan = earlier ?? Plan(kind);
        Assert.NotNull(plan.Items[0].Conflict);
        Assert.Equal(Reason.None, plan.Items[1].Refused);
        Assert.Equal(Reason.SourceChanged, saved.Validate(plan, default));
        Assert.Same(other, _disk.Find(other.Path));
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("parent server")]
    [InlineData("server")]
    [InlineData("attributes")]
    [InlineData("created")]
    [InlineData("changed")]
    [InlineData("links")]
    [InlineData("id")]
    public void The_plan_itself_must_match_even_if_the_original_is_back(string change)
    {
        var saved = Capture();
        var parentId = _parent.Id;
        var volume = _parent.Volume;
        var fileId = _last.Id;
        var original = (_last.Created, _last.Changed, _last.Attributes, _last.Links);
        switch (change)
        {
            case "parent": _parent.Id += 500; break;
            case "parent server": _disk.MakeServer(From); break;
            case "server": _disk.MakeServer(_last.Path); break;
            case "attributes": _last.Attributes |= FileAttributes.Hidden; break;
            case "created": _last.Created++; break;
            case "changed": _last.Changed++; break;
            case "links": _last.Body.Links++; break;
            case "id": _last.Id += 500; break;
        }
        var plan = Plan();
        Assert.All(plan.Items, item => Assert.Equal(Reason.None, item.Refused));
        _parent.Id = parentId;
        _parent.Body.Volume = _last.Body.Volume = _disk.Find(From + "\\" + First)!.Body.Volume = volume;
        _last.Id = fileId;
        (_last.Created, _last.Changed, _last.Attributes, _last.Body.Links) = original;
        Assert.Equal(Reason.SourceChanged, saved.Validate(plan, default));
        Assert.Equal(Reason.None, saved.Validate(Plan(), default));
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public async Task A_failed_diagnostic_does_not_change_the_refusal_or_leave_a_handle()
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new DiagnosticEvents(() =>
        {
            attempted.TrySetResult();
            throw new IOException("report unavailable");
        });
        var trace = new Faulty(_disk, _journal, 1, Fault.CrashAfter);
        var engine = new FileOperations(trace, trace, reports: reports);
        Assert.Null(engine.CapturePasteSelection(OperationKind.Move, _items, default, out var why));
        Assert.Equal(Reason.SystemError, why);
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void A_cross_volume_paste_accepts_only_the_requested_effect(OperationKind kind)
    {
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "seeds");
        var before = _disk.Snapshot();
        var saved = Capture(kind);
        var request = new OperationRequest(kind, _items, @"D:\seeds", null);
        var plan = kind == OperationKind.Move ? _operations.PrepareVerifiedMove(request, default)
            : _operations.Prepare(request, default);
        Assert.Equal(Reason.None, saved.Validate(plan, default));
        if (kind == OperationKind.Move)
            Assert.Equal(Reason.NotConfirmed, saved.Validate(_operations.PrepareCrossVolume(request, default), default));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_parent_must_still_match_after_the_last_child(bool validating)
    {
        var trace = new Faulty(_disk, _journal);
        var engine = new FileOperations(trace, trace);
        var plan = Plan();
        var saved = engine.CapturePasteSelection(OperationKind.Copy, _items, default, out _);
        Assert.NotNull(saved);
        trace.Names.Clear();
        var changed = false;
        trace.Meanwhile = _ =>
        {
            if (trace.Names[^1] != "FinalPath" || trace.Names.Count(n => n == "Open Look") != 2) return;
            changed = true;
            _parent.Changed++;
        };
        if (validating) Assert.Equal(Reason.SourceChanged, saved.Validate(plan, default));
        else
        {
            Assert.Null(engine.CapturePasteSelection(OperationKind.Copy, _items, default, out var why));
            Assert.Equal(Reason.SourceChanged, why);
        }
        Assert.True(changed);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.Empty(_journal.Records);
    }

    [Fact]
    public void A_stale_plan_never_inspects_children_of_a_changed_parent()
    {
        var trace = new Faulty(_disk, _journal);
        var engine = new FileOperations(trace, trace);
        var saved = engine.CapturePasteSelection(OperationKind.Copy, _items, default, out _);
        Assert.NotNull(saved);
        var plan = Plan();
        trace.Names.Clear();
        _parent.Id += 500;
        Assert.Equal(Reason.SourceChanged, saved.Validate(plan, default));
        Assert.DoesNotContain("Open Look", trace.Names);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void One_refusal_stops_the_batch_before_asking_about_an_earlier_conflict()
    {
        var saved = Capture();
        FakeFiles.Remove(_last);
        var plan = Plan();
        Assert.NotNull(plan.Items[0].Conflict);
        Assert.Equal(Reason.SourceChanged, plan.Items[1].Refused);
        Assert.Equal(Reason.SourceChanged, saved.Validate(plan, default));
        Assert.Empty(_journal.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void A_moved_folder_and_its_parent_both_need_their_full_stamp()
    {
        var folder = _disk.AddFolder(From, "seeds");
        var items = _disk.Choose(From, folder.Name);
        var saved = _operations.CapturePasteSelection(OperationKind.Move, items, default, out var why);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(saved);
        var plan = Plan(OperationKind.Move, items);
        Assert.Equal(Reason.None, saved.Validate(plan, default));
        folder.Changed++;
        Assert.Equal(Reason.SourceChanged, saved.Validate(plan, default));
        folder.Changed--;
        _parent.Changed++;
        Assert.Equal(Reason.SourceChanged, saved.Validate(plan, default));
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_failed_or_cancelled_read_releases_the_folder_and_items(bool validating)
    {
        var plan = Plan();
        var before = _disk.Snapshot();
        var trace = new Faulty(_disk, _journal);
        Reason Check(Faulty files, CancellationToken stop)
        {
            var engine = new FileOperations(files, files);
            var saved = engine.CapturePasteSelection(OperationKind.Copy, _items, validating ? default : stop, out var why);
            if (!validating) return why;
            Assert.NotNull(saved);
            return saved.Validate(plan, stop);
        }

        Assert.Equal(Reason.None, Check(trace, default));
        var start = 0;
        if (validating)
        {
            var capture = new Faulty(_disk, _journal);
            Assert.NotNull(new FileOperations(capture, capture).CapturePasteSelection(OperationKind.Copy, _items, default, out _));
            start = capture.Calls;
        }
        Assert.True(start < trace.Calls);
        Assert.All(trace.Names, name => Assert.Contains(name, new[] { "HoldFolder", "Open Look", "Stamp", "FinalPath" }));
        for (var at = start; at <= trace.Calls; at++)
        {
            using var cancel = new CancellationTokenSource();
            if (at == start) cancel.Cancel();
            var interrupted = new Faulty(_disk, _journal) { Meanwhile = n => { if (n == at) cancel.Cancel(); } };
            Assert.Throws<OperationCanceledException>(() => Check(interrupted, cancel.Token));
            Assert.Equal(0, _disk.OpenHandles);
            if (at == start) continue;
            Assert.Equal(Reason.ConnectionLost, Check(new Faulty(_disk, _journal, at, Fault.LostAfter), default));
            Assert.Equal(0, _disk.OpenHandles);
            Assert.Equal(Reason.SystemError, Check(new Faulty(_disk, _journal, at, Fault.CrashAfter), default));
            Assert.Equal(0, _disk.OpenHandles);
        }
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_journal.Records);
    }
}

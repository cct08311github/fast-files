using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class TransferAnswerTests
{
    private const string From = @"C:\willow", To = @"C:\maple";
    private const string Name = "elm.txt";

    private static (FileOperations Engine, OperationPlan Plan, FakeFiles Disk) First()
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "willow");
        disk.AddFolder(@"C:\", "maple");
        disk.AddFile(From, Name, "leaf").Streams[":bud:$DATA"] = [5, 4];
        disk.AddFile(To, Name, "stem");
        var engine = new FileOperations(disk, new MemoryJournal());
        var plan = engine.Prepare(new(OperationKind.Copy, disk.Choose(From, Name), To, null), default);
        Assert.NotNull(Assert.Single(plan.Items).Conflict);
        return (engine, plan, disk);
    }

    [Fact]
    public void A_planned_conflict_cannot_be_swapped_for_an_unrelated_stamp()
    {
        var (_, plan, _) = First();
        var items = Assert.IsAssignableFrom<IList<PlannedItem>>(plan.Items);
        var first = items[0];
        Assert.Throws<NotSupportedException>(() => items[0] = first with { Conflict = null });
        Assert.Same(first, plan.Items[0]);
        Assert.Throws<NotSupportedException>(items.Clear);
    }

    [Fact]
    public void The_set_of_warnings_shown_to_the_user_is_fixed()
    {
        var (_, plan, _) = First();
        var warnings = Assert.IsAssignableFrom<IList<Warning>>(plan.Warnings);
        Assert.Throws<NotSupportedException>(() => warnings.Add(new(WarningKind.LosesStreams, 0)));
        Assert.Throws<NotSupportedException>(warnings.Clear);
    }

    private static Answers Skip(OperationPlan plan) =>
        Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Skip });

    [Fact]
    public void The_dialog_cannot_change_a_choice_after_confirming()
    {
        var (engine, plan, disk) = First();
        var before = disk.Snapshot();
        var choices = new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Skip };
        var answer = Answers.ForPlan(plan, choices);
        choices[0] = ConflictChoice.Overwrite;
        Assert.Equal(ConflictChoice.Skip, answer.For(0));
        var snapshot = Assert.IsAssignableFrom<IDictionary<int, ConflictChoice>>(answer.Conflicts);
        Assert.Throws<NotSupportedException>(() => snapshot[0] = ConflictChoice.Overwrite);
        var result = Assert.Single(engine.Execute(plan, answer, null, default).Items);
        Assert.Equal((Outcome.Skipped, Reason.None), (result.Outcome, result.Reason));
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData("another")]
    [InlineData("request")]
    [InlineData("id")]
    [InlineData("items")]
    [InlineData("target")]
    [InlineData("reconstructed")]
    [InlineData("unbound copy")]
    [InlineData("new confirmation")]
    [InlineData("answers")]
    [InlineData("added consent")]
    [InlineData("new choice")]
    public void A_different_plan_or_changed_answers_have_no_authority(string mismatch)
    {
        var (engine, first, disk) = First();
        var before = disk.Snapshot();
        var original = Skip(first);
        var plan = first;
        var answers = original;
        switch (mismatch)
        {
            case "another": plan = engine.Prepare(first.Request, default); break;
            case "request": plan = first with { Request = first.Request with { TargetFolder = From } }; break;
            case "id": plan = first with { Id = Guid.NewGuid() }; break;
            case "items": plan = first with { Items = [first.Items[0] with { Conflict = null }] }; break;
            case "target": plan = first with { TargetFolder = first.SourceFolder }; break;
            case "reconstructed":
                plan = new(first.Id, first.Request, first.Items, first.Files, first.Bytes, first.Warnings)
                    { SourceFolder = first.SourceFolder, TargetFolder = first.TargetFolder };
                answers = Skip(plan);
                break;
            case "unbound copy": plan = first with { }; answers = new(new Dictionary<int, ConflictChoice>()); break;
            case "new confirmation": plan = first with { }; answers = Skip(plan); break;
            case "answers": answers = original with { }; break;
            case "added consent": answers = original with { Confirmed = Confirmed.LosesStreams }; break;
            case "new choice": answers = original with { Conflicts = new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Overwrite } }; break;
        }

        var seen = new Faulty(disk, new MemoryJournal());
        var result = Assert.Single(new FileOperations(seen, seen).Execute(plan, answers, null, default).Items);
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (result.Outcome, result.Reason));
        Assert.Equal(0, seen.Calls);
        Assert.Equal(before, disk.Snapshot());
        var valid = Assert.Single(engine.Execute(first, original, null, default).Items);
        Assert.Equal((Outcome.Skipped, Reason.None), (valid.Outcome, valid.Reason));
    }

    [Fact]
    public async Task Only_one_confirmation_can_start_a_plan_even_with_concurrent_answers()
    {
        var (engine, plan, disk) = First();
        var before = disk.Snapshot();
        var answers = Skip(plan);
        var tasks = Enumerable.Range(0, 64).Select(i =>
            Task.Run(() => engine.Execute(plan, i % 2 == 0 ? answers : Skip(plan), null, default).Items[0])).ToList();
        var results = await Task.WhenAll(tasks);
        Assert.Single(results, i => i is { Outcome: Outcome.Skipped, Reason: Reason.None });
        Assert.Equal(63, results.Count(i => i is { Outcome: Outcome.Refused, Reason: Reason.NotConfirmed }));
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void A_cancelled_confirmation_cannot_be_replayed()
    {
        var (engine, plan, disk) = First();
        var answers = Skip(plan);
        var before = disk.Snapshot();
        var stopped = Assert.Single(engine.Execute(plan, answers, null, new(true)).Items);
        Assert.Equal(Outcome.Cancelled, stopped.Outcome);
        var stale = Assert.Single(engine.Execute(plan, answers, null, default).Items);
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (stale.Outcome, stale.Reason));
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("different confirmation")]
    [InlineData("already started")]
    public void The_first_confirmation_is_exclusive_and_cannot_be_downgraded(string order)
    {
        var (engine, plan, disk) = First();
        var before = disk.Snapshot();
        var plain = new Answers(new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Skip });
        ItemResult Execute(Answers response) => Assert.Single(engine.Execute(plan, response, null, default).Items);
        if (order == "already started") Assert.Equal(Outcome.Skipped, Execute(plain).Outcome);
        var bound = Skip(plan);
        if (order == "after") Assert.Equal(Outcome.Skipped, Execute(bound).Outcome);
        var denied = Execute(order switch
        {
            "already started" => bound,
            "different confirmation" => Skip(plan),
            _ => plain,
        });
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (denied.Outcome, denied.Reason));
        if (order is "before" or "different confirmation") Assert.Equal(Outcome.Skipped, Execute(bound).Outcome);
        Assert.Equal(before, disk.Snapshot());
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("plan")]
    [InlineData("warnings")]
    [InlineData("choices")]
    public void A_read_only_view_does_not_expose_mutable_storage(string part)
    {
        var (_, plan, _) = First();
        object collection = part switch
        {
            "selection" => plan.Request.Items!.Items,
            "plan" => plan.Items,
            "warnings" => plan.Warnings,
            _ => Skip(plan).Conflicts,
        };
        var view = Assert.IsAssignableFrom<System.Collections.ICollection>(collection);
        if (part == "choices")
        {
            var dictionary = Assert.IsAssignableFrom<System.Collections.IDictionary>(view.SyncRoot);
            Assert.True(dictionary.IsReadOnly);
            Assert.Throws<NotSupportedException>(() => dictionary[0] = ConflictChoice.Overwrite);
        }
        else
        {
            Assert.True(Assert.IsAssignableFrom<System.Collections.IList>(view).IsReadOnly);
            Assert.Throws<NotSupportedException>(() => view.SyncRoot);
        }
    }

    [Theory]
    [InlineData(OperationKind.Copy, ConflictChoice.Overwrite, true, Reason.NotSupported)]
    [InlineData(OperationKind.Copy, ConflictChoice.Overwrite, false, Reason.UnknownIdentity)]
    [InlineData(OperationKind.Copy, ConflictChoice.KeepBoth, true, Reason.NotSupported)]
    [InlineData(OperationKind.Copy, ConflictChoice.KeepBoth, false, Reason.NotSupported)]
    [InlineData(OperationKind.Move, ConflictChoice.Overwrite, true, Reason.NotSupported)]
    [InlineData(OperationKind.Move, ConflictChoice.Overwrite, false, Reason.UnknownIdentity)]
    [InlineData(OperationKind.Move, ConflictChoice.KeepBoth, true, Reason.NotSupported)]
    [InlineData(OperationKind.Move, ConflictChoice.KeepBoth, false, Reason.NotSupported)]
    public void Unbound_choices_never_act_on_a_conflict(OperationKind kind, ConflictChoice choice, bool ids, Reason why)
    {
        var (_, initial, disk) = First();
        disk.Find(From)!.Volume.GivesIds = ids;
        var seen = new Faulty(disk, new MemoryJournal());
        var engine = new FileOperations(seen, seen);
        var plan = engine.Prepare(initial.Request with { Kind = kind }, default);
        Assert.NotNull(Assert.Single(plan.Items).Conflict);
        var answers = new Answers(new Dictionary<int, ConflictChoice> { [0] = choice }, Confirmed.KeepsOldPermissions);
        var before = disk.Snapshot();
        var calls = seen.Calls;
        var result = Assert.Single(engine.Execute(plan, answers, null, default).Items);
        Assert.Equal((Outcome.Refused, why), (result.Outcome, result.Reason));
        Assert.Equal(calls, seen.Calls);
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void The_running_batch_does_not_read_choices_from_a_live_dictionary()
    {
        var (_, initial, disk) = First();
        disk.AddFile(From, "pear.txt", "leaf");
        disk.AddFile(To, "pear.txt", "unrelated");
        var seen = new Faulty(disk, new MemoryJournal());
        var engine = new FileOperations(seen, seen);
        var plan = engine.Prepare(initial.Request with { Items = disk.Choose(From, Name, "pear.txt") }, default);
        Assert.Equal(2, plan.Items.Count);
        var choices = new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Skip, [1] = ConflictChoice.Skip };
        var before = disk.Snapshot();
        var result = engine.Execute(plan, new(choices), new DuringBatch(() => choices[1] = ConflictChoice.Overwrite), default);
        Assert.Equal(ConflictChoice.Overwrite, choices[1]);
        Assert.All(result.Items, item => Assert.Equal((Outcome.Skipped, Reason.None), (item.Outcome, item.Reason)));
        Assert.Equal(before, disk.Snapshot());
    }

    private sealed class DuringBatch(Action act) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => act();
    }

    [Fact]
    public async Task Concurrent_dialogs_cannot_each_arm_a_plan()
    {
        var (engine, plan, disk) = First();
        var before = disk.Snapshot();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 64).Select(async i =>
        {
            await start.Task;
            var choice = i % 2 == 0 ? ConflictChoice.Skip : ConflictChoice.Unanswered;
            return Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = choice });
        }).ToArray();
        start.SetResult();
        var answers = await Task.WhenAll(attempts);
        var results = answers.Select(a => engine.Execute(plan, a, null, default).Items[0]).ToList();
        Assert.Single(results, i => i.Outcome == Outcome.Skipped);
        Assert.Equal(63, results.Count(i => i is { Outcome: Outcome.Refused, Reason: Reason.NotConfirmed }));
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void An_unasked_warning_cannot_be_accepted()
    {
        var (_, plan, _) = First();
        Assert.Empty(plan.Warnings);
        var answer = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), (Confirmed)int.MaxValue);
        Assert.Equal(Confirmed.None, answer.Confirmed);
    }

    [Fact]
    public void Accepting_a_stream_warning_applies_only_to_the_items_in_that_warning()
    {
        var (engine, initial, disk) = First();
        var second = disk.AddFile(From, "pear.txt", "pear");
        disk.AddVolume(@"U:\", 7).Volume.KeepsStreams = false;
        var request = initial.Request with { Items = disk.Choose(From, Name, "pear.txt"), TargetFolder = @"U:\" };
        var plan = engine.Prepare(request, default);
        Assert.Equal(new Warning(WarningKind.LosesStreams, 0), Assert.Single(plan.Warnings));
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), Confirmed.LosesStreams);
        second.Streams[":bud:$DATA"] = [4, 5, 6];
        var results = engine.Execute(plan, answers, null, default).Items;
        Assert.Equal(Outcome.Done, results[0].Outcome);
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (results[1].Outcome, results[1].Reason));
        Assert.Null(disk.Find(@"U:\pear.txt"));
        Assert.Equal(new byte[] { 4, 5, 6 }, second.Streams[":bud:$DATA"]);
    }

    [Fact]
    public void Accepting_a_permission_warning_does_not_apply_to_another_file()
    {
        var (engine, initial, disk) = First();
        var file = disk.AddFile(From, "pear.txt", "pear");
        var second = disk.AddFile(From, "willow.txt", "willow");
        file.Access = null;
        var request = initial.Request with { Kind = OperationKind.Move, Items = disk.Choose(From, "pear.txt", "willow.txt") };
        var plan = engine.Prepare(request, default);
        Assert.Equal(new Warning(WarningKind.KeepsOldPermissions, 0), Assert.Single(plan.Warnings));
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), Confirmed.KeepsOldPermissions);
        second.Access = null;
        var results = engine.Execute(plan, answers, null, default).Items;
        Assert.Equal(Outcome.Done, results[0].Outcome);
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (results[1].Outcome, results[1].Reason));
        Assert.Same(second, disk.Find(From + @"\willow.txt"));
        Assert.Null(disk.Find(To + @"\willow.txt"));
    }
}

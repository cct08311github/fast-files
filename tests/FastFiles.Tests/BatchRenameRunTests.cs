using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class BatchRenameRunTests
{
    private const string Folder = @"C:\orchard";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _log = new();
    private readonly FakeFiles.Node _first, _second;
    private readonly Listing _listing;
    private readonly Choice _all;

    public BatchRenameRunTests()
    {
        _disk.AddFolder(@"C:\", "orchard");
        _first = _disk.AddFile(Folder, "oak.txt", "summer");
        _second = _disk.AddFile(Folder, "fir.txt", "spring");
        _listing = _disk.List(Folder);
        _all = new Choice([.. _listing.Entries], 0);
    }

    private BatchRenameRun Prepare()
    {
        var example = BatchNames.Example(_listing, _all);
        Assert.NotNull(example);
        var preview = BatchNames.Preview(_listing, _all, "new-" + example, default);
        Assert.NotNull(preview);
        var picked = preview.Freeze();
        Assert.NotNull(picked);
        var run = BatchRenameRun.Prepare(j => new FileOperations(_disk, j), _listing, picked.Value, default);
        Assert.NotNull(run);
        Assert.All(run.Plan.Items, i => Assert.Equal(Reason.None, i.Refused));
        return run;
    }

    private static Answers Confirm(OperationPlan plan) => Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());

    [Fact]
    public void The_displayed_pairs_match_the_run_and_both_undo_records()
    {
        var before = _disk.Snapshot();
        var run = Prepare();
        var history = new UndoHistory();
        var plan = run.Plan;
        var answers = Confirm(plan);
        Assert.False(OperationText.TooManyRenames(plan));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
        foreach (var item in plan.Items) Assert.Equal("new-" + item.RelativePath, OperationText.Target(plan, item));
        Assert.Throws<InvalidOperationException>(() => run.Execute(plan with { }, answers, _log, null, default));
        Assert.Empty(_log.Records);
        Assert.True(history.Begin(plan));
        var result = run.Execute(plan, answers, _log, null, default);
        Assert.True(history.Finish(plan, result));
        Assert.Equal("改名 2 項　完成 2", OperationText.Summary(plan, result));
        Assert.Equal(2, history.Batch.Length);
        Assert.All(result.Items, item =>
        {
            var name = plan.Items[item.Number].RelativePath;
            var expected = $"改名完成。\n來源　「{Folder}\\{name}」\n目的地　「{Folder}\\new-{name}」";
            Assert.Equal(expected, OperationText.Item(plan, result, item.Number));
            Assert.Equal("new-" + name, history.Batch[item.Number].TargetName);
            Assert.True(history.Batch[item.Number].Available);
        });
        Assert.Equal(("new-oak.txt", "new-fir.txt"), (_first.Name, _second.Name));
        Assert.Equal(6, _log.Records.Count);
        Assert.Throws<InvalidOperationException>(() => ((IOperationJournal)run).Write(_log.Records[0]));
        Assert.Throws<InvalidOperationException>(() => run.Execute(plan, answers, _log, null, default));
        Assert.Equal(6, _log.Records.Count);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("cancel")]
    [InlineData("other")]
    [InlineData("occupied")]
    [InlineData("journal")]
    public void No_write_on_a_lost_confirmation_or_unavailable_destination(string why)
    {
        var run = Prepare();
        var plan = run.Plan;
        var answers = why switch
        {
            "none" => new Answers(new Dictionary<int, ConflictChoice>(), Confirmed.None),
            "other" => Confirm(Prepare().Plan),
            _ => Confirm(plan),
        };
        if (why == "occupied") _disk.AddFile(Folder, "new-fir.txt", "other");
        var before = _disk.Snapshot();
        var result = run.Execute(plan, answers, why == "journal" ? new Broken() : _log, null, new(why == "cancel"));
        Assert.Equal(2, result.Items.Count);
        Assert.All(result.Items, i =>
        {
            Assert.NotEqual(Outcome.Done, i.Outcome);
            Assert.Null(i.Undo);
            Assert.Equal(why switch
            {
                "occupied" => Reason.NameTaken, "cancel" => Reason.Cancelled, "journal" => Reason.JournalFailed,
                _ => Reason.NotConfirmed,
            }, i.Reason);
            Assert.EndsWith($@"「{Folder}\new-{plan.Items[i.Number].RelativePath}」", OperationText.Item(plan, result, i.Number));
        });
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    private sealed class Broken : IOperationJournal
    {
        public void Write(JournalRecord record) => throw new IOException();
    }

    [Fact]
    public void The_selected_rows_must_still_belong_to_the_listing()
    {
        var draft = BatchNames.Preview(_listing, _all, "new-" + _all.Items[0].Name, default)!;
        var picked = draft.Freeze()!.Value;
        _first.Modified++;
        var next = _disk.List(Folder);
        Assert.Null(BatchRenameRun.Prepare(_ => throw new InvalidOperationException(), next, picked, default));
        Assert.Throws<OperationCanceledException>(() =>
            BatchRenameRun.Prepare(_ => throw new InvalidOperationException(), _listing, picked, new(true)));
        Assert.Equal(0, _disk.RenameFolderCalls);
    }

    [Theory]
    [InlineData(256, false)]
    [InlineData(257, true)]
    public void The_history_limit_is_checked_before_and_after_the_run(int count, bool tooMany)
    {
        var plan = Prepare().Plan;
        var rows = Enumerable.Range(0, count).Select(i => plan.Items[0] with { Number = i }).ToArray();
        plan = plan with { Items = rows };
        var done = rows.Select(i => new ItemResult(i.Number, Outcome.Done, Reason.None, 0, null)).ToArray();
        Assert.Equal(tooMany, OperationText.TooManyRenames(plan));
        Assert.Equal(tooMany, OperationText.Summary(plan, new(plan.Id, done)).Contains("整批無法用 Ctrl+Z 復原"));
        done[^1] = done[^1] with { Outcome = Outcome.Cancelled, Reason = Reason.Cancelled };
        Assert.DoesNotContain("整批無法用 Ctrl+Z 復原", OperationText.Summary(plan, new(plan.Id, done)));
    }

    [Fact]
    public void Changing_a_program_ending_on_a_later_row_is_recognized()
    {
        _disk.AddFile(Folder, "cypress.exe", "tree");
        var plan = new FileOperations(_disk, _log).PrepareBatchRename(_disk.Choose(Folder, "oak.txt", "cypress.exe"),
            [new("oak.txt", "new-oak.txt"), new("cypress.exe", "new-cypress.cmd")], default);
        Assert.False(OperationText.ChangesProgramEnding(plan, plan.Items[0]));
        Assert.True(OperationText.ChangesProgramEnding(plan, plan.Items[1]));
        Assert.Empty(_log.Records);
    }
}

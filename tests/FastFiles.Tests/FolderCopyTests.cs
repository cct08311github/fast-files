using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;
using static FastFiles.Core.FolderComparison;

namespace FastFiles.Tests;

public sealed class FolderCopyTests
{
    private const string A = @"C:\meadow", B = @"C:\brook";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _log = new();
    private readonly FileOperations _ops;
    private readonly Listing _left, _right;
    private readonly FakeFiles.Node _a, _b;
    private readonly Result _view;

    private sealed class Input(FakeFiles.Node file) : FileComparison.IInput
    {
        public string Device => @"\Device\HarddiskVolume3";
        public ItemStamp Inspect() => new(new(file.Volume.Serial, file.Id), file.Data.Length,
            file.Modified, file.Changed, file.Attributes, file.Tag, file.Links) { Created = file.Created };
        public bool PathMatches() => true;
        public void Dispose() { }
        public bool Read(long offset, Span<byte> into, out int read)
        {
            var available = file.Data.AsSpan(checked((int)offset));
            read = Math.Min(into.Length, available.Length);
            available[..read].CopyTo(into);
            return true;
        }
    }

    public FolderCopyTests()
    {
        _ops = new(_disk, _log);
        _disk.AddFolder(@"C:\", "meadow");
        _disk.AddFolder(@"C:\", "brook");
        _a = _disk.AddFile(A, "ash", "gold");
        _b = _disk.AddFile(B, "ash", "blue");
        _a.Streams[":leaf:$DATA"] = [1, 2, 3];
        _b.Streams[":leaf:$DATA"] = [9];
        _disk.AddFile(A, "bud", "green");
        _disk.AddFile(B, "elm", "pink");
        _disk.AddFile(A, "fir", "same");
        _disk.AddFile(B, "fir", "same");
        _disk.AddFile(A, "maple", "gold");
        _disk.AddFile(B, "MAPLE", "blue");
        _left = _disk.List(A);
        _right = _disk.List(B);
        _view = Compare(_left, _right, default, null, (path, name) => new Input(_disk.Find(path + "\\" + name)!));
        Assert.Equal(State.Complete, _view.Status);
        Assert.Equal([Kind.DifferentMainStream, Kind.LeftOnly, Kind.EqualMainStream, Kind.CaseConflict, Kind.RightOnly],
            _view.Rows.Select(x => x.Difference));
    }

    private OperationPlan? Ask(params int[] indexes) =>
        _view.PrepareCopy(_ops, _left, _right, Direction.LeftToRight, indexes, default);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_direction_one_selection_and_an_independent_question_before_copying(bool forward)
    {
        var before = _disk.Snapshot();
        int[] chosen = [forward ? 1 : 4, 0];
        var direction = forward ? Direction.LeftToRight : Direction.RightToLeft;
        var plan = _view.PrepareCopy(_ops, _left, _right, direction, chosen, default);
        Array.Clear(chosen);
        Assert.NotNull(plan);
        Assert.Equal(OperationKind.Copy, plan.Request.Kind);
        Assert.Equal(forward ? A : B, plan.Request.Items!.Folder);
        var target = forward ? B : A;
        Assert.Equal(target, plan.Request.TargetFolder);
        var only = forward ? "bud" : "elm";
        Assert.Equal([only, "ash"], plan.Items.Select(item => item.RelativePath));
        Assert.Null(plan.Items[0].Conflict);
        Assert.Equal("ash", plan.Items[1].Conflict!.ExistingName);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
        var dialog = _ops.DecideConflicts(plan);
        Assert.Equal(1, dialog.Current!.Number);
        Assert.Throws<InvalidOperationException>(() => dialog.Confirm());
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false, "oak"));
        var answer = dialog.Confirm();
        var run = _ops.Execute(plan, answer, null, default);
        Assert.Equal(2, run.Items.Count);
        Assert.All(run.Items, result => Assert.Equal(Outcome.Done, result.Outcome));
        Assert.Equal(forward ? "green" : "pink", _disk.Text(_disk.Find(target + "\\" + only)!));
        Assert.Equal("green", _disk.Text(_disk.Find(A + @"\bud")!));
        Assert.Equal("pink", _disk.Text(_disk.Find(B + @"\elm")!));
        var newFile = _disk.Find(target + @"\oak")!;
        Assert.Equal(forward ? "gold" : "blue", _disk.Text(newFile));
        Assert.Equal((forward ? _a : _b).Streams[":leaf:$DATA"], newFile.Streams[":leaf:$DATA"]);
        Assert.Equal("gold", _disk.Text(_a));
        Assert.Equal("blue", _disk.Text(_b));
        Assert.Same(_a, _disk.Find(A + @"\ash"));
        Assert.Same(_b, _disk.Find(B + @"\ash"));
        Assert.NotEmpty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
        Assert.All(_ops.Execute(plan, answer, null, default).Items, item => Assert.Equal(Reason.NotConfirmed, item.Reason));
    }

    [Fact]
    public void Only_the_exact_views_valid_direction_and_copyable_rows_can_be_selected()
    {
        var before = _disk.Snapshot();
        Assert.Null(Ask());
        Assert.Null(Ask(0, -1));
        Assert.Null(Ask(4));
        Assert.Null(Ask(0, 5));
        Assert.Null(Ask(0, 0));
        Assert.Null(Ask(0, 2));
        Assert.Null(Ask(1, 3));
        Assert.Null(_view.PrepareCopy(_ops, _left, _right, Direction.Unspecified, [0], default));
        Assert.Null(_view.PrepareCopy(_ops, _left, _right, (Direction)77, [0], default));
        Assert.Null(_view.PrepareCopy(_ops, _left, _right, Direction.RightToLeft, [1], default));
        Assert.Null(_view.PrepareCopy(_ops, _right, _left, Direction.RightToLeft, [0], default));
        Assert.Null(_view.PrepareCopy(_ops, _left, _disk.List(B), Direction.LeftToRight, [1], default));
        Assert.Null(_view.PrepareCopy(_ops, _disk.List(A), _right, Direction.LeftToRight, [1], default));
        Assert.Null(default(Result).PrepareCopy(_ops, _left, _right, Direction.LeftToRight, [1], default));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            _view.PrepareCopy(_ops, _left, _right, Direction.RightToLeft, [4], stop.Token));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Theory]
    [InlineData("source id")]
    [InlineData("target id")]
    [InlineData("source metadata")]
    [InlineData("target metadata")]
    [InlineData("source removed")]
    [InlineData("target removed")]
    [InlineData("target renamed")]
    [InlineData("alias")]
    [InlineData("occupied")]
    [InlineData("folder")]
    [InlineData("server")]
    [InlineData("same folder")]
    [InlineData("unknown identity")]
    [InlineData("missing streams support")]
    public void Stale_rows_and_unsafe_destinations_refuse_the_whole_plan_without_writing(string condition)
    {
        switch (condition)
        {
            case "source id": _a.Id += 1000; break;
            case "target id": _b.Id += 2000; break;
            case "source metadata": _a.Changed++; break;
            case "target metadata": _b.Changed++; break;
            case "source removed": FakeFiles.Remove(_a); break;
            case "target removed": FakeFiles.Remove(_b); break;
            case "target renamed": _b.Name = "ASH"; break;
            case "alias": _disk.HardLink(B, "oak", _a); break;
            case "occupied": _disk.AddFile(B, "bud", "new"); break;
            case "folder": _disk.AddFolder(B, "bud"); break;
            case "server": _disk.MakeServer(B); break;
            case "same folder": _disk.Find(B)!.Id = _disk.Find(A)!.Id; break;
            case "unknown identity": _a.Volume.GivesIds = false; break;
            case "missing streams support": _b.Volume.KeepsStreams = false; break;
        }
        var before = _disk.Snapshot();
        Assert.Null(Ask(1, 0));
        Assert.Equal(before, _disk.Snapshot());
        Assert.Empty(_log.Records);
        Assert.Equal(0, _disk.OpenHandles);
    }
}

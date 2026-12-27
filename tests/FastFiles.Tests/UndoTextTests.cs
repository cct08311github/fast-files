using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class UndoTextTests
{
    private const string From = @"C:\林地", To = @"C:\苗圃";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();
    private readonly UndoHistory _history = new();
    private readonly FileOperations _ops;

    public UndoTextTests()
    {
        _disk.AddFolder(@"C:\", "林地");
        _disk.AddFolder(@"C:\", "苗圃");
        _ops = new(_disk, _journal);
    }

    private void Run(OperationRequest request, Dictionary<int, ConflictChoice>? answers = null, bool recover = false)
    {
        var plan = _ops.PrepareInteractive(request, default);
        Assert.True(_history.Begin(plan));
        var engine = _ops;
        if (recover)
        {
            var files = new Faulty(_disk, _journal) { RefuseCreatedCheck = true };
            engine = new FileOperations(files, files);
        }
        var result = engine.Execute(plan, Answers.ForPlan(plan, answers ?? [], Confirmed.KeepsOldPermissions), null, default);
        Assert.True(_history.Finish(plan, result));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnEmptyListOffersNothing(bool restore)
    {
        var view = new UndoText(_history, restore);
        Assert.Contains("沒有", view.Summary);
        Assert.Equal(0, view.Count);
        Assert.Null(view.Choice(-1));
        Assert.Null(view.Choice(0));
    }

    [Fact]
    public void NewestSuccessFirstButStartOnTheLastAvailableMove()
    {
        string[] names = ["楓.txt", "杉.txt", "樟.txt"];
        foreach (var name in names) _disk.AddFile(From, name);
        _disk.AddFile(To, "杉.txt");
        _disk.AddFile(To, "樟.TXT");
        Run(new(OperationKind.Move, _disk.Choose(From, names), To, null), new()
        {
            [1] = ConflictChoice.KeepBoth, [2] = ConflictChoice.Overwrite,
        });
        var view = new UndoText(_history, false);
        Assert.Equal(3, view.Count);
        Assert.Contains("2 項可嘗試復原", view.Summary);
        Assert.Contains("一次只復原", view.Notice);
        Assert.True(view.Attention(0));
        Assert.Null(view.Choice(0));
        Assert.Contains("樟.TXT", view.Detail(0));
        Assert.Contains("無法復原", view.Detail(0));
        Assert.Equal(1, view.Start);
        var text = view.Detail(view.Start);
        Assert.Contains("操作後位置　「" + To + @"\杉 (2).txt」", text);
        Assert.Contains("預定復原位置　「" + From + @"\杉.txt」", text);
        Assert.Same(_history.Next, view.Choice(1));
        Assert.Same(_history.Batch[0], view.Choice(2));
        Assert.Null(view.Choice(3));
        Assert.False(_history.Busy);
    }

    [Fact]
    public void PreviewDoesNotTakeATicketOrFollowANewBatchAtTheSameIndex()
    {
        Run(new(OperationKind.CreateFolder, null, From, "杉"));
        var before = _disk.Snapshot();
        var view = new UndoText(_history, false);
        var row = Assert.Single(_history.Batch);
        Assert.Contains("另名保留", view.Detail(0));
        Assert.Contains("不會自動清除", view.Detail(0));
        Assert.Same(row, view.Choice(0));
        Assert.Same(row, new UndoText(_history, false).Choice(0));
        Assert.True(row.Available);
        Assert.Equal(before, _disk.Snapshot());
        var plan = _ops.Prepare(new(OperationKind.CreateFolder, null, From, "松"), default);
        Assert.True(_history.Begin(plan));
        Assert.Null(view.Choice(0));
        Assert.Null(new UndoText(_history, false).Choice(0));
        var result = _ops.Execute(plan, new(new Dictionary<int, ConflictChoice>()), null, default);
        Assert.True(_history.Finish(plan, result));
        Assert.Null(view.Choice(0));
        Assert.NotNull(new UndoText(_history, false).Choice(0));
    }

    [Fact]
    public void BothSpellingsAreVisibleAndDisguisedProgramsAreMarked()
    {
        _disk.AddFile(From, "說明.pdf.exe");
        Run(new(OperationKind.Rename, _disk.Choose(From, "說明.pdf.exe"), null, "說明.exe"));
        var view = new UndoText(_history, false);
        Assert.True(view.Attention(0));
        Assert.Contains(@"林地\說明.exe」", view.Detail(0));
        Assert.Contains(@"林地\說明.pdf.exe」（最後的副檔名屬於程式檔）", view.Detail(0));
        Assert.Same(Assert.Single(_history.Batch), view.Choice(0));
    }

    [Fact]
    public void EvenUnavailableCopiesCannotInjectDirectionMarksOrStatusLines()
    {
        _disk.AddFile(From, "芽🌱\u202Etxt.exe");
        var plan = _ops.Prepare(new(OperationKind.Copy, _disk.Choose(From, "芽🌱\u202Etxt.exe"), To, null), default);
        Assert.True(_history.Begin(plan));
        var item = new ItemResult(0, Outcome.Done, Reason.None, 0, null) { AlternateName = "x\r\n\u2066y\uD800.tmp" };
        Assert.True(_history.Finish(plan, new(plan.Id, [item])));
        var view = new UndoText(_history, false);
        var text = view.Detail(0);
        Assert.Contains("複製無法復原", text);
        Assert.Contains("芽🌱□txt.exe", text);
        Assert.Contains("x□□□y�.tmp", text);
        Assert.Contains("部分字元已替換", text);
        Assert.True(SafeNames.IsWellFormedUtf16(text));
        Assert.DoesNotContain(text, SafeNames.TurnsText);
        Assert.DoesNotContain('\r', text);
        Assert.Null(view.Choice(0));
    }

    [Theory]
    [InlineData("ready", "還原到原位置")]
    [InlineData("denied", "存取遭拒")]
    [InlineData("lost", "結果不明")]
    public void RestorationHasItsOwnListAndOnlyALiveRowCanBeConfirmed(string state, string message)
    {
        var parent = _disk.AddFolder(From, "甲\u202E乙").Path;
        Run(new(OperationKind.CreateFolder, null, parent, "柳"), recover: true);
        var row = Assert.Single(_history.Retained);
        if (state != "ready")
        {
            var attempt = Assert.IsType<UndoHistory.Attempt>(_history.Take(row));
            if (state == "lost") Assert.False(_history.Finish(attempt, null));
            else
            {
                var denied = new FileOperations(new Faulty(_disk, _journal, 1, Fault.Refused), _journal);
                Assert.True(_history.Finish(attempt, denied.Undo(attempt.Record, default)));
            }
        }
        var view = new UndoText(_history, true);
        var text = view.Detail(0);
        Assert.Contains(message, text);
        Assert.Contains("上次保留位置　「" + SafeNames.Shown(row.LastRetainedPath!) + "」", text);
        Assert.Contains("原位置　「" + SafeNames.Shown(parent) + @"\柳」", text);
        Assert.DoesNotContain(text, SafeNames.TurnsText);
        Assert.Contains("不會自動清除", view.Notice);
        Assert.Null(new UndoText(_history, false).Choice(0));
        if (state == "ready") Assert.Same(row, view.Choice(0));
        else
        {
            Assert.True(view.Attention(0));
            Assert.Null(view.Choice(0));
            Assert.DoesNotContain("還原到原位置", text);
        }
    }

    [Theory]
    [InlineData("completed", "已復原。")]
    [InlineData("denied", "復原失敗")]
    [InlineData("lost", "復原結果不明")]
    [InlineData("uncertain", "復原結果不明")]
    public void HistoryDistinguishesTheOutcomeOfAnEarlierUndo(string state, string message)
    {
        _disk.AddFile(From, "柳.txt");
        Run(new(OperationKind.Rename, _disk.Choose(From, "柳.txt"), null, "松.txt"));
        var attempt = Assert.IsType<UndoHistory.Attempt>(_history.Take(_history.Next));
        var engine = state == "denied" ? new FileOperations(new Faulty(_disk, _journal, 1, Fault.Refused), _journal) : _ops;
        var result = engine.Undo(attempt.Record, default);
        if (state == "uncertain") result = result with
        {
            Items = [Assert.Single(result.Items) with { Outcome = Outcome.Unknown, Reason = Reason.ConnectionLost }],
        };
        Assert.Equal(state != "lost", _history.Finish(attempt, state == "lost" ? null : result));
        var view = new UndoText(_history, false);
        var text = view.Detail(0);
        Assert.Contains(message, text);
        Assert.Contains(From + @"\松.txt", text);
        Assert.Contains(From + @"\柳.txt", text);
        Assert.DoesNotContain("操作後位置", text);
        Assert.Null(view.Choice(0));
        Assert.Null(_history.Take(attempt.Row));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnUnconfirmedRetentionIsShownWithoutAnActionOrClaimedLocation(bool duringCreation)
    {
        var plan = _ops.PrepareInteractive(new(OperationKind.CreateFolder, null, From, "青松"), default);
        Assert.True(_history.Begin(plan));
        var engine = _ops;
        if (duringCreation)
        {
            var fault = new Faulty(_disk, _journal) { RefuseCreatedCheck = true };
            engine = new(fault, fault);
        }
        var result = engine.Execute(plan, Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>()), null, default);
        UndoHistory.Attempt? attempt = null;
        if (!duringCreation)
        {
            Assert.True(_history.Finish(plan, result));
            attempt = Assert.IsType<UndoHistory.Attempt>(_history.Take(_history.Next));
            result = _ops.Undo(attempt.Record, default);
        }
        var item = Assert.Single(result.Items);
        var kept = Assert.IsType<FolderRetention>(item.Retention);
        var path = Assert.IsType<string>(kept.Location);
        var uncertain = item with
        {
            Outcome = Outcome.Unknown, Reason = Reason.ConnectionLost, Retention = kept with { Restore = null },
        };
        result = result with { Items = [uncertain] };
        Assert.True(attempt is null ? _history.Finish(plan, result) : _history.Finish(attempt, result));
        var history = new UndoText(_history, true);
        var row = Assert.Single(_history.Retained);
        Assert.Null(row.Retention!.Location);
        Assert.Null(history.Choice(0));
        Assert.Null(_history.Take(row));
        Assert.Contains("未確認", history.Detail(0));
        Assert.Contains("可能位置　「" + path + "」", history.Detail(0));
        Assert.Contains("原位置　「" + From + @"\青松」", history.Detail(0));
        Assert.DoesNotContain("上次保留位置", history.Detail(0));
        Assert.NotNull(_disk.Find(path));
    }

    [Fact]
    public void FullHistoryDropsAnInactiveRowBeforeAnOlderLiveTicket()
    {
        for (var i = 0; i < UndoHistory.RetentionLimit; i++)
            Run(new(OperationKind.CreateFolder, null, From, $"綠葉-{i}"), recover: true);
        var oldest = _history.Retained[^1];
        var retired = _history.Retained[1];
        var attempt = Assert.IsType<UndoHistory.Attempt>(_history.Take(retired));
        Assert.False(_history.Finish(attempt, null));
        Run(new(OperationKind.CreateFolder, null, From, "黃葉"), recover: true);
        Assert.DoesNotContain(retired, _history.Retained);
        Assert.Contains(oldest, _history.Retained);
        Assert.True(oldest.Available);
        Assert.NotNull(_disk.Find(retired.LastRetainedPath!));
        Assert.Equal(1, _history.DroppedRetentions);
    }

    [Fact]
    public void ATooLargeBatchCannotShowAPartialUndoList()
    {
        var names = Enumerable.Range(0, UndoHistory.BatchLimit + 1).Select(i => $"tree-{i}").ToArray();
        foreach (var name in names) _disk.AddFile(From, name);
        var plan = _ops.Prepare(new(OperationKind.Copy, _disk.Choose(From, names), To, null), default);
        var results = plan.Items.Select(item => new ItemResult(item.Number, Outcome.Done, Reason.None, 0, null)).ToArray();
        Assert.True(_history.Begin(plan));
        Assert.True(_history.Finish(plan, new(plan.Id, results)));
        var view = new UndoText(_history, false);
        Assert.True(view.Warning);
        Assert.Contains("超過", view.Summary);
        Assert.Contains("整批無法復原", view.Summary);
        Assert.Equal(0, view.Count);
        Assert.Null(view.Choice(0));
    }

    [Fact]
    public void OlderFoldersAreOmittedFromThePreviewWithoutBeingRemoved()
    {
        string? first = null;
        for (var i = 0; i <= UndoHistory.RetentionLimit; i++)
        {
            Run(new(OperationKind.CreateFolder, null, From, $"青松-{i}"), recover: true);
            first ??= _history.Retained[0].LastRetainedPath;
        }
        var view = new UndoText(_history, true);
        Assert.True(view.Warning);
        Assert.Equal(UndoHistory.RetentionLimit, view.Count);
        Assert.Contains("另有 1 筆較早紀錄未列出", view.Summary);
        Assert.Contains("不會自動清除", view.Notice);
        Assert.Same(_history.Retained[0], view.Choice(view.Start));
        Assert.Contains($"青松-{UndoHistory.RetentionLimit}」", view.Detail(view.Start));
        Assert.NotNull(first);
        Assert.NotNull(_disk.Find(first));
        Assert.DoesNotContain(_history.Retained, row => row.LastRetainedPath == first);
        for (var i = 0; i < view.Count; i++)
            Assert.Equal($"青松-{UndoHistory.RetentionLimit - i}", view.Choice(i)?.SourceName);
    }
}

using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class OperationTextTests
{
    private const string From = @"C:\杉林", To = @"C:\溪谷", Name = "樹種.txt";
    private readonly FakeFiles _disk = new();
    private readonly MemoryJournal _journal = new();

    public OperationTextTests()
    {
        _disk.AddFolder(@"C:\", "杉林");
        _disk.AddFolder(@"C:\", "溪谷");
        _disk.AddFile(From, Name, "fir");
    }

    private OperationRequest Request(OperationKind kind = OperationKind.Copy, string target = To) =>
        new(kind, _disk.Choose(From, Name), target, null);

    private static Answers Confirm(OperationPlan plan) => Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());

    [Fact]
    public void AnOverwriteWithALaterSourceChangeDoesNotPromiseTheSourceIsStillThere()
    {
        _disk.AddFile(To, Name, "oak");
        var engine = new FileOperations(_disk, _journal);
        var plan = engine.PrepareInteractive(Request(), default);
        var dialog = engine.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, false));
        _disk.AtChange = point =>
        {
            if (point == ChangePoint.Replaced) _disk.Find(From + @"\" + Name)!.Name = "新芽.txt";
            return default;
        };
        var result = engine.Execute(plan, dialog.Confirm(Confirmed.KeepsOldPermissions), null, default);
        Assert.True(Assert.Single(result.Items).SourceChangedAfterCopy);
        var text = OperationText.Item(plan, result, 0);
        Assert.Contains("已覆寫目的檔", text);
        Assert.Contains("來源已變更", text);
        Assert.DoesNotContain("來源保留", text);
        var summary = OperationText.Summary(plan, result);
        Assert.Contains("1 項覆寫已完成", summary);
        Assert.Contains("勿直接重做", summary);
        Assert.DoesNotContain("結果不明", summary);
    }

    [Fact]
    public void ADeclinedConflictShowsTheSpellingActuallySeenAtTheDestination()
    {
        _disk.AddFile(To, "樹種.TXT", "oak");
        var engine = new FileOperations(_disk, _journal);
        var plan = engine.Prepare(Request(), default);
        var result = engine.Execute(plan, Confirm(plan), null, default);
        Assert.Equal(Outcome.Skipped, Assert.Single(result.Items).Outcome);
        var text = OperationText.Item(plan, result, 0);
        Assert.Contains(@"來源　「C:\杉林\樹種.txt」", text);
        Assert.Contains(@"操作前的同名項目　「C:\溪谷\樹種.TXT」", text);
        Assert.Contains("尚未選擇", text);
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void KeepBothUsesTheNameActuallyChosenAndUndoReversesTheDirection(OperationKind kind)
    {
        var prior = _disk.AddFile(To, Name, "oak");
        var engine = new FileOperations(_disk, _journal);
        var plan = engine.Prepare(Request(kind), default);
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.KeepBoth },
            Confirmed.KeepsOldPermissions);
        var result = engine.Execute(plan, answers, null, default);
        var item = Assert.Single(result.Items);
        Assert.Equal(Outcome.Done, item.Outcome);
        Assert.Equal("樹種 (2).txt", item.AlternateName);
        Assert.Same(prior, _disk.Find(To + @"\樹種.txt"));
        var text = OperationText.Item(plan, result, 0);
        Assert.Contains(@"來源　「C:\杉林\樹種.txt」", text);
        Assert.Contains(@"目的地　「C:\溪谷\樹種 (2).txt」", text);
        Assert.Contains("未覆寫", text);
        Assert.Contains("1 項使用新名稱", OperationText.Summary(plan, result));
        if (kind == OperationKind.Copy)
        {
            Assert.Contains("來源保留", text);
            Assert.Contains("複製無法復原", text);
            return;
        }
        Assert.NotNull(item.Undo);
        var back = OperationText.Undo(item.Undo, engine.Undo(item.Undo, default));
        Assert.Contains(@"來源　「C:\溪谷\樹種 (2).txt」", back);
        Assert.Contains(@"目的地　「C:\杉林\樹種.txt」", back);
        Assert.Contains("復原完成", back);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreationFailureAndUndoBothShowTheVerifiedRetentionLocation(bool creationFailed)
    {
        var files = new Faulty(_disk, _journal) { RefuseCreatedCheck = creationFailed };
        var engine = new FileOperations(files, files);
        var plan = engine.Prepare(new(OperationKind.CreateFolder, null, From, "幼苗"), default);
        var created = engine.Execute(plan, Confirm(plan), null, default);
        var undo = Assert.Single(created.Items).Undo;
        var result = creationFailed ? created : engine.Undo(undo!, default);
        var retention = Assert.Single(result.Items).Retention;
        Assert.NotNull(retention);
        Assert.NotNull(retention.Location);
        Assert.NotNull(retention.Restore);
        var text = creationFailed ? OperationText.Item(plan, result, 0) : OperationText.Undo(undo!, result);
        Assert.Contains(creationFailed ? "建立資料夾失敗" : "復原完成", text);
        Assert.Contains(@"原位置　「C:\杉林\幼苗」", text);
        Assert.Contains($"保留位置　「{retention.Location}」", text);
        Assert.Contains("不會自動清除", text);
        var restored = OperationText.Undo(retention.Restore, engine.Undo(retention.Restore, default));
        Assert.Contains($"來源　「{retention.Location}」", restored);
        Assert.Contains(@"目的地　「C:\杉林\幼苗」", restored);
        Assert.NotNull(_disk.Find(From + @"\幼苗"));
    }

    private sealed class RefuseCommit : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            if (record.Step == JournalStep.Committed) throw new IOException("private information");
        }
    }

    [Fact]
    public void ACompletedRenameAndAFailedJournalEntryAreBothReported()
    {
        var engine = new FileOperations(_disk, new RefuseCommit());
        var request = new OperationRequest(OperationKind.Rename, _disk.Choose(From, Name), null, "新芽.pdf.exe");
        var plan = engine.Prepare(request, default);
        var result = engine.Execute(plan, Confirm(plan), null, default);
        Assert.Equal(Outcome.Done, Assert.Single(result.Items).Outcome);
        Assert.NotNull(_disk.Find(From + @"\新芽.pdf.exe"));
        var text = OperationText.Item(plan, result, 0);
        Assert.Contains("改名完成", text);
        Assert.Contains("操作紀錄寫入失敗", text);
        Assert.Contains(@"目的地　「C:\杉林\新芽.pdf.exe」", text);
        Assert.Contains("最後的副檔名屬於程式檔", text);
        Assert.DoesNotContain("private information", text);
    }

    [Fact]
    public void ARecordingFailureCannotEraseTheDoubtAboutAnOpenCopy()
    {
        using var writer = new FakeFiles.Handle(_disk.Find(From + "\\" + Name)!, FakeFiles.Right.Write, FakeFiles.Right.All);
        var engine = new FileOperations(_disk, new RefuseCommit());
        var plan = engine.Prepare(Request(), default);
        var result = engine.Execute(plan, Confirm(plan), null, default);
        var item = Assert.Single(result.Items);
        Assert.True(item.NotRecorded);
        Assert.Equal(Reason.CopiedWhileOpen, item.Reason);
        var summary = OperationText.Summary(plan, result);
        Assert.Contains("複本可能不一致 1", summary);
        Assert.DoesNotContain("完成 1", summary);
        var text = OperationText.Item(plan, result, 0);
        Assert.Contains("複製時檔案正在使用，內容可能不一致", text);
        Assert.Contains("操作紀錄寫入失敗", text);
        Assert.DoesNotContain("private information", text);
    }

    private sealed class StopOnReadBack(CancellationTokenSource stop) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            if (value.Phase == OperationPhase.Comparing) stop.Cancel();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACopyWithTheSourceStillThereIsNeverCalledAMove(bool cancel)
    {
        _disk.AddVolume(@"D:\", 2);
        _disk.AddFolder(@"D:\", "山林");
        var engine = new FileOperations(_disk, _journal);
        using var stop = new CancellationTokenSource();
        var plan = engine.PrepareVerifiedMove(Request(OperationKind.Move, @"D:\山林"), default);
        // A source that cannot be removed stays beside its copy.
        _disk.AtChange = point => point == ChangePoint.Delete ? new(FsKind.AccessDenied, 5) : default;
        var result = engine.Execute(plan, Confirm(plan), cancel ? new StopOnReadBack(stop) : null, stop.Token);
        Assert.Equal(Outcome.CopiedSourceKept, Assert.Single(result.Items).Outcome);
        Assert.NotNull(_disk.Find(From + "\\" + Name));
        Assert.NotNull(_disk.Find(@"D:\山林\樹種.txt"));
        var text = OperationText.Item(plan, result, 0);
        Assert.Contains(cancel ? "核對已取消" : "無法安全移除來源", text);
        Assert.Contains("來源保留", text);
        Assert.DoesNotContain("移動完成", text);
        Assert.DoesNotContain("核對完成", text);
        Assert.DoesNotContain("完成 1", OperationText.Summary(plan, result));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"C:\溪谷\候選名稱")]
    public void AProposedRetentionIsNotAConfirmedLocation(string? possible)
    {
        var plan = new FileOperations(_disk, _journal).Prepare(new(OperationKind.CreateFolder, null, To, "新芽"), default);
        var item = new ItemResult(0, Outcome.Unknown, Reason.ConnectionLost, 53, null)
        {
            Retention = new(To + @"\新芽", possible, null),
        };
        var text = OperationText.Item(plan, new(plan.Id, [item]), 0);
        Assert.Contains(To + @"\新芽", text);
        if (possible is not null) Assert.Contains("另一個可能位置　「" + possible + "」", text);
        Assert.Contains("結果不明", text);
        Assert.Contains("勿重試", text);
        Assert.DoesNotContain("保留位置", text);
        Assert.DoesNotContain("可嘗試還原", text);
    }

    [Theory]
    [InlineData("~ff-1.tmp", @"C:\溪谷\~ff-1.tmp")]
    [InlineData(@"\\grove\share\~ff-2.tmp", @"\\grove\share\~ff-2.tmp")]
    [InlineData(@"D:\pine\~ff-3.tmp", @"D:\pine\~ff-3.tmp")]
    public void UncertainAlternateAndTemporaryNamesAreOnlyLocationsToInspect(string temp, string path)
    {
        var plan = new FileOperations(_disk, _journal).Prepare(Request(), default);
        var item = new ItemResult(0, Outcome.Unknown, Reason.VerificationLost, unchecked((int)0xC0000022), null)
        {
            TempLeft = temp, AlternateName = "樹種 (3).txt", NotRecorded = true,
        };
        var result = new OperationResult(plan.Id, [item]);
        var text = OperationText.Item(plan, result, 0);
        Assert.Contains(@"可能的目的地　「C:\溪谷\樹種 (3).txt」", text);
        Assert.Contains($"可能的暫存位置　「{path}」", text);
        Assert.Contains("0xC0000022", text);
        Assert.Contains("操作紀錄寫入失敗", text);
        Assert.DoesNotContain("已使用新名稱", text);
        Assert.DoesNotContain("複製完成", text);
        var summary = OperationText.Summary(plan, result);
        Assert.Contains("結果不明 1", summary);
        Assert.Contains("可能留下暫存檔", summary);
        Assert.DoesNotContain("使用新名稱", summary);
    }

    [Fact]
    public void ANameCannotSupplyANewStatusLineOrChangeTheDisplayedExtension()
    {
        var original = new FileOperations(_disk, _journal).Prepare(Request(), default);
        var plan = original with { Items = [original.Items[0] with { RelativePath = "芽🌱\u202Etxt.exe" }] };
        var item = new ItemResult(0, Outcome.Unknown, Reason.ContentsDiffer, 0, null)
        {
            AlternateName = "x\r\n\u2066.dat", TempLeft = "y\uD800\u2029.tmp",
        };
        var text = OperationText.Item(plan, new(plan.Id, [item]), 0);
        Assert.Contains("芽🌱□txt.exe", text);
        Assert.Contains("x□□□.dat", text);
        Assert.Contains("y�□.tmp", text);
        Assert.Contains("部分字元已替換", text);
        Assert.True(SafeNames.IsWellFormedUtf16(text));
        Assert.DoesNotContain(text, SafeNames.TurnsText);
        Assert.DoesNotContain('\r', text);
        Assert.DoesNotContain('\u2029', text);
    }

    [Fact]
    public void WarningsAreGroupedWithoutConvertingThemToAnswers()
    {
        var plan = new FileOperations(_disk, _journal).Prepare(Request(), default);
        Assert.Empty(OperationText.Warnings(plan));
        var all = Enum.GetValues<WarningKind>().Select(k => new Warning(k, 0)).ToArray();
        var text = OperationText.Warnings(plan with { Warnings = [.. all, new(WarningKind.KeepsOldPermissions, 1)] });
        Assert.Equal(all.Length, text.Split('\n').Length);
        Assert.Contains("2 項移動後會保留原有權限，可能", text);
        Assert.Contains("網際網路來源標記", text);
        Assert.Contains("永久刪除", text);
        Assert.Contains("硬連結", text);
        Assert.Contains("連結，將略過", text);
        Assert.Contains("正在使用", text);
        Assert.Contains("1 個檔案有自己設定的權限，移到別的磁碟後會改用目的資料夾的權限。", text);
    }

    [Fact]
    public void MixedResultsSeparateEveryOutcomeAndReportServerAndPermissionRisksOnce()
    {
        var original = new FileOperations(_disk, _journal).Prepare(Request(), default);
        var results = Enum.GetValues<Outcome>().Select((outcome, i) => new ItemResult(i, outcome, Reason.None, 0, null)).ToArray();
        var plan = original with { Items = results.Select(r => original.Items[0] with { Number = r.Number }).ToArray() };
        var batch = new OperationResult(plan.Id, results) { ServerChangesNotExcluded = true, TargetRightsUnread = true };
        var text = OperationText.Summary(plan, batch);
        foreach (var label in new[] { "結果不明", "移動中止，保留兩份", "失敗", "拒絕", "取消", "略過", "完成" })
            Assert.Contains(label + " 1", text);
        Assert.Equal(2, text.Split("伺服器").Length);
        Assert.Contains("無法讀取目的資料夾的權限", text);
        Assert.DoesNotContain("權限已變更", text);
        Assert.Contains("權限已變更", OperationText.Summary(plan, batch with { TargetRightsChanged = true, TargetRightsUnread = false }));
        Assert.Contains("核對各項結果", OperationText.Summary(plan, batch with { WorkerRestoreFailed = true }));
        Assert.Contains("拖入", OperationText.ReasonText(Reason.DropChanged));
        for (var i = 0; i < results.Length; i++) Assert.DoesNotContain("伺服器", OperationText.Item(plan, batch, i));
    }

    [Fact]
    public void AWorkerWarningDoesNotDiscardASuccessOrAppearOnOrdinaryCopies()
    {
        var plan = new FileOperations(_disk, _journal).Prepare(Request(), default);
        var done = new OperationResult(plan.Id, plan.Items.Select(i => new ItemResult(i.Number, Outcome.Done, Reason.None, 0, null)).ToArray());
        Assert.NotEmpty(done.Items);
        Assert.False(OperationText.BatchWarning(done));
        Assert.DoesNotContain("重新啟動", OperationText.Summary(plan, done));
        var uncertain = done with { WorkerRestoreFailed = true };
        Assert.True(OperationText.BatchWarning(uncertain));
        Assert.Contains("重新啟動", OperationText.Summary(plan, uncertain));
        Assert.Contains($"完成 {done.Items.Count}", OperationText.Summary(plan, uncertain));
    }

    [Fact]
    public void TheSummaryIsBoundedAndDoesNotListNames()
    {
        var original = new FileOperations(_disk, _journal).Prepare(Request(), default);
        const int count = 10_000;
        var plan = original with { Items = Enumerable.Range(0, count).Select(i => original.Items[0] with { Number = i }).ToArray() };
        var results = Enumerable.Range(0, count).Select(i => new ItemResult(i, Outcome.Failed, Reason.DiskFull, 112, null)).ToArray();
        var text = OperationText.Summary(plan, new(plan.Id, results));
        Assert.Contains($"失敗 {count:N0}", text);
        Assert.DoesNotContain(Name, text);
        Assert.True(text.Length < 100);
    }

    [Fact]
    public void AResultForAnotherPlanOrRowNeverChoosesAPath()
    {
        var plan = new FileOperations(_disk, _journal).Prepare(Request(), default);
        var done = new ItemResult(0, Outcome.Done, Reason.None, 0, null);
        var batch = new OperationResult(plan.Id, [done]);
        foreach (var other in new[] { batch with { Id = Guid.NewGuid() }, batch with { Items = [] },
            batch with { Items = [done with { Number = 1 }] } })
        {
            Assert.Contains("不符", OperationText.Summary(plan, other));
            Assert.Contains("不符", OperationText.Item(plan, other, 0));
            Assert.DoesNotContain(Name, OperationText.Item(plan, other, 0));
        }
        Assert.Contains("不符", OperationText.Item(plan, batch, -1));
        Assert.Contains("不符", OperationText.Item(plan, batch, 1));
    }

    [Fact]
    public void AnUndoResultCannotDescribeAnotherRequestOrAnOrdinaryOperation()
    {
        var engine = new FileOperations(_disk, _journal);
        var plan = engine.Prepare(new(OperationKind.Rename, _disk.Choose(From, Name), null, "幼苗.txt"), default);
        var forward = engine.Execute(plan, Confirm(plan), null, default);
        var record = Assert.Single(forward.Items).Undo;
        Assert.NotNull(record);
        var reverse = engine.Undo(record, default);
        Assert.Contains("復原完成", OperationText.Undo(record, reverse));
        Assert.Contains("不符", OperationText.Undo(record, forward));
        Assert.Contains("不符", OperationText.Undo(record with { }, reverse));
        var renamed = OperationText.Undo(record with { SourceName = "其他.txt" }, reverse);
        Assert.Contains("不符", renamed);
        Assert.DoesNotContain("其他", renamed);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Contains("已取消", OperationText.Undo(record, engine.Undo(record, stop.Token)));
    }

    [Theory]
    [InlineData(OperationKind.Rename)]
    [InlineData(OperationKind.CreateFolder)]
    public void ReportTheObservedSpellingOrTheActualAlternateBeforeTheRequestedName(OperationKind operation)
    {
        var engine = new FileOperations(_disk, _journal);
        var plan = operation == OperationKind.CreateFolder
            ? engine.Prepare(new(operation, null, From, "oak"), default)
            : engine.Prepare(new(operation, _disk.Choose(From, Name), null, "oak"), default);
        var item = Assert.Single(plan.Items);
        plan = plan with { Items = [item with { Conflict = new(item.Source, false) { ExistingName = "OAK" } }] };
        var skipped = new OperationResult(plan.Id, [new(0, Outcome.Skipped, Reason.NoAnswer, 0, null)]);
        Assert.Contains(@"操作前的同名項目　「C:\杉林\OAK」", OperationText.Item(plan, skipped, 0));
        var changed = new OperationResult(plan.Id, [new(0, Outcome.Done, Reason.None, 0, null) { AlternateName = "oak (2)" }]);
        Assert.Contains(@"目的地　「C:\杉林\oak (2)」", OperationText.Item(plan, changed, 0));
    }

    [Theory]
    [InlineData(OperationKind.Delete, 0, 0, "沒有可處理的項目。")]
    [InlineData(OperationKind.Copy, 2, 0, "要複製這 2 項嗎？")]
    [InlineData(OperationKind.Delete, 2, 0, "要刪除這 2 項嗎？")]
    [InlineData(OperationKind.Delete, 2, 1, "要刪除這 2 項嗎？其中 1 項將永久刪除。")]
    [InlineData(OperationKind.Delete, 2, 2, "要永久刪除這 2 項嗎？")]
    public void TheQuestionCountsOnlyPermanentItems(OperationKind kind, int available, int permanent, string expected) =>
        Assert.Equal(expected, OperationText.Question(kind, available, permanent));

    [Fact]
    public void EveryKnownReasonHasTextAndUnexpectedValuesFailClosed()
    {
        var unknown = OperationText.ReasonText((Reason)999);
        Assert.Empty(OperationText.ReasonText(Reason.None));
        foreach (var reason in Enum.GetValues<Reason>().Where(r => r != Reason.None))
        {
            var text = OperationText.ReasonText(reason);
            Assert.NotEmpty(text);
            Assert.NotEqual(unknown, text);
        }
        var plan = new FileOperations(_disk, _journal).Prepare(Request(), default);
        foreach (var outcome in new[] { Outcome.Done, (Outcome)999 })
        {
            var result = new OperationResult(plan.Id, [new(0, outcome, Reason.ContentsDiffer, 0, null)]);
            Assert.Contains("結果不明", OperationText.Item(plan, result, 0));
            Assert.Contains("結果不明 1", OperationText.Summary(plan, result));
        }
    }
}

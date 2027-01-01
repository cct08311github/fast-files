using FastFiles.App;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class SyncTextTests
{
    private static void EveryValue<T>(Func<T, string> words) where T : struct, Enum
    {
        var all = Enum.GetValues<T>();
        var said = all.Select(words).ToArray();
        Assert.All(said, text => Assert.False(string.IsNullOrWhiteSpace(text)));
        Assert.Equal(said.Length, said.Distinct().Count());
        Assert.Throws<ArgumentOutOfRangeException>(() => words((T)Enum.ToObject(typeof(T), 999)));
    }

    [Fact]
    public void AFailedRestoreStopsTheScanBeforeAnythingIsChanged()
    {
        Assert.Equal("無法確認已還原檔案讀取設定，掃描已停止。沒有變更任何檔案。",
            SyncText.Refusal(SyncRefusal.RestoreFailed));
    }

    [Fact]
    public void EveryRefusalKindOutcomeAndFilterHasItsOwnWords()
    {
        EveryValue<SyncRefusal>(SyncText.Refusal);
        EveryValue<SyncKind>(SyncText.Kind);
        EveryValue<SyncKind>(kind => SyncText.Why(kind, Reason.NotSupported));
        EveryValue<SyncOutcome>(SyncText.Outcome);
        EveryValue<SyncFilter>(SyncChoices.FilterName);
        Assert.EndsWith(OperationText.ReasonText(Reason.ReadOnlyTarget),
            SyncText.Why(SyncKind.NotReplaceable, Reason.ReadOnlyTarget));
    }

    private static SyncResult Result(SyncItem item, bool stopped = false, bool cancelled = false, bool complete = true) =>
        new([item], stopped, cancelled, stopped ? Reason.DiskFull : Reason.None) { ScanComplete = complete };

    private static SyncItem Item(SyncOutcome outcome, Reason reason = Reason.None, string? left = null, bool changed = false) =>
        new(0, outcome, reason, 0, left, changed);

    [Fact]
    public void CompleteIsSaidOnlyWhenNothingIsLeftToLookAt()
    {
        Assert.Equal("同步完成", SyncText.Title(Result(Item(SyncOutcome.Done))));
        foreach (var outcome in Enum.GetValues<SyncOutcome>().Where(o => o != SyncOutcome.Done))
            Assert.Equal("同步未完成", SyncText.Title(Result(Item(outcome))));
        Assert.Equal("同步未完成", SyncText.Title(Result(Item(SyncOutcome.Done), complete: false)));
        Assert.Equal("同步未完成", SyncText.Title(Result(Item(SyncOutcome.Done), stopped: true)));
        Assert.Equal("同步未完成", SyncText.Title(Result(Item(SyncOutcome.Done, left: @"C:\x\~ff-1.tmp"))));
        Assert.Equal("同步未完成", SyncText.Title(Result(Item(SyncOutcome.Done, changed: true))));
        Assert.Equal("已取消同步", SyncText.Title(Result(Item(SyncOutcome.NotStarted, Reason.Cancelled), true, true)));
    }

    [Fact]
    public void TheResultNamesWhatWasNotDoneAndWhereThingsWereLeft()
    {
        var rig = new SyncRig();
        rig.Disk.AddFile(SyncRig.A, "new.txt", "x");
        var scan = rig.Scan();
        var summary = SyncText.Summary(scan, Result(Item(SyncOutcome.Unknown, Reason.DiskFull), stopped: true));
        Assert.Contains("結果無法確認 1", summary);
        Assert.Contains("停止原因：" + OperationText.ReasonText(Reason.DiskFull), summary);
        Assert.Contains("請先核對檔案與操作紀錄，勿直接重做。", summary);
        Assert.DoesNotContain("再掃描一次", summary);
        Assert.Contains("再掃描一次", SyncText.Summary(scan, Result(Item(SyncOutcome.Done))));

        var left = SyncText.Item(scan, Item(SyncOutcome.NotDone, Reason.InUse, "C:\\brook\\kept\u202Ename"), false);
        Assert.StartsWith("未處理。" + OperationText.ReasonText(Reason.InUse), left);
        Assert.Contains("新增　「new.txt」", left);
        Assert.Contains("目的地　右窗格", left);
        Assert.Contains(@"留下的位置　「C:\brook\kept", left);
        Assert.DoesNotContain('\u202E', left);
        Assert.Contains("部分字元已替換顯示", left);
        var changed = Item(SyncOutcome.Done, changed: true);
        Assert.True(SyncText.Listed(changed));
        Assert.True(SyncText.Attention(changed));
        Assert.Contains("來源已變更", SyncText.Item(scan, changed, false));
        Assert.False(SyncText.Listed(Item(SyncOutcome.Done)));
    }

    [Theory]
    [InlineData(SyncOutcome.Done, Reason.None)]
    [InlineData(SyncOutcome.Done, Reason.JournalFailed)]
    [InlineData(SyncOutcome.DoneWhileOpen, Reason.CopiedWhileOpen)]
    [InlineData(SyncOutcome.NotDone, Reason.InUse)]
    public void WhatTheJournalDoesNotHaveIsNamedWhateverElseIsSaid(SyncOutcome outcome, Reason reason)
    {
        var rig = new SyncRig();
        rig.Disk.AddFile(SyncRig.A, "new.txt", "x");
        var scan = rig.Scan();
        var item = Item(outcome, reason) with { NotRecorded = true };
        Assert.True(SyncText.Listed(item));
        Assert.True(SyncText.Attention(item));
        var text = SyncText.Item(scan, item, false);
        Assert.StartsWith(SyncText.Outcome(outcome) + "。", text);
        Assert.Equal(2, text.Split(OperationText.ReasonText(Reason.JournalFailed)).Length);
        if (outcome == SyncOutcome.NotDone) Assert.Contains(OperationText.ReasonText(reason), text);
        Assert.Equal("同步未完成", SyncText.Title(Result(item)));
    }

    [Fact]
    public void AFinishedItemThatCouldNotBeRecordedIsNamed()
    {
        static SyncRig Make()
        {
            var rig = new SyncRig();
            rig.Disk.AddFile(SyncRig.A, "add", "new file");
            rig.Disk.AddFile(SyncRig.A, "change", "new content");
            rig.Disk.AddFile(SyncRig.B, "change", "old");
            rig.Disk.AddFolder(SyncRig.A, "made");
            return rig;
        }
        var first = Make();
        var calls = new Faulty(first.Disk, first.Log);
        var whole = first.Scan();
        new FileOperations(calls, calls).RunSync(whole, SyncRig.Runnable(whole), first.Checking, null, default);
        var named = 0;
        for (var at = 1; at <= calls.Calls; at++)
        {
            if (!calls.Names[at - 1].StartsWith("Journal ", StringComparison.Ordinal)) continue;
            var rig = Make();
            var scan = rig.Scan();
            var faulty = new Faulty(rig.Disk, rig.Log, at, Fault.Refused);
            var result = new FileOperations(faulty, faulty).RunSync(scan, SyncRig.Runnable(scan), rig.Checking, null, default);
            Assert.Equal(Reason.JournalFailed, result.StopReason);
            var unrecorded = result.Items.Where(item => item.NotRecorded).ToArray();
            Assert.NotEmpty(unrecorded);
            foreach (var item in unrecorded.Where(item => item.Outcome == SyncOutcome.Done))
            {
                named++;
                Assert.True(SyncText.Listed(item), $"call {at}");
                Assert.True(SyncText.Attention(item), $"call {at}");
                Assert.Contains(OperationText.ReasonText(Reason.JournalFailed), SyncText.Item(scan, item, false));
                Assert.Equal("同步未完成", SyncText.Title(result));
            }
        }
        Assert.True(named > 0);
    }

    [Fact]
    public void TheSecondQuestionSaysWhatCannotBeTakenBack()
    {
        Assert.Equal("要覆寫 3 個檔案嗎？", SyncText.OverwriteQuestion(3));
        var notice = SyncText.OverwriteNotice(0);
        Assert.Contains("原內容不能復原", notice);
        Assert.Contains("同名檔案", notice);
        Assert.Contains("附加資料", notice);
        Assert.DoesNotContain("較新", notice);
        Assert.Equal("其中 1 個目的地較新。\n" + notice, SyncText.OverwriteNotice(1));
    }
}

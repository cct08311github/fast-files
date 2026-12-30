using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class JournalTextTests
{
    private static JournalRow Row(JournalStep step) => new(Guid.NewGuid(), 2, Guid.NewGuid(), step,
        DateTime.UtcNow, "from", "a", "into", "b", null, false, false, false, false);

    [Theory]
    [InlineData(JournalStep.Intended, "準備操作")]
    [InlineData(JournalStep.TempComplete, "暫存檔寫入完成")]
    [InlineData(JournalStep.Committed, "目的項目已就位")]
    [InlineData(JournalStep.SourceRemoved, "來源已移除")]
    [InlineData(JournalStep.Finished, "操作完成")]
    [InlineData(JournalStep.Failed, "操作未完成")]
    [InlineData(JournalStep.Retaining, "準備保留資料夾")]
    [InlineData(JournalStep.Retained, "資料夾已保留")]
    [InlineData(JournalStep.SourceKept, "來源已保留")]
    public void DescribesTheRecordedStepWithoutGuessingTheCommand(JournalStep step, string title)
    {
        var row = Row(step);
        Assert.Equal(title, JournalText.Step(row));
        Assert.DoesNotContain("搬移成功", JournalText.Result(row, false));
        Assert.Contains("待查", JournalText.Result(row, true));
    }

    [Fact]
    public void AReplacementIntentAloneDoesNotProveEitherResult()
    {
        var pending = Row(JournalStep.TempComplete) with { ReplacementPlanned = true };
        Assert.Contains("可能已被覆寫", JournalText.Result(pending, true));
        Assert.Contains("勿直接重做", JournalText.Result(pending, true));
        Assert.DoesNotContain("可能已被覆寫", JournalText.Result(pending, false));
        Assert.DoesNotContain("覆寫", JournalText.Result(pending with { ReplacementPlanned = false }, true));
    }

    [Fact]
    public void AnUnverifiedCopyOrUnknownStepIsNotPresentedAsSuccess()
    {
        var row = Row(JournalStep.SourceKept);
        Assert.Contains("無法確認", JournalText.Result(row, false));
        Assert.Contains("來源仍保留", JournalText.Result(row with { ContentsVerified = true }, false));
        Assert.Contains("待查", JournalText.Result(row with { ContentsVerified = true }, true));
        Assert.Contains("待查", JournalText.Result(Row((JournalStep)999), false));
        Assert.Contains("未記載原因", JournalText.Result(Row(JournalStep.Failed), false));
        Assert.Contains("保留", JournalText.Step(Row(JournalStep.Finished) with { RetainsFolder = true }));
    }

    [Fact]
    public void AnEmptyPageAnUnreadableProfileAndAnExhaustedScanAreDistinct()
    {
        var missing = new JournalRuns([], JournalProblem.Unavailable);
        Assert.Contains("可能尚未建立", JournalText.Summary(missing, 1));
        Assert.Contains("權限", JournalText.Summary(missing, 1));
        Assert.DoesNotContain("尚未建立", JournalText.Summary(missing, 2));
        Assert.Contains("下一頁", JournalText.Summary(new JournalRuns([], JournalProblem.LimitReached), 1));
        Assert.Contains("找不到", JournalText.Summary(new JournalRuns([], JournalProblem.None), 1));
        Assert.Equal("時間不明", JournalText.Time(null));
        Assert.Equal("時間不明", JournalText.Time(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Unspecified)));
        var time = new DateTime(2026, 6, 17, 12, 13, 14, DateTimeKind.Utc);
        Assert.Equal(time.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            JournalText.Time(time));
    }

    [Theory]
    [InlineData(JournalProblem.None)]
    [InlineData(JournalProblem.LimitReached)]
    [InlineData(JournalProblem.Damaged)]
    [InlineData(JournalProblem.Unavailable)]
    public void NeverHidesEarlierPendingWorkOrClaimsTheFileIsComplete(JournalProblem problem)
    {
        var page = new JournalPage([], [], true, problem);
        var text = JournalText.Summary(page);
        Assert.Contains("前頁另有待查", text);
        Assert.DoesNotContain("尚無", text);
        Assert.DoesNotContain("全部完成", text);
        if (problem == JournalProblem.Damaged) Assert.Contains("殘缺", text);
        if (problem == JournalProblem.Unavailable) Assert.Contains("無法", text);
        if (problem == JournalProblem.LimitReached) Assert.Contains("下一頁", text);
        Assert.Contains("1 項待查", JournalText.Summary(page with { Unfinished = [Row(JournalStep.SourceRemoved)] }));
    }

    [Fact]
    public void LongDisplayFieldsDoNotHideAnEndingOrSplitATextElement()
    {
        Assert.Equal("a□□□.cmd", JournalText.Field("a\r\n\u202e.cmd"));
        var text = JournalText.Field("1234567🌱" + new string('a', 20_000) + "🌱123.cmd", 8);
        Assert.Equal("1234567…〔省略中段〕…123.cmd", text);
        Assert.True(SafeNames.IsWellFormedUtf16(text));
        Assert.Contains("省略", JournalText.Field("a" + new string('\u0300', 4_000)));
        Assert.True(JournalText.Field(new string('x', 32_767)).Length < 1_050);
    }

    private static JournalPages<JournalRuns> Reader(Func<CancellationToken, IEnumerable<JournalRuns>> open) =>
        new(open, page => page.Problem, new([], JournalProblem.Unavailable));

    [Fact]
    public async Task ABackStepKeepsOnlyOnePageAndNeverReopensAChangingFile()
    {
        var opened = 0;
        var closed = 0;
        IEnumerable<JournalRuns> Open(CancellationToken stop)
        {
            opened++;
            try
            {
                yield return new([], JournalProblem.LimitReached);
                yield return new([new(Guid.NewGuid(), null)], JournalProblem.LimitReached);
                yield return new([], JournalProblem.Damaged);
            }
            finally { closed++; }
        }
        await using var reader = Reader(Open);
        Assert.True(await reader.Next());
        Assert.True(reader.CanNext);
        Assert.False(reader.CanBack);
        Assert.True(await reader.Next());
        var middle = reader.Current;
        Assert.True(await reader.Next());
        Assert.Equal(1, closed);
        Assert.False(await reader.Next());
        Assert.True(reader.Back());
        Assert.Same(middle, reader.Current);
        Assert.Equal(2L, reader.Number);
        Assert.False(reader.Back());
        Assert.True(await reader.Next());
        Assert.Equal(JournalProblem.Damaged, reader.Current!.Problem);
        Assert.Equal(1, opened);
        Assert.True(await reader.Next(restart: true));
        Assert.Equal(2, opened);
        Assert.Equal(1L, reader.Number);
        Assert.False(reader.CanBack);
    }

    [Fact]
    public async Task FailureOnALaterPageCannotSilentlyRestartTheRunOrRevealItsException()
    {
        var opened = 0;
        IEnumerable<JournalRuns> Open(CancellationToken stop)
        {
            opened++;
            yield return new([], JournalProblem.LimitReached);
            throw new IOException("private-name");
        }
        await using var reader = Reader(Open);
        Assert.True(await reader.Next());
        Assert.True(await reader.Next());
        var page = Assert.IsType<JournalRuns>(reader.Current);
        Assert.Equal(JournalProblem.Unavailable, page.Problem);
        Assert.DoesNotContain("private-name", JournalText.Summary(page, reader.Number));
        Assert.False(await reader.Next());
        Assert.Equal(1, opened);
    }

    [Fact]
    public async Task UnexpectedReadErrorsCannotEscapeTheWindowOrLeakThePrivateMessage()
    {
        var events = new List<Exception>();
        static IEnumerable<JournalRuns> Open(CancellationToken stop)
        {
            yield return new([], JournalProblem.LimitReached);
            throw new InvalidOperationException("private-name");
        }
        await using var reader = new JournalPages<JournalRuns>(Open, page => page.Problem,
            new([], JournalProblem.Unavailable), error =>
            {
                events.Add(error);
                throw new IOException("report unavailable");
            });
        Assert.True(await reader.Next());
        Assert.True(await reader.Next());
        var page = Assert.IsType<JournalRuns>(reader.Current);
        Assert.Equal(JournalProblem.Unavailable, page.Problem);
        Assert.DoesNotContain("private-name", JournalText.Summary(page, reader.Number));
        Assert.IsType<InvalidOperationException>(Assert.Single(events));
        Assert.False(reader.CanNext);
    }

    [Fact]
    public async Task ClosingCancelsButDoesNotDisposeOrShowAReadInProgress()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var closed = 0;
        IEnumerable<JournalRuns> Open(CancellationToken stop)
        {
            try
            {
                started.TrySetResult(stop);
                release.Wait(TestContext.Current.CancellationToken);
                yield return new([], JournalProblem.None);
            }
            finally { Interlocked.Increment(ref closed); }
        }
        await using var reader = Reader(Open);
        var reading = reader.Next();
        Task closing;
        try
        {
            var stop = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(await reader.Next());
            Assert.False(await reader.Next(restart: true));
            closing = reader.DisposeAsync().AsTask();
            Assert.True(stop.IsCancellationRequested);
            Assert.False(closing.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref closed));
        }
        finally { release.Set(); }
        await closing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(await reading.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, closed);
        Assert.Null(reader.Current);
        Assert.False(reader.CanNext);
    }
}

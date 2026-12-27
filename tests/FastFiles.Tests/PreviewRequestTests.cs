using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public class PreviewRequestTests
{
    private static readonly TimeSpan Rest = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    // The tests release the debounce and deadline explicitly. There is no race with how busy the runner is.
    private sealed class Clock : TimeProvider
    {
        public sealed class Alarm(TimerCallback call, object? state, TimeSpan due) : ITimer
        {
            public TimeSpan Due => due;
            public bool Cancelled { get; private set; }
            public void Fire() { if (!Cancelled) call(state); }
            public void Dispose() => Cancelled = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        }

        public readonly List<Alarm> Timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new Alarm(callback, state, dueTime);
            Timers.Add(timer);
            return timer;
        }
    }

    private static PreviewTarget Target(string name = "tree.dat")
    {
        var entry = new FileEntry(name, 257, 638_800_000_000_000_000, FileAttributes.Archive)
        { Created = 638_700_000_000_000_000 };
        return new(Listing.Create([entry], default, true, folder: @"C:\Grove"), entry, null);
    }

    private static PreviewPage Good(long offset = 0) => new(offset, new byte[offset == 0 ? 256 : 1],
        new ItemStamp(new FileIdentity(1, 2), 257, 3, 4, FileAttributes.Archive, 0, 1), null);

    [Fact]
    public async Task Only_the_file_at_rest_is_read_and_its_first_stamp_is_used_again()
    {
        var clock = new Clock();
        var calls = new List<(Listing, FileEntry, long, ItemStamp?)>();
        var requests = new PreviewRequests((list, entry, offset, stamp, _) =>
        {
            calls.Add((list, entry, offset, stamp));
            return Good(offset);
        }, clock);
        var shown = new List<PreviewPage>();
        var pending = requests.Start(Target("old"), 0, null, true, () => true, shown.Add);
        var alarm = Assert.Single(clock.Timers);
        Assert.Equal(Rest, alarm.Due);
        var fresh = Target("new");
        var latest = requests.Start(fresh, 0, null, true, () => true, shown.Add);
        await pending;
        Assert.True(alarm.Cancelled);
        alarm.Fire();
        Assert.Empty(calls);
        Assert.Empty(shown);
        Assert.Equal(Rest, clock.Timers[1].Due);
        clock.Timers[1].Fire();
        await latest;
        var first = Assert.Single(shown);
        Assert.Equal((fresh.Listing, fresh.File!.Value, 0L, null), Assert.Single(calls));
        Assert.Equal(Deadline, clock.Timers[2].Due);
        await requests.Start(fresh, 256, first.Stamp, false, () => true, shown.Add);
        Assert.Equal(2, calls.Count);
        Assert.Equal((fresh.Listing, fresh.File.Value, 256L, first.Stamp), calls[1]);
        Assert.Equal(256, shown[1].Offset);
        Assert.Equal([Rest, Rest, Deadline, Deadline], clock.Timers.Select(t => t.Due));
        Assert.All(clock.Timers, t => Assert.True(t.Cancelled));
    }

    [Fact]
    public async Task A_failed_mode_restore_cannot_leave_a_shared_worker_or_affect_the_next_page()
    {
        var workers = new List<(Thread Thread, bool Pooled)>();
        var shown = new List<PreviewPage>();
        var requests = new PreviewRequests((_, _, offset, _, _) =>
        {
            var worker = Thread.CurrentThread;
            workers.Add((worker, worker.IsThreadPoolThread));
            return PreviewFile.InReadMode(mode => mode == 2 ? (sbyte)0 : workers.Count == 1 ? (sbyte)-1 : (sbyte)2,
                () => Good(offset), PreviewPage.Failed(PreviewFile.Unavailable));
        }, new Clock());
        await requests.Start(Target(), 0, null, false, () => true, shown.Add);
        await requests.Start(Target(), 0, null, false, () => true, shown.Add);

        Assert.Equal(2, workers.Count);
        Assert.All(workers, worker => Assert.False(worker.Pooled));
        Assert.NotSame(workers[0].Thread, workers[1].Thread);
        Assert.Equal(2, shown.Count);
        Assert.Equal(PreviewPage.Failed(PreviewFile.Unavailable), shown[0]);
        Assert.Null(shown[1].Problem);
        Assert.NotNull(shown[1].Stamp);
    }

    [Fact]
    public async Task Stale_or_refused_target_does_not_reach_the_worker()
    {
        var clock = new Clock();
        var reads = 0;
        var requests = new PreviewRequests((_, _, _, _, _) => { reads++; return Good(); }, clock);
        var shown = new List<PreviewPage>();
        var target = Target();
        await requests.Start(target with { File = null, Problem = "多選" }, 0, null, true, () => true, shown.Add);
        Assert.Equal(PreviewPage.Failed("多選"), Assert.Single(shown));
        Assert.Empty(clock.Timers);
        var left = requests.Start(target, 0, null, true, () => false, shown.Add);
        Assert.Single(clock.Timers).Fire();
        await left;
        await requests.Start(target, 0, null, false, () => false, shown.Add);
        var stopped = requests.Start(target, 0, null, true, () => true, shown.Add);
        requests.Stop();
        requests.Stop();
        await stopped;
        Assert.Equal(0, reads);
        Assert.Single(shown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blocked_read_cannot_overlap_a_new_read_or_deliver_late(bool timeout)
    {
        var clock = new Clock();
        var begun = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var reads = 0;
        var requests = new PreviewRequests((_, file, _, _, stop) =>
        {
            Interlocked.Increment(ref reads);
            if (file.Name == "slow")
            {
                begun.TrySetResult(stop);
                release.Wait(TestContext.Current.CancellationToken);
            }
            return Good();
        }, clock);
        var shown = new List<PreviewPage>();
        var old = requests.Start(Target("slow"), 0, null, false, () => true, shown.Add);
        Task next;
        try
        {
            var firstToken = await begun.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            if (timeout) Assert.Single(clock.Timers).Fire();
            else requests.Stop();
            await old.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.True(firstToken.IsCancellationRequested);
            if (timeout) Assert.Contains("逾時", Assert.Single(shown).Problem);
            else Assert.Empty(shown);
            var waiting = requests.Start(Target("waiting"), 0, null, false, () => true, shown.Add);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(Deadline, clock.Timers[1].Due);
            clock.Timers[1].Fire();
            await waiting.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.Contains("逾時", shown.Last().Problem);
            next = requests.Start(Target("fresh"), 0, null, false, () => true, shown.Add);
            Assert.False(next.IsCompleted);
            Assert.Equal(1, reads);
        }
        finally { release.Set(); }
        await next.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Equal(2, reads);
        Assert.NotNull(Assert.Single(shown, page => page.Problem is null).Stamp);
        Assert.Null(shown.Last().Problem);
    }

    [Theory]
    [InlineData(@"C:\Grove")]
    [InlineData(@"C:\Glen")]
    public async Task A_waiting_request_rechecks_the_listing_after_refresh_or_navigation(string folder)
    {
        var chosen = Target();
        var shown = chosen;
        var clock = new Clock();
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var read = 0;
        var requests = new PreviewRequests((_, _, _, _, _) =>
        {
            Interlocked.Increment(ref read);
            begun.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
            return Good();
        }, clock);
        var results = new List<PreviewPage>();
        var old = requests.Start(Target("slow"), 0, null, false, () => true, results.Add);
        Task queued;
        try
        {
            await begun.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            queued = requests.Start(chosen, 0, null, false, () => chosen == shown, results.Add);
            await old.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            Assert.False(queued.IsCompleted);
            shown = chosen with { Listing = Listing.Create([chosen.File!.Value], default, true, folder: folder) };
        }
        finally { release.Set(); }
        await queued.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        Assert.Equal(1, read);
        Assert.Empty(results);
    }

    [Fact]
    public async Task Failure_between_acquiring_the_slot_and_starting_a_worker_does_not_block_the_next_read()
    {
        var clock = new Clock();
        var reads = 0;
        var requests = new PreviewRequests((_, _, _, _, _) => { reads++; return Good(); }, clock);
        var checks = 0;
        bool Current() => ++checks == 1 ? true : throw new InvalidOperationException();
        var shown = new List<PreviewPage>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => requests.Start(Target(), 0, null, false, Current, shown.Add));
        Assert.Equal(0, reads);
        Assert.Empty(shown);
        var next = requests.Start(Target(), 0, null, false, () => true, shown.Add);
        try { await next.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); }
        finally { requests.Stop(); }
        Assert.Equal(1, reads);
        Assert.NotNull(Assert.Single(shown).Stamp);
    }

    [Fact]
    public async Task Stopping_inside_the_last_view_check_must_not_present_the_page()
    {
        var requests = new PreviewRequests((_, _, _, _, _) => Good(), new Clock());
        var shown = new List<PreviewPage>();
        var checks = 0;
        await requests.Start(Target(), 0, null, false, () =>
        {
            if (++checks == 3) requests.Stop();
            return true;
        }, shown.Add);
        Assert.Equal(3, checks);
        Assert.Empty(shown);
    }

    [Fact]
    public async Task A_different_view_drops_the_answer_and_io_errors_never_show_exception_text()
    {
        var shown = new List<PreviewPage>();
        var current = true;
        var requests = new PreviewRequests((_, file, _, _, _) =>
        {
            if (file.Name == "left") { current = false; return Good(); }
            if (file.Name == "error") throw new IOException("must not appear");
            return Good();
        }, new Clock());
        await requests.Start(Target("left"), 0, null, false, () => current, shown.Add);
        Assert.Empty(shown);
        await requests.Start(Target("error"), 0, null, false, () => true, shown.Add);
        Assert.Equal(PreviewPage.Failed(PreviewFile.Unavailable), Assert.Single(shown));
        await requests.Start(Target(), 0, null, false, () => true, shown.Add);
        Assert.NotNull(shown[1].Stamp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReadErrorIsReportedButTheFailurePageRemainsTheSame(bool throws)
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new PreviewRequests((_, _, _, _, _) => throws
            ? throw new IOException("leaf.txt") : PreviewPage.Failed(PreviewFile.Unavailable), new Clock())
        {
            Reports = new DiagnosticEvents(() =>
            {
                attempted.TrySetResult();
                throw new UnauthorizedAccessException();
            })
        };
        var shown = new List<PreviewPage>();
        await requests.Start(Target(), 0, null, false, () => true, shown.Add);
        Assert.Equal(PreviewFile.Unavailable, Assert.Single(shown).Problem);
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportingATimeoutDoesNotAskForASecondDecisionAboutTheSamePage(bool report)
    {
        var clock = new Clock();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var requests = new PreviewRequests((_, _, _, _, _) =>
        {
            started.TrySetResult();
            try { release.Wait(TestContext.Current.CancellationToken); return Good(); }
            finally { finished.TrySetResult(); }
        }, clock)
        {
            Reports = report ? new DiagnosticEvents(() =>
            {
                attempted.TrySetResult();
                throw new UnauthorizedAccessException();
            }) : null
        };
        var shown = new List<PreviewPage>();
        var decisions = 0;
        var work = requests.Start(Target(), 0, null, false, () => ++decisions <= 3, shown.Add);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(clock.Timers).Fire();
            await work.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, decisions);
            Assert.Contains("逾時", Assert.Single(shown).Problem);
            if (report) await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            release.Set();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}

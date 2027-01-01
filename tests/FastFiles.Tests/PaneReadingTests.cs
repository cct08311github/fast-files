using System.Text.RegularExpressions;
using FastFiles.App;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class PaneReadingTests
{
    private const string Folder = @"C:\Grove";
    private static readonly Listing Old = Listing.Create([new("leaf", 1, 2, default)], default, true, folder: Folder);

    [Fact]
    public void AFailedReadBlocksOpeningAFileButStillAllowsNavigation()
    {
        var read = new PaneReading();
        var folder = new FileEntry("branch", 0, 0, FileAttributes.Directory);
        var file = Old[0];
        var complete = Listing.Create([folder, file], default, true, folder: Folder);
        Check(complete, OpenTarget.File);
        read.Begin(false);
        read.Fail("離線。", complete.Count);
        Check(complete, OpenTarget.Refused);
        read.Begin(false);
        Check(complete, OpenTarget.Refused);
        var partial = Listing.Create([folder, file], default, false, "中斷。", Folder);
        Assert.True(read.Finish(complete, partial));
        Check(partial, OpenTarget.Refused);
        read.Begin(false);
        Assert.True(read.Finish(partial, complete));
        Check(complete, OpenTarget.File);

        void Check(Listing listing, OpenTarget expectedFile)
        {
            Assert.Equal(OpenTarget.None, read.Open(listing, false, null));
            Assert.Equal(OpenTarget.Parent, read.Open(listing, true, null));
            Assert.Equal(OpenTarget.Folder, read.Open(listing, false, folder));
            Assert.Equal(expectedFile, read.Open(listing, false, file));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailureBlocksEvenThePreviousCompleteListingUntilARefreshSucceeds(bool threw)
    {
        var read = new PaneReading();
        Assert.True(read.Ready(Old, Folder));
        read.Begin(false);
        Assert.False(read.Ready(Old, Folder));
        if (threw) read.Fail("離線。", Old.Count);
        else Assert.False(read.Finish(Old, Listing.Create([], default, false, "離線。", Folder)));
        Assert.False(read.Busy);
        Assert.False(read.Ready(Old, Folder));
        Assert.True(read.Failed(Old));
        Assert.Equal("離線。目前顯示的是上次的內容。", read.Stale);
        Assert.Equal("離線。目前顯示的是上次的內容。無法拖出項目，請先重新整理。", read.Warning(Old));
        read.Begin(false);
        Assert.True(read.Failed(Old));
        Assert.False(read.Ready(Old, Folder));
        read.Cancel();
        Assert.False(read.Ready(Old, Folder));
        read.Begin(false);
        var empty = Listing.Create([], default, true, folder: Folder);
        Assert.True(read.Finish(Old, empty));
        Assert.True(read.Ready(empty, Folder));
        Assert.False(read.Failed(empty));
        Assert.Null(read.Stale);
        Assert.Null(read.Warning(empty));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResumingBeforeTheCacheIsShownRetainsEarlierRowsOnReadFailure(bool threw)
    {
        var memory = new FolderMemory();
        memory.Keep(Folder, Old);
        var read = new PaneReading();
        var placeholder = Listing.Create([], default);
        read.Begin(true);
        var waiting = read.Earlier(memory, Folder, placeholder, newFolder: true, fresh: false, search: false);
        Assert.NotNull(waiting);
        read.Cancel();
        read.Begin(false);
        var shown = read.Earlier(memory, Folder, placeholder, newFolder: false, fresh: false, search: false);
        Assert.NotNull(shown);
        Assert.Same(waiting, shown);
        Assert.False(shown.Complete);
        Assert.Equal("leaf", shown[0].Name);
        read.EarlierShown();
        Assert.False(read.Ready(shown, Folder));
        if (threw) read.Fail("離線。", shown.Count);
        else Assert.False(read.Finish(shown, Listing.Create([], default, false, "離線。", Folder)));
        Assert.True(read.Failed(shown));
        Assert.False(read.Ready(shown, Folder));
        Assert.Equal("離線。目前顯示的是上次的內容。", read.Stale);
        read.Begin(false);
        Assert.Null(read.Earlier(memory, Folder, placeholder, false, false, false));
        var empty = Listing.Create([], default, true, folder: Folder);
        Assert.True(read.Finish(shown, empty));
        Assert.True(read.Ready(empty, Folder));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ASearchOrFreshReadCannotInheritOrLeaveAPendingCache(bool fresh, bool search)
    {
        var memory = new FolderMemory();
        memory.Keep(Folder, Old);
        var read = new PaneReading();
        var placeholder = Listing.Create([], default);
        read.Begin(true);
        Assert.Null(read.Earlier(memory, Folder, placeholder, true, fresh, search));
        read.Cancel();
        read.Begin(false);
        Assert.Null(read.Earlier(memory, Folder, placeholder, false, false, false));

        read.Begin(true);
        Assert.NotNull(read.Earlier(memory, Folder, placeholder, true, false, false));
        read.Cancel();
        read.Begin(false);
        Assert.Null(read.Earlier(memory, Folder, placeholder, false, fresh, search));
        Assert.Null(read.Earlier(memory, Folder, placeholder, false, false, false));
    }

    [Fact]
    public void AWaitingCacheOnlyFillsAPlaceholderForTheSameFolder()
    {
        var memory = new FolderMemory();
        memory.Keep(Folder, Old);
        var read = new PaneReading();
        var placeholder = Listing.Create([], default);
        foreach (var shown in new[] { Old, Old.AsEarlier(), Listing.Create([], default, true, folder: Folder),
            Listing.Create([], default, false, "離線。", Folder), Listing.Create([], default, false, folder: Folder) })
        {
            WaitForCache();
            Assert.Null(read.Earlier(memory, Folder, shown, false, false, false));
        }
        WaitForCache();
        Assert.Null(read.Earlier(memory, @"C:\grove", placeholder, false, false, false));
        WaitForCache();
        read.Reset();
        read.Begin(false);
        Assert.Null(read.Earlier(memory, Folder, placeholder, false, false, false));

        void WaitForCache()
        {
            read.Begin(true);
            Assert.NotNull(read.Earlier(memory, Folder, placeholder, true, false, false));
            read.Cancel();
            read.Begin(false);
        }
    }

    [Fact]
    public void OnlyAPartActuallyShownDuringThisReadIsDescribedAsNew()
    {
        var read = new PaneReading();
        var cached = Old.AsEarlier();
        read.Begin(true);
        Assert.False(read.TakesPart(true, cached.Count, 0));
        read.Fail("離線。", cached.Count);
        Assert.Equal("離線。目前顯示的是上次的內容。", read.Stale);

        var partial = Listing.Create([new("bud", 3, 4, default)], default, false, folder: Folder);
        read.Begin(true);
        Assert.True(read.TakesPart(true, cached.Count, partial.Count));
        read.PartShown();
        var sorted = PaneReading.InOrder(partial, new(SortColumn.Size, true));
        read.Fail("中斷。", sorted.Count);
        Assert.Equal("中斷。目前只顯示這次讀到的部分內容。", read.Stale);
        Assert.Equal("中斷。目前只顯示這次讀到的部分內容。無法拖出項目，請先重新整理。", read.Warning(sorted));
        Assert.False(read.Ready(sorted, Folder));
        Assert.False(read.TakesPart(true, 1, 5));
        read.Begin(false);
        Assert.False(read.Finish(sorted, Listing.Create([], default, false, "離線。", Folder)));
        Assert.Equal("離線。目前顯示的是上次的內容。", read.Stale);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailedRetryAfterAPausedSortKeepsTheRequestedOrderWithoutAuthorizingTheRows(bool threw)
    {
        var read = new PaneReading();
        var old = Listing.Create([new("oak", 3, 1, default), new("ash", 1, 2, default)],
            new(SortColumn.Name, false), true, folder: Folder);
        var wanted = new SortOrder(SortColumn.Size, true);
        using var stop = new CancellationTokenSource();
        read.Begin(false);
        stop.Cancel();
        read.Cancel();
        Assert.False(PaneReading.Current(1, 1, true, stop.Token));
        read.Begin(false);
        Assert.False(PaneReading.Current(1, 2, false, stop.Token));
        if (threw) read.Fail("離線。", old.Count);
        else Assert.False(read.Finish(old, Listing.Create([], wanted, false, "離線。", Folder)));
        var shown = PaneReading.InOrder(old.AsEarlier(), wanted);
        Assert.Equal(wanted, shown.Order);
        Assert.Equal("oak", shown[0].Name);
        Assert.Equal("ash", old[0].Name);
        Assert.False(shown.Complete);
        Assert.False(read.Ready(shown, Folder));
        Assert.True(read.Failed(shown));
        Assert.Equal("離線。目前顯示的是上次的內容。", read.Stale);
        Assert.Same(shown, PaneReading.InOrder(shown, new(SortColumn.Unsorted, false)));
    }

    [Fact]
    public void AReadFailureExplainsWhyPreviewAndComparisonCannotStart()
    {
        var read = new PaneReading();
        Assert.Equal(PreviewFile.Changed, read.PreviewProblem(Old.AsEarlier(), false));
        read.Begin(false);
        Assert.Equal("正在更新清單…", read.PreviewProblem(Old, false));
        read.Fail("離線。", Old.Count);
        Assert.Equal("清單讀取失敗，請重新整理後再預覽。", read.PreviewProblem(Old, false));
        Assert.Equal("清單讀取失敗，請重新整理後再比對。", read.PreviewProblem(Old, true));
        read.Begin(false);
        Assert.Equal("正在更新清單…", read.PreviewProblem(Old, false));
        var partial = Listing.Create([new("bud", 3, 4, default)], default, false, "離線。", Folder);
        Assert.True(read.Finish(Old, partial));
        Assert.Equal("清單讀取失敗，請重新整理後再預覽。", read.PreviewProblem(partial, false));
        Assert.False(read.Ready(partial, Folder));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ReorderingDuringARefreshNeverPublishesACompleteOldSnapshot(bool sortFirst, bool threw)
    {
        var read = new PaneReading();
        var old = Listing.Create(Enumerable.Range(0, 1024).Select(i => new FileEntry($"row-{i}", i, 0, default)).ToArray(),
            new(SortColumn.Name, false), true, folder: Folder);
        var wanted = new SortOrder(SortColumn.Size, true);
        Assert.Same(old, read.ForSort(old));
        read.Begin(false);
        // Capture the input before the large sort leaves the UI thread. Pick which result arrives first.
        var input = read.ForSort(old);
        var shown = old;
        if (sortFirst) shown = PaneReading.InOrder(input, wanted);
        if (threw) read.Fail("離線。", shown.Count);
        else Assert.False(read.Finish(shown, Listing.Create([], wanted, false, "離線。", Folder)));
        var previous = shown;
        var fallback = PaneReading.InOrder(previous.AsEarlier(), wanted);
        if (!sortFirst) shown = PaneReading.InOrder(input, wanted);
        Assert.False(shown.Complete);
        if (ReferenceEquals(previous, shown)) shown = fallback;
        Assert.Equal(wanted, shown.Order);
        Assert.Equal("row-1023", shown[0].Name);
        Assert.False(shown.Complete);
        Assert.True(old.Complete);
        Assert.False(read.Ready(shown, Folder));
        Assert.Equal(OpenTarget.Refused, read.Open(shown, false, shown[0]));
        Assert.Equal("離線。目前顯示的是上次的內容。無法拖出項目，請先重新整理。", read.Warning(shown));
        Assert.False(read.ForSort(old).Complete);
        Assert.Same(shown, read.ForSort(shown));
        read.Begin(false);
        var fresh = Listing.Create([new("new", 1, 0, default)], wanted, true, folder: Folder);
        Assert.True(read.Finish(shown, fresh));
        Assert.True(read.Ready(fresh, Folder));
        Assert.Same(fresh, read.ForSort(fresh));
        Assert.Null(read.Warning(fresh));
    }

    [Fact]
    public void FailureWithRowsShowsTheNewPartialContentAndItsOwnWarning()
    {
        var read = new PaneReading();
        read.Begin(false);
        read.Fail("中斷。", Old.Count);
        read.Begin(false);
        var partial = Listing.Create([new("bud", 3, 4, default)], default, false, "離線。", Folder);
        Assert.True(read.Finish(Old, partial));
        Assert.True(read.Failed(partial));
        Assert.False(read.Ready(partial, Folder));
        Assert.Null(read.Stale);
        Assert.Equal("離線。無法拖出項目，請先重新整理。", read.Warning(partial));
        Assert.False(read.TakesPart(true, 1, 2));
    }

    [Fact]
    public void AnEmptyPaneDoesNotClaimToShowOldContentOrCarryAnErrorIntoAnotherFolder()
    {
        var read = new PaneReading();
        read.Begin(true);
        var problem = Listing.Create([], default, false, "離線。", Folder);
        Assert.True(read.Finish(Listing.Empty, problem));
        Assert.True(read.Failed(problem));
        Assert.Null(read.Stale);
        Assert.Equal("離線。", read.Warning(problem));
        read.Begin(false);
        read.Fail("中斷。", 0);
        Assert.Equal("中斷。", read.Stale);
        read.Begin(true);
        Assert.Null(read.Stale);
        Assert.True(read.Busy);
        read.Reset();
        Assert.False(read.Busy);
        Assert.False(read.Ready(Listing.Empty, ""));
    }

    [Fact]
    public void OnlyTheSameFolderAndACompleteSuccessfulListingMayBeUsed()
    {
        var read = new PaneReading();
        Assert.False(read.Ready(Old, @"C:\grove"));
        Assert.False(read.Ready(Old.AsEarlier(), Folder));
        Assert.False(read.Ready(Listing.Create([], default, true, "離線。", Folder), Folder));
        Assert.False(read.Ready(Listing.Create([], default, true, folder: ""), ""));
        Assert.False(read.Ready(Listing.Empty, Folder));
    }

    [Fact]
    public void APartialResultCannotShrinkTheListingOrReplaceTheFinalReading()
    {
        var read = new PaneReading();
        read.Begin(true);
        Assert.True(read.TakesPart(false, 0, 1));
        Assert.False(read.TakesPart(true, 10, 2));
        Assert.True(read.TakesPart(true, 10, 10));
        Assert.True(read.TakesPart(true, 10, 11));
        Assert.True(read.Finish(Old, Old));
        Assert.False(read.TakesPart(true, 1, 20));
        read.Begin(false);
        read.Cancel();
        Assert.False(read.TakesPart(false, 0, 11));
    }

    [Fact]
    public void AChangeOfVisitAPauseOrCancellationKeepsAnOldErrorOffTheScreen()
    {
        using var stop = new CancellationTokenSource();
        Assert.True(PaneReading.Current(7, 7, false, stop.Token));
        Assert.False(PaneReading.Current(7, 8, false, stop.Token));
        Assert.False(PaneReading.Current(7, 7, true, stop.Token));
        stop.Cancel();
        Assert.False(PaneReading.Current(7, 7, false, stop.Token));
    }

    [Theory]
    [InlineData(7, false, false, true)]
    [InlineData(8, false, false, false)]
    [InlineData(7, true, false, false)]
    [InlineData(7, false, true, false)]
    public async Task TheReaderReportsUnexpectedErrorsBeforeDecidingWhetherToUpdateThePane(
        int latest, bool paused, bool cancelled, bool current)
    {
        var read = new PaneReading();
        read.Begin(false);
        var exception = new IOException("sample");
        var events = new List<string>();
        var update = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new CancellationToken(cancelled);
        var handling = PaneReading.HandleError(exception, stop, error =>
        {
            Assert.Same(exception, error);
            events.Add("report");
        }, () =>
        {
            events.Add("current");
            return PaneReading.Current(7, latest, paused, stop);
        }, () =>
        {
            events.Add("failure");
            read.Fail("離線。", Old.Count);
            return update.Task;
        });
        Assert.Equal(!current, handling.IsCompleted);
        update.SetResult();
        await handling;
        Assert.Equal(current ? new[] { "report", "current", "failure" } : new[] { "report", "current" }, events);
        Assert.Equal(current, read.Failed(Old));
        Assert.Equal(!current, read.Busy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyCancellationRequestedByTheReaderIsSilent(bool requested)
    {
        var stop = new CancellationToken(requested);
        var exception = new OperationCanceledException(stop);
        var events = new List<string>();
        await PaneReading.HandleError(exception, stop, error =>
        {
            Assert.Same(exception, error);
            events.Add("report");
        }, () =>
        {
            events.Add("current");
            return true;
        }, () =>
        {
            events.Add("failure");
            return Task.CompletedTask;
        });
        if (requested) Assert.Empty(events);
        else Assert.Equal(["report", "current", "failure"], events);
    }

    // Wiring only. The cases above exercise the handler. The Windows probe calls PaneView.CheckReading on a real pane.
    [Fact]
    public void PaneViewSourceWiresReadAllToTheSharedErrorHandler()
    {
        var source = Source.Method(File.ReadAllText(Path.Combine(Source.App, "PaneView.cs")), "async Task ReadAll()");
        Assert.True(Wired(source));
        var renamed = Regex.Replace(source, @"\b(e|error|stop|Current)\b", "local_$1");
        Assert.True(Wired(renamed.Replace("HandleError(", "HandleError (\n", StringComparison.Ordinal)));
        Assert.False(Wired(source.Replace("ReadingFailed", "AnotherAction", StringComparison.Ordinal)));
        Assert.False(Wired(source.Replace("DiagnosticStage.Interface", "DiagnosticStage.Unknown", StringComparison.Ordinal)));
        Assert.False(Wired("catch ( OperationCanceledException ) { }" + source));

        static bool Wired(string text)
        {
            var compact = Regex.Replace(Regex.Replace(text, @"//[^\r\n]*", ""), @"\s+", "");
            var call = Regex.Match(compact,
                @"catch\(Exception(?<caught>\w+)\)\{awaitPaneReading\.HandleError\(\k<caught>,(?<token>\w+)," +
                @"static(?<report>\w+)=>Program\.Reports\?\.Report\(DiagnosticStage\.Interface,\k<report>\)," +
                @"(?<current>\w+),ReadingFailed\);\}");
            return call.Success && !compact.Contains("catch(OperationCanceledException", StringComparison.Ordinal)
                && compact.Contains($",{call.Groups["token"].Value},Program.Reports)", StringComparison.Ordinal)
                && compact.Contains($"if(!{call.Groups["current"].Value}())return;", StringComparison.Ordinal);
        }
    }
}

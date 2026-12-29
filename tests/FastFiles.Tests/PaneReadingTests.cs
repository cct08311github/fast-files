using FastFiles.App;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class PaneReadingTests
{
    private const string Folder = @"C:\Grove";
    private static readonly Listing Old = Listing.Create([new("leaf", 1, 2, default)], default, true, folder: Folder);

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

    [Fact]
    public void TheReaderReportsUnexpectedErrorsBeforeDecidingWhetherToUpdateThePane()
    {
        var source = File.ReadAllText(Path.Combine(Source.App, "PaneView.cs")).ReplaceLineEndings("\n");
        var cancelled = source.IndexOf("catch (OperationCanceledException) when (stop.IsCancellationRequested) { }", StringComparison.Ordinal);
        Assert.True(cancelled >= 0);
        var report = source.IndexOf("Program.Reports?.Report(DiagnosticStage.Interface, e);", cancelled, StringComparison.Ordinal);
        Assert.True(report > cancelled);
        var publish = source.IndexOf("if (Current()) await ReadingFailed();", cancelled, StringComparison.Ordinal);
        Assert.True(publish > report);
        Assert.DoesNotContain("Current()", source[cancelled..report]);
    }
}

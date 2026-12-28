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
    public void AChangeOfVisitAPauseOrCancellationDiscardsEvenAnError()
    {
        using var stop = new CancellationTokenSource();
        Assert.True(PaneReading.Current(7, 7, false, stop.Token));
        Assert.False(PaneReading.Current(7, 8, false, stop.Token));
        Assert.False(PaneReading.Current(7, 7, true, stop.Token));
        stop.Cancel();
        Assert.False(PaneReading.Current(7, 7, false, stop.Token));
    }
}

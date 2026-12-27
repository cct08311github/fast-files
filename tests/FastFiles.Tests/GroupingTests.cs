using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class GroupingTests
{
    private static Listing Folder(string start) => Listing.Create(
        [new FileEntry(start + "1", 1, 1, FileAttributes.Normal), new FileEntry(start + "2", 1, 2, FileAttributes.Normal)], new SortOrder(SortColumn.Name, false));

    private static readonly VersionGroups None = new([], []);

    [Fact]
    public async Task Cancellation_inside_the_grouper_is_a_failure_while_the_current_listing_still_wants_results()
    {
        var listing = Folder("leaf");
        var grouping = new Grouping();
        var notes = 0;
        var shown = 0;
        grouping.Start(listing, (_, _) => throw new OperationCanceledException(), () => listing, _ => shown++, () => notes++);
        await grouping.Done;
        Assert.True(grouping.Failed);
        Assert.Equal((0, 1), (shown, notes));
    }

    [Fact]
    public async Task A_failure_for_a_folder_that_was_left_is_not_told()
    {
        var (first, second) = (Folder("a"), Folder("b"));
        var shown = first;
        var grouping = new Grouping();
        var said = 0;
        using var gate = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        grouping.Start(first, (_, _) =>
        {
            started.Set();
            gate.Wait(TestContext.Current.CancellationToken);
            throw new InvalidOperationException();
        }, () => shown, _ => { }, () => said++);
        var old = grouping.Done;
        var limit = TimeSpan.FromSeconds(15);
        try
        {
            Assert.True(started.Wait(limit, TestContext.Current.CancellationToken));
            shown = second;
            grouping.Start(second, (_, _) => None, () => shown, _ => { }, () => said++);
            await grouping.Done.WaitAsync(limit, TestContext.Current.CancellationToken);
        }
        finally { gate.Set(); }
        await old.WaitAsync(limit, TestContext.Current.CancellationToken);
        Assert.False(grouping.Failed);
        Assert.Equal(0, said);
    }

    [Fact]
    public async Task A_failure_in_finding_or_in_showing_is_noted_and_never_lost_in_the_task()
    {
        var listing = Folder("a");
        var grouping = new Grouping();
        var said = 0;
        grouping.Start(listing, (_, _) => throw new InvalidOperationException(), () => listing, _ => { }, () => said++);
        await grouping.Done;
        Assert.True(grouping.Failed);
        grouping.Start(listing, (_, _) => None, () => listing, _ => throw new InvalidOperationException(), () => said++);
        await grouping.Done;
        Assert.True(grouping.Failed);
        Assert.Equal(2, said);
    }
}

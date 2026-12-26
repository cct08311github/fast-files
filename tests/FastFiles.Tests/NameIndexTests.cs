using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class NameIndexTests
{
    [Fact]
    public void A_hit_retains_the_kind_that_was_seen_when_the_name_was_indexed()
    {
        var index = new NameIndex("root");
        var parent = index.Add("leaf", -1, folder: true);
        var child = index.Add("leaf", parent);
        var found = index.Search(new NameFilter("leaf"));
        Assert.Equal([parent, child], found);
        Assert.True(index.IsFolder(parent));
        Assert.False(index.IsFolder(child));
        Assert.Equal(Path.Combine("root", "leaf", "leaf"), index.PathOf(child));
    }

    [Fact]
    public void A_cancelled_search_cannot_return_even_an_empty_or_partly_collected_result()
    {
        var index = new NameIndex("root");
        for (var i = 0; i < 4000; i++) index.Add("maple report 20261226", -1);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Assert.Throws<OperationCanceledException>(() => NameFilter.Collect(4, 1, (_, _, found) =>
        {
            found.Add(1);
            stop.Cancel();
        }, stop.Token));
        Assert.Throws<OperationCanceledException>(() => index.Search(new NameFilter(""), stop.Token));
        Assert.Throws<OperationCanceledException>(() => index.Search(new NameFilter("maple"), stop.Token));
        Assert.Equal(4000, index.Search(new NameFilter("maple")).Length);
    }

    [Fact]
    public void A_search_word_cannot_cross_the_boundary_between_two_names()
    {
        var index = new NameIndex("root");
        var first = new string('a', 220);
        var second = new string('b', 210);
        index.Add(first, -1);
        index.Add(second, -1);
        Assert.Empty(index.Search(new NameFilter(first + "\0" + second)));
        Assert.Empty(index.Search(new NameFilter("a\0b")));
        Assert.Equal([0], index.Search(new NameFilter(first)));
        Assert.Equal([1], index.Search(new NameFilter(second)));
    }

    [Fact]
    public void An_invalid_root_has_no_hits_or_fallback_folder()
    {
        var index = NameIndex.Build("leaf\0oak", null, TestContext.Current.CancellationToken);
        Assert.Equal(1, index.Skipped);
        Assert.Equal(0, index.Count);
        Assert.Empty(index.Search(new NameFilter("leaf")));
    }

    [Fact]
    public void Cancellation_during_the_last_folder_never_returns_a_partial_index()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var missing = Path.Combine(AppContext.BaseDirectory, "no-such-fixture-" + Guid.NewGuid());
        Assert.Throws<OperationCanceledException>(() => NameIndex.Build(missing, _ => stop.Cancel(), stop.Token));
    }
}

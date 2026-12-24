using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class RecentCacheTests
{
    private sealed class Value : IDisposable
    {
        public int Disposed { get; private set; }
        public void Dispose() => Disposed++;
    }

    private static Value[] Fill(RecentCache<int, Value> cache, int from, int count)
    {
        var values = new Value[count];
        for (var i = 0; i < count; i++) cache.Add(from + i, values[i] = new Value());
        return values;
    }

    [Fact]
    public void WhatWasUsedSinceTheLastTrimSurvivesTheNext()
    {
        var cache = new RecentCache<int, Value>(2);
        var used = Fill(cache, 0, 1)[0];
        Fill(cache, 1, 2);
        cache.Trim();
        Assert.True(cache.TryGet(0, out _));
        Fill(cache, 10, 3);
        cache.Trim();
        Assert.Equal(0, used.Disposed);
        Assert.True(cache.TryGet(0, out var found));
        Assert.Same(used, found);
    }

    [Fact]
    public void WhatIsNotUsedIsDisposedOnceAfterTwoTurns()
    {
        var cache = new RecentCache<int, Value>(2);
        var old = Fill(cache, 0, 3);
        cache.Trim();
        Assert.All(old, v => Assert.Equal(0, v.Disposed));
        Fill(cache, 10, 3);
        cache.Trim();
        Assert.All(old, v => Assert.Equal(1, v.Disposed));
        Assert.False(cache.TryGet(0, out _));
        Fill(cache, 20, 3);
        cache.Trim();
        cache.Clear();
        Assert.All(old, v => Assert.Equal(1, v.Disposed));
    }

    [Fact]
    public void MoreThanTheLimitInOneRoundAllStay()
    {
        var cache = new RecentCache<int, Value>(3);
        for (var round = 0; round < 5; round++)
        {
            var values = Fill(cache, round * 100, 20);
            cache.Trim();
            Assert.All(values, v => Assert.Equal(0, v.Disposed));
        }
    }

    [Fact]
    public void UpToTheLimitNothingIsEverDisposed()
    {
        var cache = new RecentCache<int, Value>(3);
        var values = Fill(cache, 0, 3);
        for (var i = 0; i < 4; i++) cache.Trim();
        Assert.All(values, v => Assert.Equal(0, v.Disposed));
        for (var i = 0; i < values.Length; i++)
        {
            Assert.True(cache.TryGet(i, out var found));
            Assert.Same(values[i], found);
        }
    }

    [Fact]
    public void GettingFromTheOlderGroupNeitherDisposesNorCopies()
    {
        var cache = new RecentCache<int, Value>(1);
        var values = Fill(cache, 0, 2);
        cache.Trim();
        Assert.True(cache.TryGet(0, out var first));
        Assert.True(cache.TryGet(0, out var second));
        Assert.Same(values[0], first);
        Assert.Same(values[0], second);
        Assert.All(values, v => Assert.Equal(0, v.Disposed));
        cache.Clear();
        Assert.All(values, v => Assert.Equal(1, v.Disposed));
    }

    [Fact]
    public void ClearDisposesBothGroupsOnce()
    {
        var cache = new RecentCache<int, Value>(1);
        var older = Fill(cache, 0, 2);
        cache.Trim();
        var recent = Fill(cache, 10, 1);
        cache.Clear();
        cache.Clear();
        Assert.All(older.Concat(recent), v => Assert.Equal(1, v.Disposed));
        Assert.False(cache.TryGet(0, out _));
        Assert.False(cache.TryGet(10, out _));
    }
}

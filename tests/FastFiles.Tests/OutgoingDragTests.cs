using FastFiles.App;
using Xunit;

namespace FastFiles.Tests;

public sealed class OutgoingDragTests
{
    private sealed class Item(Action? onDispose = null) : IDisposable
    {
        internal int Releases { get; private set; }
        public void Dispose()
        {
            Releases++;
            onDispose?.Invoke();
        }
    }

    private static OutgoingDrag<Item> Window() => new(() => Assert.Fail("Unexpected provider error"));

    [Fact]
    public void AnEmptyOrCancelledPreparationCannotStart()
    {
        var window = Window();
        var drag = Assert.IsType<OutgoingDrag<Item>.Attempt>(window.Begin(1));
        Assert.True(window.Busy);
        Assert.Null(window.Begin(1));
        Assert.True(drag.Received(null));
        Assert.False(drag.Start());
        var one = new Item();
        Assert.True(drag.Received(one));
        window.Cancel();
        Assert.False(drag.Start());
        Assert.Empty(drag.Items);
        Assert.False(window.Busy);
        window.Cancel();
        drag.Dispose();
        Assert.Equal(1, one.Releases);
    }

    [Fact]
    public async Task AProviderAnswerAfterCancellationCannotReplaceOrEndTheNextDrag()
    {
        var window = Window();
        var answer = new TaskCompletionSource<Item>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new Item();
        var late = new Item();
        var other = new Item();
        var first = Prepare();
        Assert.False(first.IsCompleted);
        window.Cancel();
        Assert.Equal(1, held.Releases);
        using var second = Assert.IsType<OutgoingDrag<Item>.Attempt>(window.Begin(1));
        Assert.True(second.Received(other));
        answer.SetResult(late);
        Assert.False(await first);
        Assert.Equal(1, late.Releases);
        Assert.Equal(0, other.Releases);
        Assert.True(window.Busy);
        Assert.True(second.Start());
        Assert.Same(other, Assert.Single(second.Items));

        async Task<bool> Prepare()
        {
            using var drag = Assert.IsType<OutgoingDrag<Item>.Attempt>(window.Begin(1));
            Assert.True(drag.Received(held));
            return drag.Received(await answer.Task) && drag.Start();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LosingCaptureWhileDraggingKeepsAllItemsUntilThePlatformReturns(bool failed)
    {
        var window = Window();
        var one = new Item();
        var two = new Item();
        var late = new Item();

        if (failed) Assert.Throws<IOException>(Send);
        else Send();

        Assert.False(window.Busy);
        Assert.Equal((1, 1, 1), (one.Releases, two.Releases, late.Releases));

        void Send()
        {
            using var drag = Assert.IsType<OutgoingDrag<Item>.Attempt>(window.Begin(1));
            Assert.True(drag.Received(one));
            Assert.True(drag.Received(null));
            Assert.True(drag.Received(two));
            Assert.True(drag.Start());
            window.Cancel();
            Assert.True(drag.Current);
            Assert.True(window.Busy);
            Assert.Null(window.Begin(1));
            Assert.False(drag.Received(late));
            Assert.False(drag.Start());
            Assert.Equal([one, two], drag.Items);
            Assert.Equal((0, 0, 1), (one.Releases, two.Releases, late.Releases));
            if (failed) throw new IOException();
        }
    }

    [Fact]
    public void AThrowingProviderCannotKeepTheOtherItemsOrReleaseANewDrag()
    {
        var errors = 0;
        var window = new OutgoingDrag<Item>(() => errors++);
        OutgoingDrag<Item>.Attempt? second = null;
        var first = Assert.IsType<OutgoingDrag<Item>.Attempt>(window.Begin(1));
        var broken = new Item(() =>
        {
            second = window.Begin(1);
            throw new IOException();
        });
        var other = new Item();
        Assert.True(first.Received(broken));
        Assert.True(first.Received(other));
        window.Cancel();
        Assert.Equal((1, 1, 1), (errors, broken.Releases, other.Releases));
        first.Dispose();
        Assert.NotNull(second);
        Assert.True(second.Current);
        Assert.True(window.Busy);
        second.Dispose();
        Assert.False(window.Busy);
    }
}

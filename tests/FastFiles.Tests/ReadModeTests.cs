using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class ReadModeTests
{
    [Theory]
    [InlineData(-1, 2, false, false)]
    [InlineData(0, -1, true, false)]
    [InlineData(1, 0, true, false)]
    [InlineData(1, 2, true, true)]
    [InlineData(2, 2, true, true)]
    public void A_mode_error_never_allows_a_preview_or_comparison_to_be_published(
        int initial, int restored, bool read, bool success)
    {
        var worker = Environment.CurrentManagedThreadId;
        var calls = new List<sbyte>();
        int reads = 0;
        var result = PreviewFile.InReadMode(Change, Read, "unavailable");
        Assert.Equal(success ? "result" : "unavailable", result);
        Assert.Equal(read ? 1 : 0, reads);
        Assert.Equal(read ? new sbyte[] { 2, (sbyte)initial } : [2], calls.ToArray());

        sbyte Change(sbyte mode)
        {
            Assert.Equal(worker, Environment.CurrentManagedThreadId);
            calls.Add(mode);
            return (sbyte)(calls.Count == 1 ? initial : restored);
        }

        string Read()
        {
            reads++;
            Assert.Equal(worker, Environment.CurrentManagedThreadId);
            Assert.Single(calls);
            return "result";
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void No_further_read_runs_after_a_failed_restore_even_when_a_read_threw(bool throws)
    {
        var calls = new List<sbyte>();
        var file = new Bytes([1]);
        var inputs = new FileComparison.ReadSession((_, _) => file, value =>
        {
            calls.Add(value);
            if (value == 2) return 1;
            Assert.True(file.Closed);
            return -1;
        });
        var error = new IOException();

        bool Read()
        {
            return inputs.Inspect(open =>
            {
                using var held = open("folder", "file");
                Assert.Same(file, held);
                if (throws) throw error;
                return true;
            });
        }

        if (throws) Assert.Same(error, Assert.Throws<IOException>(() => Read()));
        else Assert.False(Read());
        Assert.True(inputs.RestoreFailed);
        Assert.False(inputs.Inspect<bool>(_ => throw new InvalidOperationException()));
        Assert.Equal(new sbyte[] { 2, 1 }, calls);
    }

    [Fact]
    public void An_entry_failure_does_not_read_or_prevent_a_later_attempt()
    {
        var calls = new List<sbyte>();
        var inputs = new FileComparison.ReadSession((_, _) => null, value =>
        {
            calls.Add(value);
            return (sbyte)(calls.Count == 1 ? -1 : value == 2 ? 0 : 2);
        });
        Assert.False(inputs.Inspect<bool>(_ => throw new InvalidOperationException()));
        Assert.False(inputs.RestoreFailed);
        Assert.True(inputs.Inspect(_ => true));
        Assert.Equal(new sbyte[] { 2, 2, 0 }, calls);
    }

    [Fact]
    public void A_throw_during_restoration_also_stops_the_session()
    {
        var inputs = new FileComparison.ReadSession((_, _) => null,
            value => value == 2 ? (sbyte)1 : throw new EntryPointNotFoundException());
        Assert.Throws<EntryPointNotFoundException>(() => inputs.Inspect(_ => true));
        Assert.True(inputs.RestoreFailed);
        Assert.False(inputs.Inspect(_ => true));
    }

    [Fact]
    public void Even_a_failed_read_attempts_restoration_and_preserves_the_original_error()
    {
        var calls = new List<sbyte>();
        var error = new IOException();
        var failed = false;
        var actual = Assert.Throws<IOException>(() => PreviewFile.InReadMode(
            value => { calls.Add(value); return 0; }, () => throw error, false, () => failed = true));
        Assert.Same(error, actual);
        Assert.True(failed);
        Assert.Equal(new sbyte[] { 2, 0 }, calls.ToArray());
    }

    [Fact]
    public void A_cancelled_content_batch_is_unavailable_if_its_mode_was_lost()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var file = new Bytes("seed"u8.ToArray());
        var listing = Listing.Create([file.Entry("one")], default, true, folder: @"C:\Grove");
        var inputs = new FileComparison.ReadSession((_, _) => { stop.Cancel(); return file; },
            value => (sbyte)(value == 2 ? 1 : -1));
        var part = ContentSearch.FindPart(listing, TextQuery.Create("seed", false), stop.Token, null, inputs, null,
            ContentSearch.HitLimit, 0, Timeout.InfiniteTimeSpan, null);
        Assert.True(file.Closed);
        Assert.True(inputs.RestoreFailed);
        Assert.Equal(ContentSearch.State.Unavailable, part.Result.Status);
        Assert.True(part.Result.Hits.IsDefaultOrEmpty);
        Assert.Equal(0, part.Next);
    }
}

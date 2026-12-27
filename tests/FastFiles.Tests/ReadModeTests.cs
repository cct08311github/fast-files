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

    [Fact]
    public void Even_a_failed_read_attempts_restoration_and_preserves_the_original_error()
    {
        var calls = new List<sbyte>();
        var error = new IOException();
        var actual = Assert.Throws<IOException>(() => PreviewFile.InReadMode(
            value => { calls.Add(value); return 0; }, () => throw error, false));
        Assert.Same(error, actual);
        Assert.Equal(new sbyte[] { 2, 0 }, calls.ToArray());
    }
}

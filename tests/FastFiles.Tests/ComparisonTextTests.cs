using FastFiles.App;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class ComparisonTextTests
{
    [Theory]
    [InlineData(true, true, "上窗格")]
    [InlineData(false, true, "下窗格")]
    [InlineData(true, false, "左窗格")]
    [InlineData(false, false, "右窗格")]
    public void Labels_follow_the_pane_arrangement(bool left, bool stacked, string label) =>
        Assert.Equal(label, ComparisonText.Side(left, stacked));

    [Theory]
    [InlineData(ComparisonKind.Equal, "內容相同")]
    [InlineData(ComparisonKind.SameFile, "是同一個檔案")]
    [InlineData(ComparisonKind.Cancelled, "已取消比對")]
    [InlineData(ComparisonKind.Unknown, "無法確認比對結果")]
    public void Identity_is_separate_from_equal_main_streams(ComparisonKind kind, string text)
    {
        foreach (var length in new[] { 0, 1, 200_000_001, long.MaxValue })
            Assert.Equal(text, ComparisonText.Describe(new(kind), length, length));
    }

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(1, 0, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(5, 5, 4)]
    [InlineData(65536, 65537, 65536)]
    [InlineData(long.MaxValue, long.MaxValue, long.MaxValue - 1)]
    public void Positions_for_people_are_one_based_including_a_missing_byte(long a, long b, long at) =>
        Assert.Equal($"第一處差異在第 {at + 1:N0} 個位元組",
            ComparisonText.Describe(new(ComparisonKind.Different, at), a, b));

    [Theory]
    [InlineData(ComparisonKind.Different, null, 1, 1)]
    [InlineData(ComparisonKind.Different, -1L, 3, 4)]
    [InlineData(ComparisonKind.Different, 0L, 0, 0)]
    [InlineData(ComparisonKind.Different, 5L, 4, 6)]
    [InlineData(ComparisonKind.Different, long.MaxValue, long.MaxValue, long.MaxValue)]
    [InlineData(ComparisonKind.SameFile, null, 3, 4)]
    [InlineData(ComparisonKind.SameFile, 0L, 4, 4)]
    [InlineData(ComparisonKind.Equal, 0L, 4, 4)]
    [InlineData(ComparisonKind.Equal, null, -1, -1)]
    [InlineData(ComparisonKind.Equal, null, 1, 2)]
    [InlineData((ComparisonKind)99, null, 5, 5)]
    public void Contradictory_data_cannot_display_a_verdict(ComparisonKind kind, long? offset, long a, long b) =>
        Assert.Equal("無法確認比對結果", ComparisonText.Describe(new(kind, offset), a, b));
}

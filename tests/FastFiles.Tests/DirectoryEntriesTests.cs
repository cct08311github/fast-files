using System.Buffers.Binary;
using System.Text;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public class DirectoryEntriesTests
{
    private static byte[] Entry(string name, uint next = 0)
    {
        var data = new byte[72];
        BinaryPrimitives.WriteUInt32LittleEndian(data, next);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(60), (uint)Encoding.Unicode.GetBytes(name, data.AsSpan(68)));
        return data;
    }

    [Fact]
    public void Dots_are_allowed_once_in_either_order_across_pages()
    {
        var first = new DirectoryEntries();
        Assert.True(first.Read([.. Entry(".", 72), .. Entry("..")]).Ok);
        Assert.False(first.Read(Entry(".")).Ok);
        var second = new DirectoryEntries();
        Assert.True(second.Read(Entry("..")).Ok);
        Assert.True(second.Read(Entry(".")).Ok);
        Assert.False(second.Read(Entry("..")).Ok);
    }

    [Theory]
    [InlineData(".a")]
    [InlineData("𠮷")]
    [InlineData("葉")]
    [InlineData("a.")]
    [InlineData("．")]
    public void Any_other_name_is_a_child(string name)
    {
        var scan = new DirectoryEntries();
        Assert.Equal(FsKind.NotEmpty, scan.Read([.. Entry(".", 72), .. Entry("..", 72), .. Entry(name)]).Kind);
    }

    [Fact]
    public void ExpectedNamesAreMatchedExactlyOnceAcrossPages()
    {
        var scan = new DirectoryEntries();
        HashSet<string> expected = new(StringComparer.Ordinal) { "x", "𠮷", "葉" };
        Assert.True(scan.Read([.. Entry("葉", 72), .. Entry(".")], expected).Ok);
        Assert.Equal(["x", "𠮷"], expected.Order(StringComparer.Ordinal));
        Assert.True(scan.Read([.. Entry("..", 72), .. Entry("𠮷", 72), .. Entry("x")], expected).Ok);
        Assert.Empty(expected);
        Assert.Equal(FsKind.ProofLost, scan.Read(Entry("x"), expected).Kind);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("𠮷")]
    public void AnExpectedNameCannotAppearTwiceOnOnePage(string name)
    {
        HashSet<string> expected = new(StringComparer.Ordinal) { name };
        var error = new DirectoryEntries().Read([.. Entry(name, 72), .. Entry(name)], expected);
        Assert.Equal(FsKind.ProofLost, error.Kind);
        Assert.Empty(expected);
    }

    [Fact]
    public void JustTheTwoDotsMatchAnEmptySet()
    {
        HashSet<string> expected = new(StringComparer.Ordinal);
        var scan = new DirectoryEntries();
        Assert.True(scan.Read([.. Entry(".", 72), .. Entry("..")], expected).Ok);
        Assert.Empty(expected);
        Assert.Equal(FsKind.ProofLost, scan.Read(Entry("x"), expected).Kind);
    }

    [Theory]
    [InlineData("X")]
    [InlineData("．")]
    [InlineData("xx")]
    [InlineData(".")]
    [InlineData("..")]
    public void AnotherSpellingOrASecondDotEntryCannotMatch(string unexpected)
    {
        var scan = new DirectoryEntries();
        HashSet<string> expected = new(StringComparer.Ordinal) { "x" };
        Assert.True(scan.Read([.. Entry(".", 72), .. Entry("..")], expected).Ok);
        var kind = unexpected is "." or ".." ? FsKind.Other : FsKind.ProofLost;
        Assert.Equal(kind, scan.Read(Entry(unexpected), expected).Kind);
        Assert.Equal("x", Assert.Single(expected));
    }

    [Fact]
    public void All_truncations_of_two_complete_entries_are_rejected()
    {
        byte[] data = [.. Entry(".", 72), .. Entry("..")];
        for (var length = 0; length < data.Length; length++)
            Assert.False(new DirectoryEntries().Read(data.AsSpan(0, length)).Ok);
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(0, 69)]
    [InlineData(0, 71)]
    [InlineData(0, 144)]
    [InlineData(0, -1)]
    [InlineData(60, 0)]
    [InlineData(60, 3)]
    [InlineData(60, 6)]
    [InlineData(60, -2)]
    public void Malformed_lengths_cannot_end_the_check(int at, int value)
    {
        byte[] data = [.. Entry(".", 72), .. Entry("..")];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(at), value);
        Assert.False(new DirectoryEntries().Read(data).Ok);
    }
}

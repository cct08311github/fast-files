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

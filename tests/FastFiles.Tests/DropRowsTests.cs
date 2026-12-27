using System.Buffers.Binary;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class DropRowsTests
{
    private static byte[] Row(string name, FileAttributes attributes = FileAttributes.Archive, long length = 41)
    {
        var bytes = new byte[(68 + name.Length * 2 + 7) & ~7];
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), 123);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), 456);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(40), length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(56), (uint)attributes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(60), Encoding.Unicode.GetBytes(name, bytes.AsSpan(68)));
        return bytes;
    }

    private static DropRows One() => new(ExplorerDrop.Read(ExplorerDropTests.Files(@"C:\fruit\pear"))!);

    [Fact]
    public void Only_the_requested_rows_in_drag_order_across_complete_pages()
    {
        var drop = ExplorerDrop.Read(ExplorerDropTests.Files(@"C:\fruit\梨", @"C:\fruit\pear"));
        Assert.NotNull(drop);
        var scan = new DropRows(drop);
        var first = Row(".", FileAttributes.Directory);
        var other = Row("lemon", FileAttributes.Offline);
        BinaryPrimitives.WriteInt32LittleEndian(first, first.Length);
        BinaryPrimitives.WriteInt32LittleEndian(other, other.Length);
        Assert.True(scan.Add([.. first, .. other, .. Row("pear")], default));
        Assert.True(scan.Add(Row("other"), default));
        Assert.True(scan.Add(Row("梨", FileAttributes.ReadOnly, 0), default));
        var found = scan.Finish();
        Assert.NotNull(found);
        Assert.Equal(new[]
        {
            new FileEntry("梨", 0, DateTime.FromFileTimeUtc(456).Ticks, FileAttributes.ReadOnly)
            { Created = DateTime.FromFileTimeUtc(123).Ticks },
            new FileEntry("pear", 41, DateTime.FromFileTimeUtc(456).Ticks, FileAttributes.Archive)
            { Created = DateTime.FromFileTimeUtc(123).Ticks },
        }, found);
        Assert.Null(scan.Finish());
        Assert.False(scan.Add(Row("other"), default));
    }

    [Theory]
    [InlineData("pear")]
    [InlineData("PEAR")]
    [InlineData("Pear")]
    public void Even_a_twin_on_the_last_page_invalidates_the_earlier_match(string other)
    {
        var scan = One();
        Assert.True(scan.Add(Row("pear"), default));
        Assert.False(scan.Add(Row(other), default));
        Assert.Null(scan.Finish());
        Assert.False(scan.Add(Row("pear"), default));
    }

    [Fact]
    public void A_missing_or_differently_spelt_name_cannot_match()
    {
        var scan = One();
        Assert.True(scan.Add(Row("apple"), default));
        Assert.Null(scan.Finish());
        scan = One();
        Assert.False(scan.Add(Row("PEAR"), default));
        Assert.Null(scan.Finish());
    }

    [Theory]
    [InlineData(FileAttributes.Directory)]
    [InlineData(FileAttributes.Offline)]
    [InlineData(FileAttributes.ReparsePoint)]
    [InlineData(FileAttributes.Device)]
    [InlineData(FileAttributes.Encrypted)]
    [InlineData((FileAttributes)0x40000)]
    [InlineData((FileAttributes)0x400000)]
    public void A_nonordinary_file_is_refused_before_data_access(FileAttributes attributes)
    {
        var scan = One();
        Assert.False(scan.Add(Row("pear", attributes | FileAttributes.Archive), default));
        Assert.Null(scan.Finish());
    }

    [Theory]
    [InlineData(8, 0)]
    [InlineData(8, -1)]
    [InlineData(8, long.MaxValue)]
    [InlineData(24, 0)]
    [InlineData(24, -1)]
    [InlineData(24, long.MaxValue)]
    [InlineData(40, -1)]
    public void An_unusable_time_or_length_invalidates_the_drop(int offset, long value)
    {
        var scan = One();
        var row = Row("pear");
        BinaryPrimitives.WriteInt64LittleEndian(row.AsSpan(offset), value);
        Assert.False(scan.Add(row, default));
        Assert.Null(scan.Finish());
    }

    [Fact]
    public void A_truncated_or_cancelled_later_page_cannot_leave_a_valid_result()
    {
        var last = Row("other");
        for (var i = 0; i < 68 + 2 * 5; i++)
        {
            var scan = One();
            Assert.True(scan.Add(Row("pear"), default));
            Assert.False(scan.Add(last.AsSpan(0, i), default));
            Assert.Null(scan.Finish());
        }
        var cancelled = One();
        Assert.True(cancelled.Add(Row("pear"), default));
        Assert.False(cancelled.Add(last, new CancellationToken(true)));
        Assert.Null(cancelled.Finish());
    }

    [Theory]
    [InlineData(0, -8)]
    [InlineData(0, 7)]
    [InlineData(0, 72)]
    [InlineData(0, 80)]
    [InlineData(0, 81)]
    [InlineData(0, 1048576)]
    [InlineData(60, 0)]
    [InlineData(60, 7)]
    [InlineData(60, 14)]
    [InlineData(60, -1)]
    public void Invalid_chain_or_name_sizes_invalidate_the_whole_logical_page(int field, int value)
    {
        var row = Row("pear");
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(field), value);
        var scan = One();
        Assert.False(scan.Add(row, default));
        Assert.Null(scan.Finish());
    }

    [Fact]
    public void The_simultaneous_handle_limit_is_checked_before_disk_access()
    {
        string[] paths = Enumerable.Range(0, DropInspection.HandleLimit + 1).Select(i => $@"C:\fruit\leaf{i}").ToArray();
        var fits = ExplorerDrop.Read(ExplorerDropTests.Files(paths[..^1]));
        var oversized = ExplorerDrop.Read(ExplorerDropTests.Files(paths));
        Assert.NotNull(oversized);
        Assert.True(DropInspection.CanInspect(fits, @"D:\basket", default));
        Assert.False(DropInspection.CanInspect(oversized, @"D:\basket", default));
        Assert.Null(DropInspection.Inspect(oversized, @"D:\basket", default, _ => Assert.Fail("Unexpected disk access.")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"C:\fruit")]
    [InlineData(@"c:\FRUIT")]
    [InlineData(@"\\host\share")]
    [InlineData(@"D:\..\fruit")]
    [InlineData("D:\\a\u200Db")]
    public void An_unusable_or_unchanged_destination_never_supplies_a_snapshot(string? target)
    {
        var drop = ExplorerDrop.Read(ExplorerDropTests.Files(@"C:\fruit\pear"));
        Assert.NotNull(drop);
        Assert.True(DropInspection.CanInspect(drop, @"D:\basket", default));
        Assert.False(DropInspection.CanInspect(drop, target, default));
        Assert.False(DropInspection.CanInspect(drop, @"D:\basket", new CancellationToken(true)));
        Assert.False(DropInspection.CanInspect(null, @"D:\basket", default));
        Assert.Null(DropInspection.Inspect(drop, target, default, _ => Assert.Fail("Unexpected disk access.")));
        Assert.Null(DropInspection.Inspect(drop, @"D:\basket", new CancellationToken(true), _ => Assert.Fail("Unexpected disk access.")));
        Assert.Null(DropInspection.Inspect(null, @"D:\basket", default, _ => Assert.Fail("Unexpected disk access.")));
    }
}

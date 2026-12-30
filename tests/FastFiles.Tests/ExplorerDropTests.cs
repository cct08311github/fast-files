using System.Buffers.Binary;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class ExplorerDropTests
{
    private const int Header = 20;

    private static byte[] Block(string text, int gap = 0, int padding = 0)
    {
        var offset = Header + gap;
        var bytes = new byte[offset + Encoding.Unicode.GetByteCount(text) + padding];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, offset);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 1);
        Encoding.Unicode.GetBytes(text, bytes.AsSpan(offset));
        return bytes;
    }

    internal static byte[] Files(params string[] paths) => Block(string.Join('\0', paths) + "\0\0");

    [Fact]
    public void The_actual_copy_export_round_trips_in_selection_order_without_retaining_the_buffer()
    {
        const string folder = @"C:\果園";
        string[] names = ["梨𠮷.txt", "apple 👩‍💻.bin"];
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "果園");
        disk.AddFile(folder, names[1]);
        disk.AddFile(folder, "unselected");
        disk.AddFile(folder, names[0]);
        var journal = new MemoryJournal();
        var engine = new FileOperations(disk, journal);
        var selection = disk.Choose(folder, names);
        var saved = engine.CapturePasteSelection(OperationKind.Copy, selection, default, out var why);
        Assert.Equal(Reason.None, why);
        Assert.NotNull(saved);
        var ticket = PasteTicket.Begin(OperationKind.Copy, selection, 73, 51)?.Complete(saved, 73, 51);
        Assert.NotNull(ticket);
        var bytes = ticket.FileDrop();
        var drop = ExplorerDrop.Read(bytes);
        Array.Clear(bytes);
        Assert.NotNull(drop);
        Assert.Equal(folder, drop.Folder);
        Assert.Equal(names, drop.Names);
        Assert.Empty(journal.Records);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void A_drive_root_retains_its_separator_and_the_exact_spelling_of_each_name()
    {
        var drop = ExplorerDrop.Read(Files(@"d:\a b", @"d:\é", "d:\\e\u0301"));
        Assert.NotNull(drop);
        Assert.Equal(@"d:\", drop.Folder);
        Assert.Equal(new[] { "a b", "é", "e\u0301" }, drop.Names);
    }

    [Fact]
    public void Coordinates_and_zero_padding_are_not_part_of_the_list()
    {
        var bytes = Block("C:\\one\\two\\three\0\0", gap: 4, padding: 16);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), -20);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), 120);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), 1);
        var drop = ExplorerDrop.Read(bytes);
        Assert.NotNull(drop);
        Assert.Equal(@"C:\one\two", drop.Folder);
        Assert.Equal("three", Assert.Single(drop.Names));
        bytes[Header] = 1;
        Assert.Null(ExplorerDrop.Read(bytes));
        bytes[Header] = 0;
        bytes[^1] = 1;
        Assert.Null(ExplorerDrop.Read(bytes));
    }

    [Theory]
    [InlineData(0, 4096)]
    [InlineData(4096, 0)]
    [InlineData(2060, 2036)]
    public void The_header_gap_and_trailing_padding_share_a_single_byte_limit(int gap, int padding)
    {
        const string names = "C:\\one\0C:\\two\0\0";
        var accepted = ExplorerDrop.Read(Block(names, gap, padding));
        Assert.NotNull(accepted);
        Assert.Equal(new[] { "one", "two" }, accepted.Names);
        Assert.Null(ExplorerDrop.Read(Block(names, gap + 2, padding)));
        Assert.Null(ExplorerDrop.Read(Block(names, gap, padding + 2)));
    }

    [Fact]
    public void No_truncated_prefix_even_after_a_complete_first_name_is_a_list()
    {
        var bytes = Files(@"C:\one", @"C:\two");
        for (var length = 0; length < bytes.Length; length++)
            Assert.Null(ExplorerDrop.Read(bytes.AsSpan(0, length)));
        Assert.NotNull(ExplorerDrop.Read(bytes));
        Assert.Null(ExplorerDrop.Read(Block("C:\\one\0\0", padding: 1)));
        Assert.Null(ExplorerDrop.Read(Block("C:\\one\0\0", padding: 8192)));
    }

    [Fact]
    public void Reject_offsets_into_the_header_misalignment_overflow_or_an_unrecognised_encoding()
    {
        var bytes = Files(@"C:\one");
        foreach (var offset in new[] { int.MinValue, -1, 0, 18, 19, 21, bytes.Length, bytes.Length + 2, int.MaxValue })
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes, offset);
            Assert.Null(ExplorerDrop.Read(bytes));
        }
        BinaryPrimitives.WriteInt32LittleEndian(bytes, Header);
        foreach (var wide in new[] { 0, -1, 2, 256 })
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), wide);
            Assert.Null(ExplorerDrop.Read(bytes));
        }
    }

    [Fact]
    public void An_empty_item_or_data_after_the_first_double_terminator_refuses_everything()
    {
        Assert.Null(ExplorerDrop.Read(Files()));
        Assert.Null(ExplorerDrop.Read(Files("", @"C:\second")));
        Assert.Null(ExplorerDrop.Read(Files(@"C:\first", "", @"C:\last")));
        Assert.Null(ExplorerDrop.Read(Block("C:\\first\0\0\0C:\\other\0\0")));
        Assert.Null(ExplorerDrop.Read(Block("C:\\first\0\0X")));
    }

    [Theory]
    [InlineData(@"C:\one\pear")]
    [InlineData(@"C:\one\PEAR")]
    [InlineData(@"C:\ONE\lime")]
    [InlineData(@"c:\one\lime")]
    [InlineData(@"C:\two\lime")]
    [InlineData(@"C:\one\sub\lime")]
    [InlineData(@"D:\one\lime")]
    [InlineData(@"\\server\share\lime")]
    [InlineData(@"C:\one\lime:stream")]
    public void A_duplicate_or_mixed_list_cannot_produce_a_subset(string other) =>
        Assert.Null(ExplorerDrop.Read(Files(@"C:\one\pear", other, @"C:\one\plum")));

    [Theory]
    [InlineData(@"\\host\share\a")]
    [InlineData(@"\\?\C:\a")]
    [InlineData(@"\\.\C:\a")]
    [InlineData(@"\??\C:\a")]
    [InlineData("file:///C:/a")]
    [InlineData("https://example.invalid/a")]
    [InlineData("C:/a")]
    [InlineData(@"C:/one\a")]
    [InlineData(@"C:\one/a")]
    [InlineData(@"C:\\a")]
    [InlineData(@"C:\one\\a")]
    [InlineData(@"C:\\one\a")]
    [InlineData(@"C:\one\")]
    [InlineData(@"C:\")]
    [InlineData(@"C:a")]
    [InlineData(@"\a")]
    [InlineData(@"1:\a")]
    [InlineData(@"Ｃ:\a")]
    [InlineData("a")]
    public void Only_an_exact_absolute_drive_path_can_be_inspected_later(string path) =>
        Assert.Null(ExplorerDrop.Read(Files(path)));

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a.")]
    [InlineData("a ")]
    [InlineData("NUL")]
    [InlineData("con .txt")]
    [InlineData("LPT².log")]
    [InlineData("a:stream")]
    [InlineData("a?b")]
    [InlineData("a*b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a\nb")]
    [InlineData("a\u202Eb")]
    [InlineData("a\u2067b")]
    [InlineData("a\u2028b")]
    [InlineData("a\uFEFFb")]
    [InlineData("a\u00ADb")]
    [InlineData("a\u200Bb")]
    [InlineData("a\u200Db")]
    [InlineData("a\U000E0061b")]
    public void Unsafe_components_are_refused_at_every_depth(string part)
    {
        Assert.Null(ExplorerDrop.Read(Files(@"C:\one\" + part)));
        Assert.Null(ExplorerDrop.Read(Files(@"C:\one\" + part + @"\child\leaf")));
    }

    [Fact]
    public void Ill_formed_utf16_is_never_repaired_in_a_parent_or_a_later_name()
    {
        foreach (var path in new[] { @"C:\x\apple", @"C:\pear" + "\0" + @"C:\x" })
        {
            var bytes = Files(path);
            var index = Header + 2 * path.IndexOf('x');
            foreach (ushort unit in new ushort[] { 0xD800, 0xDBFF, 0xDC00, 0xDFFF })
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index), unit);
                Assert.Null(ExplorerDrop.Read(bytes));
            }
        }
    }

    [Fact]
    public void Both_the_path_and_the_leaf_have_limits_in_utf16_units()
    {
        var path = @"C:\d\" + new string('x', 252) + "𠮷";
        Assert.NotNull(ExplorerDrop.Read(Files(path)));
        Assert.Null(ExplorerDrop.Read(Files(path + "x")));
        var root = @"C:\" + new string('x', Launching.NameLimit);
        Assert.NotNull(ExplorerDrop.Read(Files(root)));
        Assert.Null(ExplorerDrop.Read(Files(root + "x")));
    }

    [Fact]
    public void Exactly_the_item_limit_fits_and_one_more_rejects_the_entire_list()
    {
        var text = new StringBuilder();
        for (var i = 0; i < Launching.MenuLimit; i++) text.Append(@"C:\").Append(i).Append('\0');
        var drop = ExplorerDrop.Read(Block(text.ToString() + '\0'));
        Assert.NotNull(drop);
        Assert.Equal(Launching.MenuLimit, drop.Names.Length);
        Assert.Null(ExplorerDrop.Read(Block(text.Append("C:\\extra\0\0").ToString())));
    }

    [Fact]
    public void The_byte_limit_is_independent_of_the_number_of_names()
    {
        // Fill a valid block almost to the end. Only the final two zero bytes exceed the byte budget.
        var bytes = Block("", padding: ExplorerDrop.MaxBytes + 2 - Header);
        var prefix = @"C:\" + new string('p', 248) + @"\";
        var at = Header;
        for (var i = 0; at + 2 * 260 + 2 <= ExplorerDrop.MaxBytes; i++)
            at += Encoding.Unicode.GetBytes(prefix + i, bytes.AsSpan(at)) + 2;
        Assert.NotNull(ExplorerDrop.Read(bytes.AsSpan(0, ExplorerDrop.MaxBytes)));
        Assert.Null(ExplorerDrop.Read(bytes));
    }
}

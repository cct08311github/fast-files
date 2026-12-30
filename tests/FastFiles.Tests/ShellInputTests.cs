using System.Text;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class ShellInputTests
{
    [Theory]
    [InlineData("&Open", "Open")]
    [InlineData("Cut && paste", "Cut & paste")]
    [InlineData("&Save && &close", "Save & close")]
    public void AMenuTextKeepsADoubledSign(string written, string shown) => Assert.Equal(shown, ShellInput.MenuText(written));

    private static ShellInput? Read(string text, bool open = false) =>
        ShellInput.Read(new MemoryStream(Encoding.UTF8.GetBytes(text)), open);

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void A_menu_receives_the_same_names_in_order(string end)
    {
        const string folder = @"C:\樹葉𠮷";
        string[] names = ["樺木😀.txt", "leaf\uFFFD.png", "花.txt", new('a', 255)];
        var text = string.Join(end, Launching.Lines(folder, names)) + end;
        var menu = Read(text);
        Assert.NotNull(menu);
        Assert.Equal(folder, menu.Folder);
        Assert.Equal(names, menu.Names);
        Assert.Null(Read(text, open: true));
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\小溪\三月")]
    [InlineData(@"\\forest\leaves")]
    public void One_complete_name_can_be_opened(string folder)
    {
        var request = Read($"{folder}\r\n草稿 2.txt\r\n", open: true);
        Assert.NotNull(request);
        Assert.Equal(folder, request.Folder);
        Assert.Equal("草稿 2.txt", Assert.Single(request.Names));
    }

    [Theory]
    [InlineData("tree")]
    [InlineData(@"C:樹葉")]
    [InlineData(@"C:\樹葉.")]
    [InlineData(@"C:\樹葉 ")]
    [InlineData(@"C:\樹葉\..\三月")]
    [InlineData(@"C:\樹葉\NUL")]
    [InlineData(@"\\forest")]
    [InlineData(@"\\forest\DavWWWRoot")]
    [InlineData(@"\\?\C:\樹葉")]
    [InlineData("C:\\a\0b")]
    [InlineData(@"C:\葉:片")]
    [InlineData(@"C:\葉?")]
    public void Reject_the_whole_request_when_the_folder_cannot_be_sent(string folder)
    {
        var text = $"{folder}\n清單.txt\n";
        Assert.Null(Read(text));
        Assert.Null(Read(text, open: true));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"竹\葉")]
    [InlineData("竹/葉")]
    [InlineData("葉.txt:色")]
    [InlineData("葉.txt ")]
    [InlineData("葉.txt.")]
    [InlineData("葉*.txt")]
    [InlineData("葉\0.txt")]
    [InlineData("NUL.txt")]
    [InlineData("com².txt")]
    public void One_invalid_name_also_rejects_all_the_other_names(string name)
    {
        Assert.Null(Read($"C:\\葉\n{name}\n", open: true));
        Assert.Null(Read($"C:\\葉\n春.txt\n{name}\n秋.txt\n"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("C:\\樹\n")]
    [InlineData("C:\\樹\n冬")]
    [InlineData("C:\\樹\n冬\r")]
    [InlineData("C:\\樹\r冬\n")]
    [InlineData("C:\\樹\n冬\n\n")]
    [InlineData("C:\\樹\n冬\n未完")]
    [InlineData("\uFEFFC:\\樹\n冬\n")]
    public void A_broken_line_or_missing_item_cannot_leave_a_valid_prefix(string text)
    {
        Assert.Null(Read(text));
        Assert.Null(Read(text, open: true));
    }

    [Fact]
    public void The_reader_does_not_guess_the_encoding_or_replace_invalid_text()
    {
        var good = Encoding.UTF8.GetBytes("C:\\葉\n草稿.txt\n");
        var wide = Encoding.Unicode.GetBytes("C:\\葉\n草稿.txt\n");
        foreach (byte[] input in (byte[][])[[.. good, 0xC0, 0x80, 10], [.. good, 0xE8], [0xFF, 0xFE, .. wide]])
            Assert.Null(ShellInput.Read(new MemoryStream(input), open: false));
    }

    [Fact]
    public void Oversized_lines_stop_before_the_rest_of_the_stream()
    {
        foreach (var prefix in (string[])["C:\\", "C:\\樹\n"])
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(prefix + new string('a', 100_000) + "\n葉\n"));
            Assert.Null(ShellInput.Read(input, open: false));
            Assert.InRange(input.Position, 1, 40_000);
        }
    }

    [Fact]
    public void CountsApplyBeforeAnyNameCanBeActedOn()
    {
        const string path = @"C:\forest";
        var full = Enumerable.Repeat("oak", Launching.MenuLimit).ToArray();
        var request = string.Join('\n', Launching.Lines(path, full)) + "\n";
        var parsed = Read(request);
        Assert.NotNull(parsed);
        Assert.Equal(full.Length, parsed.Names.Count);
        Assert.Null(Read(request + "pine\n"));
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(path, [.. full, "pine"]));
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(path, []));
    }

    [Fact]
    public void SenderAndReceiverMeasureUtf16UnitsIncludingSurrogatePairs()
    {
        const string path = @"C:\forest";
        var longest = new string('a', 253) + "🌱";
        Assert.Equal(longest, Assert.Single(Read($"{path}\n{longest}\n", true)!.Names));
        var tooLong = longest + "b";
        Assert.Null(Read($"{path}\n{tooLong}\n", true));
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(path, [tooLong]));
        var folder = "C:\\" + string.Concat(Enumerable.Repeat("ab\\", 10921)) + "x";
        Assert.Equal(32_767, folder.Length);
        Assert.Equal(folder, Read($"{folder}\nleaf\n")!.Folder);
        Assert.Equal(folder, Launching.Lines(folder, ["leaf"])[0]);
        Assert.Null(Read($"{folder}x\nleaf\n"));
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(folder + "x", ["leaf"]));
    }

    private sealed class Fragments(byte[] content, bool failAtEnd) : MemoryStream(content)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (failAtEnd && Position == Length) throw new IOException();
            return base.Read(buffer, offset, Math.Min(count, 1));
        }

        public override int Read(Span<byte> buffer)
        {
            if (failAtEnd && Position == Length) throw new IOException();
            return base.Read(buffer[..Math.Min(buffer.Length, 1)]);
        }
    }

    [Fact]
    public void OneByteFragmentsAndAFailedFinalRead()
    {
        var data = Encoding.UTF8.GetBytes("C:\\林\r\n樹🌱.txt\r\n");
        using var valid = new Fragments(data, false);
        Assert.Equal("樹🌱.txt", Assert.Single(ShellInput.Read(valid, true)!.Names));
        Assert.True(valid.CanRead);
        using var broken = new Fragments(data, true);
        Assert.Null(ShellInput.Read(broken, true));
        using var tail = new Fragments([.. data, 0xEE], false);
        Assert.Null(ShellInput.Read(tail, false));
    }
}

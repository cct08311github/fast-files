using System.Text;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class RecycleInputTests
{
    private const string VolumeId = "2ddecfe71a1c419f8c1701a7e8818dff";
    private const string Volume = "1234567890ABCDEF";
    private const string Parent = Volume + "0000000000000000000000000000000B";
    private const string Item = Volume + "8000000000000000000000000000000C";
    private const string Folder = @"D:\山林", Name = "leaf🌱.txt";

    // An independent example of the exact wire format. The fields are all terminated, including the last.
    private static string Frame(int replace = -1, string value = "")
    {
        string[] fields = [Folder, Parent, Name, Item, "43", "638800000000000000", "638700000000000000",
            "638800000000000001", "32", VolumeId];
        if (replace >= 0) fields[replace] = value;
        return string.Join('\0', fields) + '\0';
    }

    private static RecycleInput? Read(string text) => RecycleInput.Read(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void A_single_canonical_frame_round_trips_even_with_high_identity_bits()
    {
        var message = Frame();
        var parsed = Read(message);
        Assert.NotNull(parsed);
        Assert.Equal(Folder, parsed.Folder);
        Assert.Equal(Name, parsed.Name);
        Assert.Equal(0x1234_5678_90AB_CDEFUL, parsed.Volume);
        Assert.Equal(new Guid(VolumeId), parsed.VolumeId);
        Assert.Equal((UInt128)11, parsed.FolderId);
        Assert.Equal(((UInt128)1 << 127) + 12, parsed.FileId);
        Assert.Equal(43, parsed.Size);
        Assert.Equal(638_800_000_000_000_000, parsed.Modified);
        Assert.Equal(638_700_000_000_000_000, parsed.Created);
        Assert.Equal(638_800_000_000_000_001, parsed.Changed);
        Assert.Equal(FileAttributes.Archive, parsed.Attributes);
        Assert.Equal(Encoding.UTF8.GetBytes(message), parsed.Encode());
    }

    [Fact]
    public void Any_truncation_missing_delimiter_or_extra_data_rejects_the_whole_frame()
    {
        var text = Frame();
        var bytes = Encoding.UTF8.GetBytes(text);
        for (var i = 0; i < bytes.Length; i++)
            Assert.Null(RecycleInput.Read(new MemoryStream(bytes, 0, i, writable: false)));
        for (var i = 0; i < text.Length; i++)
        {
            Assert.Null(Read(text.Insert(i, "\0")));
            if (text[i] == '\0') Assert.Null(Read(text.Remove(i, 1)));
        }
        for (var i = 0; i < 10; i++) Assert.Null(Read(Frame(i, "")));
        foreach (var extra in new[] { "\0", "\n", "leaf.txt", "0\0", text, text[(Folder.Length + Parent.Length + 2)..] })
            Assert.Null(Read(text + extra));
        Assert.Null(Read(text.Replace('\0', '\n')));
    }

    [Fact]
    public void Decode_strict_UTF8_without_guessing_or_replacing_invalid_input()
    {
        var text = Frame();
        var bytes = Encoding.UTF8.GetBytes(text);
        byte[][] malformed =
        [
            [0xEF, 0xBB, 0xBF, .. bytes], [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)],
            [.. bytes, 0xE8], [.. bytes, 0xC0, 0x80],
        ];
        foreach (var data in malformed) Assert.Null(RecycleInput.Read(new MemoryStream(data)));
        var name = Encoding.UTF8.GetByteCount(text.AsSpan(0, text.IndexOf(Name, StringComparison.Ordinal)));
        foreach (var bad in (byte[][])[[0xC0, 0x80], [0xED, 0xA0, 0x80], [0xFF], [0xE2, 0x82]])
            Assert.Null(RecycleInput.Read(new MemoryStream([.. bytes[..name], .. bad, .. bytes[name..]])));
        Assert.Equal("leaf\uFFFD.txt", Read(Frame(2, "leaf\uFFFD.txt"))!.Name);
    }

    [Theory]
    [InlineData("D:")]
    [InlineData("D:oak")]
    [InlineData("D:/oak")]
    [InlineData(@"D:\oak\")]
    [InlineData(@"D:\oak\\leaf")]
    [InlineData(@"D:\..\oak")]
    [InlineData(@"D:\oak.")]
    [InlineData(@"D:\NUL\oak")]
    [InlineData(@"D:\oak:leaf")]
    [InlineData(@"\\forest\oak")]
    [InlineData(@"\\?\D:\oak")]
    [InlineData(@"\\.\D:\oak")]
    [InlineData(@"1:\oak")]
    public void Only_a_canonical_drive_folder_is_a_candidate(string folder) => Assert.Null(Read(Frame(0, folder)));

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(@"oak\leaf")]
    [InlineData("oak/leaf")]
    [InlineData("leaf:stream")]
    [InlineData("leaf.")]
    [InlineData("leaf ")]
    [InlineData("leaf*")]
    [InlineData("leaf?")]
    [InlineData("NUL.txt")]
    [InlineData("com².txt")]
    [InlineData("CONOUT$")]
    public void A_name_must_be_one_literal_component(string name) => Assert.Null(Read(Frame(2, name)));

    [Fact]
    public void Reject_controls_in_both_path_fields()
    {
        var controls = Enumerable.Range(0, 160).Select(c => (char)c).Where(char.IsControl)
            .Concat("\u200E\u2028\u2029\u202E\u2067\uFEFF");
        foreach (var control in controls)
        {
            Assert.Null(Read(Frame(0, Folder + control + "x")));
            Assert.Null(Read(Frame(2, "x" + control + Name)));
        }
    }

    [Fact]
    public void Enforce_path_and_component_limits_in_UTF16_including_the_separator()
    {
        var longest = new string('樹', 251) + "🌱";
        Assert.Equal(259, Folder.Length + 1 + longest.Length);
        Assert.NotNull(Read(Frame(2, longest)));
        Assert.Null(Read(Frame(2, longest + "x")));
        var root = Frame(2, new string('草', 255)).Replace(Folder, @"D:\", StringComparison.Ordinal);
        Assert.NotNull(Read(root));
        Assert.Null(Read(root.Replace("草\0", "草草\0", StringComparison.Ordinal)));
        var deep = @"D:\" + new string('葉', 255);
        Assert.Null(Read(Frame(0, deep).Replace(Name, "x", StringComparison.Ordinal)));
    }

    [Fact]
    public void Both_full_IDs_must_be_known_different_and_on_the_same_volume()
    {
        foreach (var slot in new[] { 1, 3 })
        {
            foreach (var id in new[] { Volume + new string('0', 32), Volume + new string('F', 32), Parent[..47],
                Item + "0", "G" + Item[1..], (slot == 1 ? Parent : Item).ToLowerInvariant(), "1" + Item[1..].ToLowerInvariant() })
                Assert.Null(Read(Frame(slot, id)));
        }
        Assert.Null(Read(Frame(3, Parent)));
        Assert.Null(Read(Frame(3, "2" + Item[1..])));
        Assert.Null(Read(Frame(1, "2" + Parent[1..])));
        foreach (var unknown in new[] { new string('0', 16), new string('F', 16) })
            Assert.Null(Read(Frame().Replace(Volume, unknown, StringComparison.Ordinal)));
    }

    [Fact]
    public void Require_a_nonempty_canonical_volume_GUID()
    {
        foreach (var other in new[] { Guid.Empty.ToString("N"), new Guid(VolumeId).ToString("D"), VolumeId[..31],
                     "g" + VolumeId[1..], VolumeId.ToUpperInvariant(), " " + VolumeId, VolumeId + "0" })
            Assert.Null(Read(Frame(9, other)));
    }

    [Fact]
    public void Numeric_fields_are_canonical_and_bounded()
    {
        for (var slot = 4; slot < 9; slot++)
            foreach (var value in new[] { "-1", "+1", " 1", "1 ", "01", "1.0", "1e1", "１", "9223372036854775808" })
                Assert.Null(Read(Frame(slot, value)));
        for (var slot = 5; slot <= 7; slot++)
        {
            foreach (var time in new[] { "0", "504911232000000000", "3155378976000000000" })
                Assert.Null(Read(Frame(slot, time)));
            Assert.NotNull(Read(Frame(slot, "504911232000000001")));
            Assert.NotNull(Read(Frame(slot, "3155378975999999999")));
        }
        foreach (var flags in new[] { "0", "1", "16", "160", "1024", "2097152", "2147483648" })
            Assert.Null(Read(Frame(8, flags)));
        Assert.NotNull(Read(Frame(8, "128")));
        Assert.Equal(0, Read(Frame(4, "0"))!.Size);
        Assert.Equal(long.MaxValue, Read(Frame(4, "9223372036854775807"))!.Size);
    }

    private sealed class Fragments(byte[] content, bool failAtEnd) : MemoryStream(content)
    {
        public override int Read(Span<byte> buffer)
        {
            if (failAtEnd && Position == Length) throw new IOException();
            return base.Read(buffer[..Math.Min(1, buffer.Length)]);
        }
    }

    [Fact]
    public void One_byte_reads_still_require_a_clean_end_and_leave_the_stream_open()
    {
        var data = Encoding.UTF8.GetBytes(Frame());
        using var full = new Fragments(data, false);
        Assert.NotNull(RecycleInput.Read(full));
        Assert.True(full.CanRead);
        using var broken = new Fragments(data, true);
        Assert.Null(RecycleInput.Read(broken));
        using var oversized = new MemoryStream([.. data, .. new byte[65_536]]);
        Assert.Null(RecycleInput.Read(oversized));
        Assert.InRange(oversized.Position, 1, 1025);
        using var closed = new MemoryStream(data);
        closed.Dispose();
        Assert.Null(RecycleInput.Read(closed));
    }
}

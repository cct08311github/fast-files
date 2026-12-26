using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class HiddenNameTests
{
    [Theory]
    [InlineData(0x00AD)]
    [InlineData(0x034F)]
    [InlineData(0x115F)]
    [InlineData(0x1160)]
    [InlineData(0x2061)]
    [InlineData(0x2064)]
    [InlineData(0x3164)]
    [InlineData(0xFFA0)]
    [InlineData(0x200B)]
    [InlineData(0x202E)]
    public void A_character_that_draws_nothing_is_shown_as_a_box(int code)
    {
        var name = $"報告{(char)code}.pdf";
        Assert.Equal("報告□.pdf", SafeNames.Shown(name));
        Assert.False(SafeNames.IsNewName(name));
        Assert.True(SafeNames.IsDisguised($"報告.pdf{(char)code}.exe"));
        Assert.True(SafeNames.IsDisguised($"報告.p{(char)code}df.exe"));
    }

    [Theory]
    [InlineData("愛\u2764\uFE0F.txt")]
    [InlineData("家\U0001F468\u200D\U0001F469\u200D\U0001F467.jpg")]
    [InlineData("葛\U000E0100城.docx")]
    [InlineData("工作\U0001F469\U0001F3FD\u200D\U0001F4BB.txt")]
    [InlineData("彩虹\U0001F3F3\uFE0F\u200D\U0001F308.txt")]
    [InlineData("按鍵1\uFE0F\u20E3.jpg")]
    [InlineData("冰\U0001F43B\u200D\u2744\uFE0F.txt")]
    [InlineData("冰\U0001F43B\u200D\u2744.txt")]
    public void Names_that_use_such_characters_to_shape_what_is_seen_stay_as_they_are(string name)
    {
        Assert.Same(name, SafeNames.Shown(name));
        Assert.True(SafeNames.IsNewName(name));
        Assert.False(SafeNames.IsDisguised(name));
    }

    [Theory]
    [InlineData("\U000E0065\U000E006E\U000E0067")]
    [InlineData("\U000E0073\U000E0063\U000E0074")]
    [InlineData("\U000E0077\U000E006C\U000E0073")]
    public void Complete_flags_are_shown_but_tags_are_never_given_to_new_files(string region)
    {
        var flag = "\U0001F3F4\U000E0067\U000E0062" + region + "\U000E007F";
        var name = $"旗{flag}.png";
        Assert.Same(name, SafeNames.Shown(name));
        Assert.False(SafeNames.IsDisguised(name));
        Assert.False(SafeNames.IsNewName(name));
        Assert.True(SafeNames.IsExact(name) && SafeNames.IsOneName(name));
        Assert.Equal(flag + "□□", SafeNames.Shown(flag + "\U000E0061"));
        Assert.Equal("\U0001F3F4" + new string('□', 10), SafeNames.Shown(flag[..^2]));
    }

    [Theory]
    [InlineData("a\u200Db", "a□b")]
    [InlineData("甲\u200D乙", "甲□乙")]
    [InlineData("a\uFE0Fb", "a□b")]
    [InlineData("甲\uFE0F乙", "甲□乙")]
    [InlineData("甲\U000E0061乙", "甲□□乙")]
    [InlineData("\u200D\uFE0F", "□□")]
    [InlineData("\u2764\uFE0F\uFE0F", "\u2764\uFE0F□")]
    [InlineData("家\U0001F468\u200D文", "家\U0001F468□文")]
    [InlineData("\U0001F600\u200D\U0001F600", "\U0001F600□\U0001F600")]
    [InlineData("\U0001F3F4\U000E0041\U000E007F", "\U0001F3F4□□□□")]
    [InlineData("\U0001F3F4\U000E0078\U000E0079\U000E007F", "\U0001F3F4□□□□□□")]
    [InlineData("\u200C\u2764\uFE0F\u200D.txt", "□\u2764\uFE0F□.txt")]
    public void Marks_outside_an_emoji_are_boxed_without_moving_the_ending(string text, string expected)
    {
        Assert.Equal(expected, SafeNames.Shown(text));
        Assert.Equal(text.Length, expected.Length);
    }

    [Fact]
    public void Tag_characters_without_a_flag_are_shown_and_no_ending_hides_behind_them()
    {
        Assert.Equal("a□□.txt", SafeNames.Shown("a\U000E0041.txt"));
        Assert.True(SafeNames.IsDisguised("a.pdf\U000E0041.exe"));
        Assert.True(SafeNames.IsDisguised("a.pdf\uFE0F.exe"));
        Assert.True(SafeNames.IsDisguised("提案.p\u200Ddf.exe"));
        Assert.True(SafeNames.IsDisguised("a.pdf\u2800\u2800.exe"));
    }

    [Theory]
    [InlineData("0\uFE00")]
    [InlineData("\u2764\uFE0E")]
    [InlineData("葛\U000E0100")]
    [InlineData("葛\U000E0109")]
    [InlineData("\u9089\U000E011F")]
    [InlineData("\U00031350\U000E0100")]
    public void Registered_forms_shape_their_base_only_once(string form)
    {
        var name = $"卷{form}.txt";
        Assert.Same(name, SafeNames.Shown(name));
        Assert.True(SafeNames.IsNewName(name));
        Assert.Equal(form + "□□□", SafeNames.Shown(form + "\uFE00\U000E0100"));
        Assert.False(SafeNames.IsNewName(form + "\uFE00"));
    }

    [Theory]
    [InlineData(0xFE00)]
    [InlineData(0xFE06)]
    [InlineData(0xFE0D)]
    [InlineData(0xFE0E)]
    [InlineData(0xE0100)]
    [InlineData(0xE011F)]
    [InlineData(0xE01EF)]
    public void Selectors_without_a_registered_base_are_visible_and_cannot_be_added(int code)
    {
        var mark = char.ConvertFromUtf32(code);
        var boxes = new string('□', mark.Length);
        foreach (var stem in new[] { "", "卷a", "卷\u200C", "卷\U0001F600" })
        {
            var name = stem + mark + ".txt";
            Assert.Equal(SafeNames.Shown(stem) + boxes + ".txt", SafeNames.Shown(name));
            Assert.False(SafeNames.IsNewName(name));
            Assert.True(SafeNames.IsExact(name) && SafeNames.IsOneName(name));
            Assert.True(SafeNames.IsDisguised(stem + ".p" + mark + "df.exe"));
        }
    }

    [Fact]
    public void The_specific_glyph_has_to_be_registered_for_that_character()
    {
        Assert.Equal("葛□□", SafeNames.Shown("葛\U000E010A"));
        Assert.False(SafeNames.IsNewName("葛\U000E010A"));
        Assert.Equal("0□", SafeNames.Shown("0\uFE01"));
        Assert.False(SafeNames.IsNewName("0\uFE01"));
    }

    [Theory]
    [InlineData("葛\U000E0100")]
    [InlineData("\U00031350\U000E0100")]
    [InlineData("\u2764\uFE0F")]
    [InlineData("e\u0301")]
    [InlineData("\U0001F469\U0001F3FD\u200D\U0001F4BB")]
    [InlineData("\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F")]
    [InlineData("1\uFE0F\u20E3")]
    public void A_column_cut_keeps_each_text_element_intact(string element)
    {
        var stem = new string('字', 40);
        foreach (var tail in new[] { "ab", "ab.txt" })
        {
            var name = stem + element + tail;
            for (var at = 0; at < element.Length; at++)
            {
                var cut = SafeNames.TextBoundary(name, stem.Length + at);
                Assert.Equal(stem.Length, cut);
                Assert.Equal(name, SafeNames.Shown(name[..cut]) + SafeNames.Shown(name[cut..]));
            }
            Assert.Equal(stem.Length + element.Length, SafeNames.TextBoundary(name, stem.Length + element.Length));
            Assert.Equal(name.Length, SafeNames.TextBoundary(name, name.Length));
            Assert.Equal(0, SafeNames.TextBoundary(name, 0));
        }
    }

    [Theory]
    [InlineData("甲.\u0301txt", false)]
    [InlineData("甲.\u093Et", false)]
    [InlineData("甲.\U0001F3FDx", false)]
    [InlineData("甲\u0D4E.txt", false)]
    [InlineData("甲.t\u0301xt", true)]
    [InlineData("甲.\U0001F469\u200D\U0001F4BB", true)]
    [InlineData("甲.乙.txt", true)]
    [InlineData(".txt", false)]
    [InlineData("甲.", false)]
    [InlineData("甲", false)]
    public void Only_a_standalone_dot_can_be_removed_between_columns(string name, bool separate)
    {
        Assert.Equal(separate, SafeNames.CanSeparateEnding(name));
    }

    [Fact]
    public void Text_transfer_keeps_real_replacement_characters_distinct_from_unpaired_units()
    {
        const string odd = "卷\uD800.txt", text = "卷\uFFFD.txt", normal = "卷𠮷.txt";
        Assert.True(SafeNames.IsExact(odd) && SafeNames.IsOneName(odd));
        Assert.False(SafeNames.IsNewName(odd));
        Assert.Equal([text, normal], SafeNames.Reachable([odd, text, "卷*.txt", normal, "卷?.txt"]));
    }

    [Fact]
    public void Only_names_that_stand_for_one_file_go_to_Windows() =>
        Assert.Equal(["a.txt"], SafeNames.Reachable(["a.txt", "b.txt.", "nul", "c\nd.txt", "e:f", "g "]));

    [Fact]
    public void A_settings_file_that_cannot_be_read_is_never_written_over()
    {
        var file = Path.Combine(AppContext.BaseDirectory, $"settings-{Guid.NewGuid():N}.txt");
        try
        {
            var large = new string('x', Settings.MostBytes + 1);
            File.WriteAllText(file, large);
            var settings = new SettingsFile(file);
            Assert.Equal(new Settings(), settings.Load());
            Assert.True(settings.Unreadable);
            Assert.False(settings.Save(new Settings(Background: false)));
            Assert.Equal(large, File.ReadAllText(file));
            File.Delete(file);
            Assert.Equal(new Settings(), settings.Load());
            Assert.False(settings.Unreadable);
            Assert.True(settings.Save(new Settings(Background: false)));
            Assert.False(settings.Load().Background);
        }
        finally { File.Delete(file); }
    }
}

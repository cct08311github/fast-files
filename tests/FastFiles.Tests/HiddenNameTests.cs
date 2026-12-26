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

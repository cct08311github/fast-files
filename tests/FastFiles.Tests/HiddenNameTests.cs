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
    [InlineData("旗\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F.png")]
    public void Names_that_use_such_characters_to_shape_what_is_seen_stay_as_they_are(string name)
    {
        Assert.Same(name, SafeNames.Shown(name));
        Assert.True(SafeNames.IsNewName(name));
        Assert.False(SafeNames.IsDisguised(name));
    }

    [Fact]
    public void Tag_characters_without_a_flag_are_shown_and_no_ending_hides_behind_them()
    {
        Assert.Equal("a□□.txt", SafeNames.Shown("a\U000E0041.txt"));
        Assert.True(SafeNames.IsDisguised("a.pdf\U000E0041.exe"));
        Assert.True(SafeNames.IsDisguised("a.pdf\uFE0F.exe"));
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

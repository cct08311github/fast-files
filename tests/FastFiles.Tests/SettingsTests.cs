using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class SettingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastfiles-settings-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private string At(string name) => Path.Combine(_folder, name);

    [Fact]
    public void WhatIsWrittenIsReadBack()
    {
        foreach (var key in Enum.GetValues<HotKey>())
        {
            var settings = new Settings(false, key, true);
            Assert.True(settings.TrySave(At("s.txt")));
            Assert.Equal(settings, Settings.Load(At("s.txt")));
        }
        // Nothing is left over from writing.
        Assert.Single(Directory.GetFileSystemEntries(_folder));
    }

    [Theory]
    [InlineData("")]
    [InlineData("background")]
    [InlineData("background=maybe\nhotkey=ctrl-c\ntold=1")]
    [InlineData("hotkey=1\nBackground=off")]
    [InlineData("\0\0\0=\0")]
    public void WhatCannotBeUnderstoodGivesTheUsualChoice(string text) => Assert.Equal(new Settings(), Settings.Parse(text));

    [Fact]
    public void ReadsWindowsLineEndsAndKeepsTheRestOfADamagedFile() =>
        Assert.Equal(new Settings(false, HotKey.Off), Settings.Parse("background=off\r\nnoise\r\nhotkey = off\r\n"));

    [Fact]
    public void MissingLargeAndUnreadableFilesGiveTheUsualChoice()
    {
        Assert.Equal(new Settings(), Settings.Load(At("none")));
        File.WriteAllText(At("large"), "background=off\n" + new string(' ', Settings.MostBytes));
        Assert.Equal(new Settings(), Settings.Load(At("large")));
        Directory.CreateDirectory(At("folder"));
        Assert.Equal(new Settings(), Settings.Load(At("folder")));
    }

    [Fact]
    public void AFailedSaveSaysSoAndLeavesNothing()
    {
        Directory.CreateDirectory(At("taken"));
        Assert.False(new Settings().TrySave(At("taken")));
        Assert.Single(Directory.GetFileSystemEntries(_folder));
    }

    [Theory]
    [InlineData("")]
    [InlineData("data")]
    [InlineData("./data")]
    [InlineData(@"\\server\share\data")]
    [InlineData("//server/share/data")]
    [InlineData(@"\\?\C:\data")]
    [InlineData("C:data")]
    [InlineData(@"\data")]
    public void OnlyACompleteLocalFolderHoldsTheChoices(string folder) => Assert.Null(Settings.FileIn(folder));

    [Fact]
    public void TheChoicesHaveAFolderOfTheirOwn() =>
        Assert.Equal(Path.Combine(_folder, "FastFiles", "settings.txt"), Settings.FileIn(_folder));

    [Fact]
    public void EveryHotKeyNeedsTwoModifiersAndAKey()
    {
        foreach (var key in Enum.GetValues<HotKey>().Where(k => k != HotKey.Off))
        {
            var (modifiers, code) = Settings.Codes(key);
            Assert.Equal(0x3u, modifiers & 0x3);
            Assert.NotEqual(0u, code);
        }
    }
}

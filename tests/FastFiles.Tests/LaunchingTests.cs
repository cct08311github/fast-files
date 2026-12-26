using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class LaunchingTests
{
    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDBFF)]
    [InlineData(0xDC00)]
    [InlineData(0xDFFF)]
    public void A_name_that_would_change_in_UTF8_refuses_the_whole_menu(int unit)
    {
        var name = $"範例{(char)unit}.txt";
        // A name already on disk remains usable through the native file operations.
        Assert.True(SafeNames.IsOneName(name) && SafeNames.IsExact(name));
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(@"C:\範例", ["範例\uFFFD.txt", name]));
    }

    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDBFF)]
    [InlineData(0xDC00)]
    [InlineData(0xDFFF)]
    public void A_folder_that_would_change_in_UTF8_refuses_the_open(int unit) =>
        Assert.Throws<InvalidOperationException>(() => Launching.Lines($@"C:\範例{(char)unit}", ["清單.txt"]));

    [Theory]
    [InlineData(@"\\mint")]
    [InlineData(@"\\mint\")]
    [InlineData(@"\\mint\\")]
    [InlineData(@"C:\卷:資料")]
    [InlineData(@"C:\卷*")]
    [InlineData(@"C:\卷.\畫")]
    [InlineData(@"C:\卷\NUL")]
    [InlineData(@"C:\卷\..\冊")]
    [InlineData(@"C:\卷\冊 ")]
    public void Windows_must_not_normalise_a_folder_on_the_way_to_the_helper(string path) =>
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(path, ["圖.txt"]));

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\卷 乙\𠮷")]
    [InlineData(@"\\mint\leaves")]
    [InlineData(@"\\mint\leaves\甲")]
    public void Complete_ordinary_folders_are_sent_as_written(string folder) =>
        Assert.Equal([folder, "葉.txt"], Launching.Lines(folder, ["葉.txt"]));

    [Fact]
    public void Surrogates_must_pair_within_the_same_line()
    {
        Assert.Throws<InvalidOperationException>(() => Launching.Lines("C:\\範例\uD800", ["\uDC00.txt"]));
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(@"C:\範例", ["清單\uD800", "\uDC00.txt"]));
        Assert.Throws<InvalidOperationException>(() => Launching.Lines(@"C:\範例", ["清單\uDC00\uD800.txt"]));
    }

    [Fact]
    public void Real_replacement_characters_and_pairs_round_trip_unchanged()
    {
        const string folder = @"C:\資料𠮷";
        string[] names = ["範例\uFFFD.txt", "試驗😀𠮷.docx", "高\uDBFF\uDFFF.txt"];
        var lines = Launching.Lines(folder, names);
        Assert.Equal([folder, .. names], lines);
        var utf8 = new System.Text.UTF8Encoding(false, true);
        Assert.All(lines, line => Assert.Equal(line, utf8.GetString(utf8.GetBytes(line))));
    }

    [Fact]
    public void The_names_sent_are_the_ones_checked() =>
        Assert.Equal(["C:\\資料", "清單.txt"], Launching.Lines(@"C:\資料", new ChangingNames()));

    private sealed class ChangingNames : IReadOnlyList<string>
    {
        private int _reads;
        public int Count => 1;
        public string this[int index] => _reads++ == 0 ? "清單.txt" : "清單\uD800.txt";
        public IEnumerator<string> GetEnumerator() { yield return this[0]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData("file.open", true)]
    [InlineData("file.menu", true)]
    [InlineData("file.menu", false)]
    [InlineData("file.edit", true)]
    [InlineData("file.view", true)]
    [InlineData("file.view", false)]
    [InlineData("view.quick", true)]
    [InlineData("view.quick", false)]
    [InlineData("tools.measure", false)]
    public void A_raised_window_starts_no_program(string command, bool onFile) =>
        Assert.Equal(Launching.RaisedReason, Launching.Refusal(true, command, onFile));

    [Theory]
    [InlineData("file.open", false)]
    [InlineData("go.up", false)]
    [InlineData("copy.names", true)]
    [InlineData("tab.new", false)]
    public void Folders_and_the_rest_work_when_raised(string command, bool onFile) => Assert.Null(Launching.Refusal(true, command, onFile));

    [Theory]
    [InlineData("file.view", "F3")]
    [InlineData("view.quick", "Ctrl+Q")]
    public void Preview_commands_are_enabled_on_their_own_keys_without_launching_anything(string command, string key)
    {
        var map = new Keymap();
        var found = map.Find(KeyChord.Parse(key)!.Value);
        Assert.Equal(command, found?.Id);
        Assert.False(found!.NotYet);
        Assert.False(Launching.StartsProgram(command, true));
        Assert.Null(Launching.Refusal(false, command, true));
        Assert.Empty(map.Conflicts);
    }

    [Fact]
    public void An_ordinary_window_is_refused_nothing()
    {
        foreach (var command in Commands.All)
            Assert.Null(Launching.Refusal(false, command.Id, onFile: true));
    }
}

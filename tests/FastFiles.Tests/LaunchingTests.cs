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
    [InlineData("file.compare", true)]
    [InlineData("file.compare", false)]
    [InlineData("folder.compare", true)]
    [InlineData("folder.compare", false)]
    [InlineData("folder.sync", true)]
    [InlineData("folder.sync", false)]
    [InlineData("zip.open", true)]
    [InlineData("zip.open", false)]
    [InlineData("zip.create", true)]
    [InlineData("zip.create", false)]
    [InlineData("go.search", true)]
    [InlineData("go.search", false)]
    [InlineData("go.duplicates", true)]
    [InlineData("go.duplicates", false)]
    [InlineData("workspace.manage", true)]
    [InlineData("workspace.manage", false)]
    [InlineData("tools.journal", true)]
    [InlineData("tools.journal", false)]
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
    public void A_named_workspace_is_a_tool_and_does_not_launch_another_program()
    {
        var command = Assert.Single(Commands.All, c => c.Id == "workspace.manage");
        Assert.False(command.NotYet);
        Assert.Equal("儲存與切換工作區", command.Name);
        Assert.Equal("工具", command.Group);
        Assert.Empty(command.Keys);
        Assert.False(Launching.IsFileAction(command.Id));
        Assert.False(Launching.StartsProgram(command.Id, true));
        Assert.Null(Launching.Refusal(false, command.Id, true));
    }

    [Fact]
    public void Finding_duplicates_is_a_read_only_command_without_a_key()
    {
        var command = Assert.Single(Commands.All, c => c.Id == "go.duplicates");
        Assert.False(command.NotYet);
        Assert.Equal("找重複檔案", command.Name);
        Assert.Equal("前往", command.Group);
        Assert.Empty(command.Keys);
        Assert.False(Launching.IsFileAction(command.Id));
        Assert.False(Launching.StartsProgram(command.Id, true));
        Assert.Null(Launching.Refusal(false, command.Id, true));
    }

    [Fact]
    public void Searching_is_a_read_only_command_on_its_own_key()
    {
        var map = new Keymap();
        var command = map.Find(KeyChord.Parse("Alt+F7")!.Value)!;
        Assert.Equal("go.search", command.Id);
        Assert.False(command.NotYet);
        Assert.Equal("搜尋檔案名稱與內容", command.Name);
        Assert.Equal("前往", command.Group);
        Assert.Empty(map.Conflicts);
        Assert.False(Launching.IsFileAction(command.Id));
        Assert.False(Launching.StartsProgram(command.Id, true));
        Assert.Null(Launching.Refusal(false, command.Id, true));
    }

    [Fact]
    public void Comparing_two_files_is_a_read_only_command_on_the_palette()
    {
        var command = Assert.Single(Commands.All, c => c.Id == "file.compare");
        Assert.False(command.NotYet);
        Assert.Equal("比對兩個檔案的內容", command.Name);
        Assert.Equal("檔案", command.Group);
        Assert.Empty(command.Keys);
        Assert.False(Launching.IsFileAction(command.Id));
        foreach (var onFile in (bool[])[false, true])
        {
            Assert.False(Launching.StartsProgram(command.Id, onFile));
            Assert.Null(Launching.Refusal(false, command.Id, onFile));
        }
    }

    [Fact]
    public void The_journal_is_an_internal_command_independent_of_the_selected_file()
    {
        var journal = Assert.Single(Commands.All, command => command.Id == "tools.journal");
        Assert.Equal("工具", journal.Group);
        Assert.Equal("操作紀錄", journal.Name);
        Assert.False(journal.NotYet);
        Assert.Empty(journal.Keys);
        Assert.Equal("go.find", new Keymap().Find(KeyChord.Parse("Ctrl+K")!.Value)?.Id);
        foreach (var onFile in (bool[])[false, true])
        {
            Assert.False(Launching.StartsProgram(journal.Id, onFile));
            Assert.Null(Launching.Refusal(false, journal.Id, onFile));
        }
        Assert.Null(Launching.NoSettings(journal.Id, stays: false));
    }

    [Fact]
    public void The_journal_must_be_interactive_and_must_belong_to_the_current_windows_profile()
    {
        for (var flags = 0; flags < 32; flags++)
            Assert.Equal(flags == 0, Launching.CanReadJournal(visible: (flags & 1) == 0, measuring: (flags & 2) != 0,
                currentProfile: (flags & 4) == 0, open: (flags & 8) != 0, windows: (flags & 16) == 0));
    }

    [Fact]
    public void The_journal_command_requires_an_interactive_window_and_cannot_redirect_the_reader()
    {
        // Like the settings check, cover the window wiring without creating a window or opening a real profile.
        var commands = File.ReadAllText(Path.Combine(Source.App, "MainWindow.Commands.cs")).ReplaceLineEndings("\n");
        Assert.Contains("On(\"tools.journal\", () => Run(OpenJournal()), JournalAllowed);", commands, StringComparison.Ordinal);
        Assert.Contains("JournalAllowed() => Launching.CanReadJournal(!_closed && !_hidden, _measuring || _options.Measuring,\n" +
            "        _options.DataFolder is null, OwnedWindows.OfType<JournalWindow>().Any(), OperatingSystem.IsWindows());",
            commands, StringComparison.Ordinal);
        Assert.Contains("if (!JournalAllowed() || Program.Raised) return;\n        await new JournalWindow().ShowDialog(this);",
            commands, StringComparison.Ordinal);
        // There is no second way to that window, and the one way names no folder.
        var made = Directory.EnumerateFiles(Source.App, "*.cs", SearchOption.AllDirectories)
            // What the build writes there is not the program's source.
            .Where(file => Path.GetRelativePath(Source.App, file).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .SelectMany(file => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), @"new\s+JournalWindow\b[^;]*"))
            .Select(match => match.Value);
        Assert.Equal("new JournalWindow().ShowDialog(this)", Assert.Single(made));
    }

    [Fact]
    public void An_ordinary_window_is_refused_nothing()
    {
        foreach (var command in Commands.All)
            Assert.Null(Launching.Refusal(false, command.Id, onFile: true));
    }
}

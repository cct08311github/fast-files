using FastFiles.Core;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class CoreTests : IDisposable
{
    [Theory]
    [InlineData(@"\??\C:\Oak")]
    [InlineData(@"\??\UNC\grove\leaf")]
    [InlineData("/??/C:/Oak")]
    [InlineData(@"/??\C:\Oak")]
    [InlineData(@"\??/UNC\grove\leaf")]
    public void ObjectNamesAreNotPaths(string path)
    {
        Assert.False(SafeNames.IsOrdinaryPath(path));
        Assert.Null(SafeNames.NtPath(path));
        Assert.False(Launching.CanSendFolder(path));
        Assert.Equal(1, NameIndex.Build(path, null, default).Skipped);
        Assert.False(Settings.IsLocalFull(path));
    }

    [Theory]
    [InlineData(@"\\grove\leaf")]
    [InlineData("//grove/leaf")]
    [InlineData(@"\/grove\leaf")]
    [InlineData(@"/\grove\leaf")]
    public void NoSpellingOfAServerIsLocal(string path) => Assert.False(Settings.IsLocalFull(path));

    [Fact]
    public void AnEmptyFolderCountsInTheMemory()
    {
        var memory = new FolderMemory(2);
        var empty = Listing.Create([], ByName, true);
        memory.Keep("x", empty);
        memory.Keep("y", empty);
        memory.Keep("z", empty);
        Assert.Null(memory.Find("x"));
        Assert.NotNull(memory.Find("z"));
    }

    [Fact]
    public void NoMarksAreAlsoAStateToRestore()
    {
        var marks = new MarkSet();
        Assert.False(marks.CanRestore);
        marks.Match([Entry("a.txt")], new Pattern("*.txt"), true);
        Assert.True(marks.CanRestore);
        marks.Restore();
        Assert.Equal(0, marks.Count);
        marks.Restore();
        Assert.Equal(1, marks.Count);
    }

    [Theory]
    [InlineData("match that finds nothing")]
    [InlineData("match to unmark what is not marked")]
    [InlineData("all of nothing")]
    [InlineData("invert with folders only")]
    [InlineData("same ending as nothing shown")]
    [InlineData("recall of what is marked")]
    public void AChoiceThatChangesNothingKeepsWhatCanBeRestored(string what)
    {
        var marks = new MarkSet();
        FileEntry a = Entry("a.txt"), b = Entry("b.bin"), folder = Entry("sub", folder: true);
        marks.Add(a);
        marks.Clear();
        if (what == "recall of what is marked")
        {
            // The slot holds what is marked now, and "nothing" is what can be restored.
            marks.Add(a);
            marks.Remember();
            marks.Clear();
            marks.Recall();
        }
        var version = marks.Version;
        var count = marks.Count;
        switch (what)
        {
            case "match that finds nothing": marks.Match([a, b], new Pattern("*.zip"), true); break;
            case "match to unmark what is not marked": marks.Match([a, b], new Pattern("*.txt"), false); break;
            case "all of nothing": marks.All([]); break;
            case "invert with folders only": marks.Invert([folder]); break;
            case "same ending as nothing shown": marks.SameEnding([b], a); break;
            case "recall of what is marked": marks.Recall(); break;
        }
        Assert.Equal((version, count), (marks.Version, marks.Count));
        marks.Restore();
        Assert.Equal(what == "recall of what is marked" ? 0 : 1, marks.Count);
    }

    [Theory]
    [InlineData("match")]
    [InlineData("unmark")]
    [InlineData("all")]
    [InlineData("invert")]
    [InlineData("same ending")]
    [InlineData("recall")]
    public void AChoiceThatChangesSomethingCanBeRestored(string what)
    {
        var marks = new MarkSet();
        FileEntry a = Entry("a.txt"), b = Entry("b.txt");
        marks.Add(b);
        marks.Remember();
        marks.Clear();
        marks.Add(a);
        var lent = marks.AsItIs();
        var version = marks.Version;
        switch (what)
        {
            case "match": marks.Match([a, b], new Pattern("*.txt"), true); break;
            case "unmark": marks.Match([a, b], new Pattern("*.txt"), false); break;
            case "all": marks.All([a, b]); break;
            case "invert": marks.Invert([a, b]); break;
            case "same ending": marks.SameEnding([a, b], a); break;
            case "recall": marks.Recall(); break;
        }
        Assert.True(marks.Version > version);
        Assert.True(lent.Contains("a.txt") && lent.Count == 1);
        marks.Restore();
        Assert.True(marks.Contains("a.txt") && marks.Count == 1);
    }

    [Theory]
    [InlineData("甲乙丙丁", 1, 1, "甲…丁")]
    [InlineData("a\U0001F332bcdef\U0001F332g", 2, 2, "a…\U0001F332g")]
    [InlineData("a\U0001F332bcdefg", 2, 2, "a…fg")]
    public void AShortenedNameNeverSplitsASurrogatePair(string name, int head, int tail, string shown) =>
        Assert.Equal(shown, SafeNames.Shortened(name, head, tail));

    private static readonly SortOrder ByName = new(SortColumn.Name, false);
    private readonly string _folder = Directory.CreateTempSubdirectory("fastfiles-test-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static FileEntry Entry(string name, long size = 0, long time = 0, bool folder = false) =>
        new(name, size, time, folder ? FileAttributes.Directory : FileAttributes.Normal);

    private static string[] Names(Listing listing) => [.. listing.Entries.ToArray().Select(e => e.Name)];

    [Fact]
    public void NumbersSortByValueAndFoldersComeFirst()
    {
        var listing = Listing.Create([Entry("檔案10.txt"), Entry("檔案2.txt"), Entry("z", folder: true), Entry("檔案1.txt")], ByName, true);
        Assert.Equal(["z", "檔案1.txt", "檔案2.txt", "檔案10.txt"], Names(listing));
        Assert.Equal(["z", "檔案10.txt", "檔案2.txt", "檔案1.txt"], Names(listing.SortBy(ByName with { Descending = true })));
    }

    [Fact]
    public void EqualSizesStayInTheOrderOfNames()
    {
        var listing = Listing.Create([Entry("b", 5), Entry("a", 5), Entry("c", 9)], new SortOrder(SortColumn.Size, true), true);
        Assert.Equal(["c", "a", "b"], Names(listing));
    }

    [Fact]
    public void NamesThatOnlyDifferInCaseBothStay() =>
        Assert.Equal(2, Listing.Create([Entry("A"), Entry("a")], ByName, true).Count);

    [Theory]
    [InlineData("計畫 v3", "專案計畫書_V3.docx", true)]
    [InlineData("v3　計畫", "專案計畫書_V3.docx", true)]
    [InlineData("計畫 v4", "專案計畫書_V3.docx", false)]
    [InlineData("", "a", true)]
    public void FilterNeedsEveryWord(string text, string name, bool matches) => Assert.Equal(matches, new NameFilter(text).Matches(name));

    [Fact]
    public void FilterKeepsTheOrderInLargeFolders()
    {
        var listing = Listing.Create([.. Enumerable.Range(0, 50_000).Select(i => Entry($"f{i}"))], ByName, true);
        var found = new NameFilter("9").Apply(listing)!;
        Assert.Equal(Enumerable.Range(0, 50_000).Count(i => $"{i}".Contains('9')), found.Length);
        Assert.Equal(found.Order(), found);
    }

    [Fact]
    public void ReadsChineseNamesSizesAndHiddenFiles()
    {
        File.WriteAllText(Path.Combine(_folder, "會議紀錄 𠮷.txt"), "12345");
        File.WriteAllText(Path.Combine(_folder, ".hidden"), "");
        Directory.CreateDirectory(Path.Combine(_folder, "子資料夾"));
        var listing = FolderReader.Read(_folder, ByName, null, default);
        Assert.True(listing.Complete);
        Assert.Equal(3, listing.Count);
        Assert.Equal(5, listing.Entries.ToArray().Single(e => e.Name == "會議紀錄 𠮷.txt").Size);
    }

    [Fact]
    public void AMissingFolderGivesAReason()
    {
        var listing = FolderReader.Read(Path.Combine(_folder, "沒有"), ByName, null, default);
        Assert.False(listing.Complete);
        Assert.Contains("找不到", listing.Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData('\u2028')]
    [InlineData('\u2029')]
    [InlineData('\u0085')]
    [InlineData('\u000B')]
    [InlineData('\u202E')]
    public void MarksThatHideAnEndingAreShownAsABox(char mark) =>
        Assert.Equal("report.pdf\u25A1.exe", SafeNames.Shown($"report.pdf{mark}.exe"));

    [Theory]
    [InlineData("會議紀錄 𠮷.txt")]
    [InlineData("專案計畫書（定稿）　V3.docx")]
    public void OrdinaryNamesAreShownAsTheyAre(string name) => Assert.Same(name, SafeNames.Shown(name));

    [Fact]
    public void ReadsPathsLongerThan260()
    {
        var deep = _folder;
        // No deeper than needed: macOS allows 1024 bytes, and each of these characters takes three.
        while (deep.Length <= 260) deep = Path.Combine(deep, new string('長', 40));
        Assert.True(deep.Length > 260);
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "a.txt"), "");
        Assert.Equal(1, FolderReader.Read(deep, ByName, null, default).Count);
    }

    [Fact]
    public void MemoryMarksEarlierContentAndDropsTheOldest()
    {
        var memory = new FolderMemory(3);
        var two = Listing.Create([Entry("a"), Entry("b")], ByName, true);
        memory.Keep("x", two);
        Assert.False(memory.Find("X")!.Complete);
        memory.Keep("y", two);
        Assert.Null(memory.Find("x"));
        Assert.NotNull(memory.Find("y"));
        memory.Keep("z", two.AsEarlier());
        Assert.Null(memory.Find("z"));
    }

    [Fact]
    public void IndexFindsNamesInSubfoldersAndDoesNotFollowLinks()
    {
        var below = Directory.CreateDirectory(Path.Combine(_folder, "甲", "乙")).FullName;
        File.WriteAllText(Path.Combine(below, "報告.docx"), "");
        var index = NameIndex.Build(_folder, null, default);
        var found = Assert.Single(index.Search(new NameFilter("報告")));
        Assert.Equal(Path.Combine(below, "報告.docx"), index.PathOf(found));
    }

    [Fact]
    public void IndexDoesNotFollowALinkBackUp()
    {
        var below = Directory.CreateDirectory(Path.Combine(_folder, "甲", "乙")).FullName;
        File.WriteAllText(Path.Combine(below, "報告.docx"), "");
        Links.Folder(Path.Combine(below, "circle"), _folder);
        var index = NameIndex.Build(_folder, null, default);
        var found = Assert.Single(index.Search(new NameFilter("報告")));
        Assert.Equal(Path.Combine(below, "報告.docx"), index.PathOf(found));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public void Search_returns_the_same_absolute_path_that_was_enumerated(string segment)
    {
        var parent = Path.GetFullPath(_folder);
        var child = Directory.CreateDirectory(Path.Combine(parent, "oak")).FullName;
        var folder = segment == "." ? child : parent;
        var nested = Directory.CreateDirectory(Path.Combine(folder, "elm")).FullName;
        var expected = Path.Combine(nested, "maple.txt");
        File.WriteAllText(expected, "leaf");
        var index = NameIndex.Build(Path.Combine(child, segment), null, TestContext.Current.CancellationToken);
        Assert.Equal(expected, index.PathOf(Assert.Single(index.Search(new NameFilter("maple")))));
    }

    [Fact]
    public void IndexKeepsNamesAcrossBlocks()
    {
        var index = new NameIndex("root");
        for (var i = 0; i < 20_000; i++) index.Add($"檔案名稱{i}.txt", -1);
        for (var i = 0; i < 20_000; i += 371) Assert.Equal($"檔案名稱{i}.txt", index.NameOf(i));
    }

    [Theory]
    [InlineData("報告.docx", true)]
    [InlineData("COM10.txt", true)]
    [InlineData("console.log", true)]
    [InlineData(".gitignore", true)]
    [InlineData("a.txt.", false)]
    [InlineData("a.txt ", false)]
    [InlineData("nul", false)]
    [InlineData("Con.txt", false)]
    [InlineData("com1.tar.gz", false)]
    [InlineData("lpt\u00B2", false)]
    public void KnowsNamesThatWindowsWouldChange(string name, bool exact) => Assert.Equal(exact, SafeNames.IsExact(name));

    [Theory]
    [InlineData(@"C:\Users", true)]
    [InlineData(@"\\server\share\a@b", true)]
    [InlineData(@"\\server@80\share", false)]
    [InlineData(@"\\server@SSL\share", false)]
    [InlineData(@"\\server\DavWWWRoot\x", false)]
    [InlineData(@"\\server\davwwwroot", false)]
    [InlineData(@"\\server@SSL\DavWWWRoot", false)]
    [InlineData(@"\\.\PhysicalDrive0", false)]
    [InlineData(@"\\?\GLOBALROOT\Device", false)]
    [InlineData(@"//./pipe", false)]
    [InlineData(@"\\", false)]
    public void OpensNoDevicesAndNoWebServers(string path, bool ordinary) => Assert.Equal(ordinary, SafeNames.IsOrdinaryPath(path));

    [Theory]
    [InlineData("報價單.pdf                    .EXE", true)]
    [InlineData("連結.lnk", true)]
    [InlineData("報價單.pdf", false)]
    public void KnowsProgramsByTheirRealEnding(string name, bool program) => Assert.Equal(program, SafeNames.IsProgram(name));

    [Fact]
    public void EveryProgramEndingIsKeptWhenANameIsCut()
    {
        Assert.Contains(".settingcontent-ms", SafeNames.ProgramEndings);
        Assert.All(SafeNames.ProgramEndings, ending => Assert.True(SafeNames.KeepsEnding(SafeNames.EndingOf("a" + ending.ToUpperInvariant())), ending));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(".abcdefghijklmno", true)]
    [InlineData(".abcdefghijklmnop", false)]
    public void KeepsOnlyShortEndingsOfOtherFiles(string ending, bool kept) => Assert.Equal(kept, SafeNames.KeepsEnding(ending));

    [Fact]
    public void FindsTheSameInAnIndexAsNameByName()
    {
        string[] parts = ["報告", "計畫", "Report", "a", "b", "é", "É", " ", ".pdf", "1", "ß", "K"];
        var random = new Random(7);
        var index = new NameIndex("");
        var names = new List<string>();
        for (var i = 0; i < 60_000; i++)
        {
            var name = string.Concat(Enumerable.Range(0, random.Next(1, 7)).Select(_ => parts[random.Next(parts.Length)]));
            names.Add(name);
            index.Add(name, -1);
        }
        foreach (var text in (string[])["a", "report", "報告 計畫", "É", "ab", "pdfa", "b REPORT 1", "k", "沒有", "計畫報告.PDF", "計畫", "1", "。", ".pdf1"])
        {
            var filter = new NameFilter(text);
            Assert.Equal(Enumerable.Range(0, names.Count).Where(i => filter.Matches(names[i])), index.Search(filter));
        }
    }
}

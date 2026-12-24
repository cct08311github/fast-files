using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class CoreTests : IDisposable
{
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

    [Fact]
    public void ReadsPathsLongerThan260()
    {
        var deep = _folder;
        for (var i = 0; i < 8; i++) deep = Path.Combine(deep, new string('長', 40));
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
        try { Directory.CreateSymbolicLink(Path.Combine(below, "circle"), _folder); }
        catch (IOException) { /* Windows only allows this for some accounts. */ }
        var index = NameIndex.Build(_folder, null, default);
        var found = Assert.Single(index.Search(new NameFilter("報告")));
        Assert.Equal(Path.Combine(below, "報告.docx"), index.PathOf(found));
    }

    [Fact]
    public void IndexKeepsNamesAcrossBlocks()
    {
        var index = new NameIndex("root");
        for (var i = 0; i < 20_000; i++) index.Add($"檔案名稱{i}.txt", -1);
        for (var i = 0; i < 20_000; i += 371) Assert.Equal($"檔案名稱{i}.txt", index.NameOf(i));
    }
}

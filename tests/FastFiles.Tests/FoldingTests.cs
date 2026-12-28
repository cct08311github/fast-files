using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class FoldingTests
{
    private static string Shared(string file) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "shared", file), Encoding.UTF8);

    public static TheoryData<string, string, bool> Cases()
    {
        using var json = JsonDocument.Parse(Shared("folding-cases.json"));
        var cases = new TheoryData<string, string, bool>();
        foreach (var (name, equal) in (ReadOnlySpan<(string, bool)>)[("equal", true), ("unequal", false)])
            foreach (var pair in json.RootElement.GetProperty(name).EnumerateArray())
                cases.Add(pair[0].GetString()!, pair[1].GetString()!, equal);
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void SharedCases(string a, string b, bool equal) => Assert.Equal(equal, FindFolding.Fold(a) == FindFolding.Fold(b));

    [Fact]
    public void TheTableIsTheSharedData()
    {
        var expected = new char[char.MaxValue + 1];
        for (var i = 0; i < expected.Length; i++) expected[i] = (char)i;
        var header = new Dictionary<string, string>();
        var data = new StringBuilder();
        var (classes, pairs) = (0, 0);
        foreach (var line in Shared("folding.txt").ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line[0] == '#')
            {
                if (line[1..].Split(':', 2) is [var key, var value]) header[key.Trim()] = value.Trim();
                continue;
            }
            var codes = line.Split('#')[0].TrimEnd();
            data.Append(codes).Append('\n');
            var units = codes.Split(' ').Select(c => (char)Convert.ToInt32(c, 16)).ToArray();
            classes++;
            foreach (var unit in units[1..])
            {
                expected[unit] = units[0];
                pairs++;
            }
        }
        Assert.Equal(expected, FindFolding.Build());
        Assert.Equal((header["classes"], header["pairs"]), ($"{classes}", $"{pairs}"));
        Assert.Equal(header["sha256"], Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data.ToString()))));
    }

    [Theory]
    [InlineData('ß', 'ẞ', 'ẞ')]
    [InlineData('İ', 'i', 'I')]
    [InlineData('衞', '衛', '卫')]
    [InlineData('麪', '麵', '面')]
    [InlineData('値', '值', '值')]
    [InlineData('査', '查', '查')]
    public void AliasesFindBothOriginalNamesAndKeepTheirPositions(char a, char b, char representative)
    {
        Assert.Equal(representative, FindFolding.Of(a));
        Assert.Equal(representative, FindFolding.Of(b));
        var left = $"leaf{a}.txt";
        var right = $"leaf{b}.txt";
        var index = new NameIndex("");
        index.Add(left, -1);
        index.Add(right, -1);
        foreach (var word in new[] { a, b })
        {
            var filter = new NameFilter(word.ToString());
            Assert.True(filter.Matches(left));
            Assert.True(filter.Matches(right));
            Assert.Equal([0, 1], index.Search(filter));
            var marks = new MarkSet();
            FileEntry[] entries = [new(left, 1, 0, default), new(right, 2, 0, default)];
            marks.Match(entries, new Pattern($"*{word}.txt"), true);
            Assert.Equal(entries, marks.Choose(entries, null).Items);
        }
    }

    [Fact]
    public void FoldingTwiceIsFoldingOnceAndNothingBecomesASeparator()
    {
        for (var i = 0; i <= char.MaxValue; i++)
        {
            var c = (char)i;
            var folded = FindFolding.Of(c);
            Assert.Equal(folded, FindFolding.Of(folded));
            if (c != '\0') Assert.NotEqual('\0', folded);
            Assert.Equal(char.IsSurrogate(c), char.IsSurrogate(folded));
            if (char.IsSurrogate(c)) Assert.Equal(c, folded);
            // What the old comparison took as the same still is.
            Assert.Equal(folded, FindFolding.Of(char.ToUpperInvariant(c)));
        }
    }

    [Theory]
    [InlineData("计划", "2026年度計畫_V2.docx")]
    [InlineData("ｖ2 報表", "帐务报表v2.xlsx")]
    [InlineData("头发", "頭髮護理.pdf")]
    public void FilterAndSearchFindTheOtherWriting(string typed, string name)
    {
        var filter = new NameFilter(typed);
        Assert.True(filter.Matches(name));
        var listing = Listing.Create([new FileEntry("別的.txt", 0, 0, default), new FileEntry(name, 0, 0, default)], default);
        Assert.Equal(name, listing[Assert.Single(filter.Apply(listing)!)].Name);
        var index = new NameIndex("");
        index.Add("別的.txt", -1);
        index.Add(name, -1);
        Assert.Equal([1], index.Search(filter));
    }

    [Theory]
    [InlineData("计划", "年度計畫.docx")]
    [InlineData("*.ＤＯＣ?", "檔案.docx")]
    [InlineData("*.txt; 头发*", "頭髮護理.pdf")]
    [InlineData("圖？", "地圖？.txt")]
    [InlineData("＊.txt", "星＊.txt")]
    [InlineData("*＊.txt", "星﹡.txt")]
    [InlineData("*？?.txt", "星﹖月.txt")]
    [InlineData("圖＼卷*", "圖﹨卷.txt")]
    [InlineData(@"圖\卷", "地圖＼卷.txt")]
    [InlineData(@"圖\?卷", "圖﹨甲卷")]
    [InlineData(@"圖\*卷", "圖＼甲乙卷")]
    [InlineData(@"圖\", "地圖﹨")]
    public void Pattern_selection_finds_the_same_writing_as_the_filter(string typed, string name)
    {
        var entry = new FileEntry(name, 1, 0, FileAttributes.Normal);
        var marks = new MarkSet();
        var pattern = new Pattern(typed);
        Assert.True(pattern.Matches(name));
        marks.Match([entry], pattern, true);
        Assert.True(marks.Contains(name));
        marks.Match([entry], pattern, false);
        Assert.False(marks.Contains(name));
    }

    [Theory]
    [InlineData("圖？", "地圖甲.txt")]
    [InlineData("＊.txt", "星.txt")]
    [InlineData("*＊.txt", "星.txt")]
    [InlineData("*？?.txt", "星月.txt")]
    [InlineData("圖＼卷*", "圖卷.txt")]
    [InlineData(@"圖\卷", "地圖卷.txt")]
    [InlineData(@"圖\?卷", "圖甲卷")]
    [InlineData(@"\?", "甲")]
    [InlineData("＊.＊", "note")]
    public void Folding_does_not_create_wildcards(string query, string name) =>
        Assert.False(new Pattern(query).Matches(name));

    [Fact]
    public void Matching_folds_only_for_finding_and_keeps_distinct_names()
    {
        var marks = new MarkSet();
        FileEntry[] entries = [new("頭髮.txt", 1, 0, default), new("頭發.txt", 2, 0, default)];
        marks.Match(entries, new Pattern("头发"), true);
        Assert.Equal(entries, marks.Choose(entries, null).Items);
        Assert.True(new Pattern("檔").Matches(new string('長', 70_000) + "档.txt"));
    }

    [Fact]
    public void VeryLongNamesAreFiltered() => Assert.True(new NameFilter("尾").Matches(new string('長', 70_000) + "尾"));

    [Fact]
    public void SearchCrossesBlocksAndNeverTwoNames()
    {
        var index = new NameIndex("");
        for (var i = 0; i < 30_000; i++) index.Add(i % 1000 == 0 ? $"臺帳{i}" : $"other{i}", -1);
        Assert.Equal(Enumerable.Range(0, 30).Select(i => i * 1000), index.Search(new NameFilter("台账")));
        Assert.Empty(index.Search(new NameFilter("1other")));
    }
}

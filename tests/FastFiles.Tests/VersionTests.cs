using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class VersionTests
{
    [Theory]
    [InlineData("甲乙_20260105.docx", "甲乙_20260212.docx", false)]
    [InlineData("甲乙_v2_初稿.docx", "甲乙_v2_定稿.docx", false)]
    [InlineData("甲乙_v2.docx", "甲乙_v2_定稿.docx", true)]
    [InlineData("甲乙_old.docx", "甲乙.docx", false)]
    [InlineData("甲乙 - 複製.docx", "甲乙.docx", false)]
    [InlineData("甲乙(1).sql.bak", "甲乙(1).sql", false)]
    [InlineData("甲乙_20260105.docx", "甲乙_20260212_1200.docx", true)]
    // A word on one side alone says nothing, also where that file or the other is a copy.
    [InlineData("報告.docx", "報告_定稿 - 複製.docx", true)]
    [InlineData("報告.docx", "報告_定稿.docx", true)]
    [InlineData("報告 - 複製.docx", "報告_定稿.docx", true)]
    // Unless the word is "old"; and of two with the same words the copy is behind.
    [InlineData("報告_old - 複製.docx", "報告.docx", false)]
    [InlineData("報告 - 複製.docx", "報告.docx", false)]
    public void AtOneTimeAndNumberTheNamesOrderTheFilesOrTheOrderIsUnclear(string older, string newer, bool unclear)
    {
        foreach (var listing in new[] { Files((older, 5), (newer, 5)), Files((newer, 5), (older, 5)) })
        {
            var stack = Assert.Single(Versions.Find(listing).Stacks);
            Assert.Equal(unclear, stack.UnclearOrder);
            if (!unclear) Assert.Equal(newer, listing[stack.Shown].Name);
        }
    }

    [Theory]
    [InlineData("api.v2.client.cs", "api.v3.client.cs")]
    public void AVersionBetweenDotsIsOneInTheMiddleOfAName(string a, string b)
    {
        Assert.Equal(VersionVerdict.Possible, Versions.Judge(a, "api.client.cs"));
        Assert.Equal(VersionVerdict.Possible, Versions.Judge(a, b));
    }

    private static readonly string SharedFile = Path.Combine(AppContext.BaseDirectory, "shared", "version-names.json");

    public static TheoryData<string, string, string, string> Cases()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(SharedFile));
        var cases = new TheoryData<string, string, string, string>();
        foreach (var c in json.RootElement.GetProperty("cases").EnumerateArray())
            cases.Add(c.GetProperty("id").GetString()!, c.GetProperty("a").GetString()!, c.GetProperty("b").GetString()!, c.GetProperty("expect").GetString()!);
        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void SharedCases(string id, string a, string b, string expect)
    {
        var expected = Enum.Parse<VersionVerdict>(expect, true);
        Assert.Equal((id, expected, expected), (id, Versions.Judge(a, b), Versions.Judge(b, a)));
    }

    [Fact]
    public void TheSharedFileIsTheOneThatWasRead() =>
        Assert.Equal("bc936ca56b955d3dd0b1f8fa5740e147975cab597bd36857ffbaee96b58f2d50",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(SharedFile))));

    private static Listing Files(params (string Name, long Time)[] files) =>
        Listing.Create([.. files.Select(f => new FileEntry(f.Name, 1, f.Time, FileAttributes.Normal))], default);

    private static Listing Files(params string[] names) => Files([.. names.Select(n => (n, 0L))]);

    // Stacks as their names, and suggestions as their names, in an order that does not depend on the input.
    private static (string Stacks, string Suggestions) Found(Listing listing)
    {
        var found = Versions.Find(listing);
        string Join(IEnumerable<IEnumerable<int>> groups) => string.Join(" | ",
            groups.Select(g => string.Join(", ", g.Select(i => listing[i].Name).Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal));
        return (Join(found.Stacks.Select(s => s.Files.Select(f => f.Index))), Join(found.Suggestions));
    }

    [Fact]
    public void FarNumbersAreJoinedThroughTheFilesInBetween()
    {
        string[] names = [.. new[] { 8, 12, 17, 22 }.Select(n => $"對帳程序_{n}.sql")];
        Assert.Equal(VersionVerdict.Possible, Versions.Judge(names[0], names[^1]));
        Assert.Equal((string.Join(", ", names.Order(StringComparer.Ordinal)), ""), Found(Files(names)));
        var apart = new[] { "對帳程序_8.sql", "對帳程序_9.sql", "對帳程序_80.sql", "對帳程序_81.sql" };
        var found = Found(Files(apart));
        Assert.Equal("對帳程序_8.sql, 對帳程序_9.sql | 對帳程序_80.sql, 對帳程序_81.sql", found.Stacks);
        Assert.Equal(string.Join(", ", apart.Order(StringComparer.Ordinal)), found.Suggestions);
    }

    [Fact]
    public void PossibleNeverJoins()
    {
        var found = Found(Files("月報_202601.csv", "月報_202602.csv", "api_v1_client.sql", "api_v2_client.sql", "報表.docx", "報表.pdf"));
        Assert.Equal("", found.Stacks);
        Assert.Equal("api_v1_client.sql, api_v2_client.sql | 報表.docx, 報表.pdf | 月報_202601.csv, 月報_202602.csv", found.Suggestions);
    }

    [Theory]
    [InlineData("合約A.docx", "合約B.docx")]
    [InlineData("第1章.txt", "第2章.txt")]
    [InlineData("12月.xlsx", "11月.xlsx")]
    [InlineData("IMG_0001.jpg", "IMG_0002.jpg")]
    [InlineData("旅遊_1.jpg", "旅遊_2.jpg")]
    [InlineData("旅遊 (1).jpg", "旅遊 (2).jpg")]
    [InlineData("發票_001.pdf", "發票_002.pdf")]
    [InlineData("發票_1.pdf", "發票_2.pdf")]
    [InlineData("Straße.txt", "Straẞe.txt")]
    [InlineData("İnfo.txt", "info.txt")]
    [InlineData("衞生.txt", "衛生.txt")]
    [InlineData("麪包.txt", "麵包.txt")]
    [InlineData("數値.txt", "數值.txt")]
    [InlineData("査詢.txt", "查詢.txt")]
    [InlineData("附件_1.docx", "附件_2.docx")]
    [InlineData("日報_1224.docx", "日報_1225.docx")]
    [InlineData("setup_v1.exe", "setup_v2.exe")]
    [InlineData("捷徑.lnk", "捷徑 - 複製.lnk")]
    [InlineData("~$報告.docx", "~$報告_v2.docx")]
    [InlineData("photocopy.docx", "photo.docx")]
    [InlineData("報告\u202E_v1.docx", "報告\u202E_v2.docx")]
    [InlineData("報告_v1.docx.", "報告_v2.docx.")]
    [InlineData("發票.pdf", "發票 (1).pdf")]
    [InlineData("報告_v1 (1).docx", "報告_v2.docx")]
    [InlineData("會議_2026_1224.docx", "會議_2026_1225.docx")]
    [InlineData("旅遊_1.dng", "旅遊_2.dng")]
    [InlineData("旅遊_1.m4v", "旅遊_2.m4v")]
    [InlineData("旅遊_1.heif", "旅遊_2.heif")]
    [InlineData("旅遊_1.cr2", "旅遊_2.cr2")]
    [InlineData("旅遊_1.cr3", "旅遊_2.cr3")]
    [InlineData("旅遊_1.nef", "旅遊_2.nef")]
    [InlineData("旅遊_1.arw", "旅遊_2.arw")]
    [InlineData("旅遊_1.wmv", "旅遊_2.wmv")]
    [InlineData("旅遊_1.webm", "旅遊_2.webm")]
    [InlineData("旅遊_1.flac", "旅遊_2.flac")]
    [InlineData("旅遊_1.aac", "旅遊_2.aac")]
    [InlineData("旅遊_1.ogg", "旅遊_2.ogg")]
    public void NamesThatMustNotBeStacked(string a, string b) => Assert.Equal("", Found(Files(a, b)).Stacks);

    [Fact]
    public void FewerThanTwoFilesNeedNoGroupingAndStillRespectCancellation()
    {
        var directory = new FileEntry("leaf_v1.txt", 0, 1, FileAttributes.Directory);
        var file = new FileEntry("leaf_v2.txt", 1, 2, FileAttributes.Normal);
        foreach (var listing in new[] { Listing.Empty, Listing.Create([directory], default),
            Listing.Create([file], default), Listing.Create([file, directory], default) })
        {
            var found = Versions.Find(listing, TestContext.Current.CancellationToken);
            Assert.Empty(found.Stacks);
            Assert.Empty(found.Suggestions);
            Assert.ThrowsAny<OperationCanceledException>(() => Versions.Find(listing, new CancellationToken(true)));
        }
    }

    [Fact]
    public void FoldersProgramsAndScriptsAreNeverInAStack()
    {
        var listing = Listing.Create(
        [
            new FileEntry("專案_v1", 0, 0, FileAttributes.Directory), new FileEntry("專案_v2", 0, 0, FileAttributes.Directory),
            new FileEntry("轉檔_v1.ps1", 1, 0, default), new FileEntry("轉檔_v2.ps1", 1, 0, default),
        ], default);
        var found = Versions.Find(listing);
        Assert.Empty(found.Stacks);
        Assert.Empty(found.Suggestions);
    }

    [Fact]
    public void TheHighestNumberIsShownAndPartsAreMarked()
    {
        var listing = Files(("月結報告.docx", 1), ("月結報告 v1.10.docx", 3), ("月結報告 v1.9.docx", 2));
        var stack = Assert.Single(Versions.Find(listing).Stacks);
        Assert.False(stack.UnclearOrder);
        Assert.Equal("月結報告 v1.10.docx", listing[stack.Shown].Name);
        var marked = stack.Files.Select(f => listing[f.Index].Name.Substring(f.PartStart, f.PartLength));
        Assert.Equal(["v1.10", "v1.9", ""], marked);
    }

    [Fact]
    public void ANumberThatDisagreesWithTheTimeIsUnclearAndTheNewestIsShown()
    {
        var listing = Files(("合約_v2.docx", 9), ("合約_v3.docx", 5));
        var stack = Assert.Single(Versions.Find(listing).Stacks);
        Assert.True(stack.UnclearOrder);
        Assert.Equal("合約_v2.docx", listing[stack.Shown].Name);
    }

    [Fact]
    public void WithoutNumbersTheNewestIsShownAndACopyOrBackupIsNotPreferred()
    {
        var listing = Files(("需求 - 複製.docx", 5), ("需求.docx", 5), ("需求.docx.bak", 9));
        var stack = Assert.Single(Versions.Find(listing).Stacks);
        Assert.Equal("需求.docx", listing[stack.Shown].Name);
        Assert.Equal("需求.docx.bak", listing[stack.Files[^1].Index].Name);
    }

    private static readonly string[] Many =
    [
        "帳務_v1.sql", "帐务_v2.sql", "帳務.sql", "帳務.sql.bak", "帳務_8.sql", "帳務_9.sql", "帳務_80.sql", "帳務 - 複製.sql", "帳務(PROD).sql",
        "帳務(甲).sql", "帳務_20260105.sql", "帳務_20260105.csv", "帳務_20260106.csv", "帳務.csv", "帳務_2026.csv", "帳務.txt", "api_v1_x.sql",
        "api_x.sql", "api_v2_x.sql", "照片.jpg", "照片 (1).jpg", "照片 (2).jpg", "其他_v1.docx", "其他_v2.pdf", "其他_final.docx",
        "帳務 (1).sql", "帳務 (2).sql", "帳務 (1) - 複製.sql", "帳務 - 複製 (2).sql", "帳務 - 複製 (3).sql", "帳務_v3 (1).sql",
    ];

    private static void FindIsWhatTheJudgementJoins(string[] names)
    {
        // The same answer the slow way: compare every pair and follow the links.
        var group = names.ToDictionary(n => n, n => n);
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var a in names)
                foreach (var b in names)
                    if (string.CompareOrdinal(group[b], group[a]) < 0 && Versions.Judge(a, b) == VersionVerdict.Same)
                        (group[a], changed) = (group[b], true);
        }
        var expected = string.Join(" | ", group.GroupBy(p => p.Value).Where(g => g.Count() > 1)
            .Select(g => string.Join(", ", g.Select(p => p.Key).Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal));
        Assert.Equal(expected, Found(Files(names)).Stacks);

        var listing = Files(names);
        foreach (var file in Versions.Find(listing).Stacks.SelectMany(s => s.Files))
        {
            var length = listing[file.Index].Name.Length;
            Assert.InRange(file.PartStart, 0, length);
            Assert.InRange(file.PartLength, 0, length - file.PartStart);
            Assert.All(file.Unlike, at => Assert.InRange(at, 0, length - 1));
        }
    }

    [Theory]
    [InlineData("甲乙(a)(b).txt", "甲乙(a;b).txt")]
    [InlineData("甲乙(a)(b).txt", "甲乙(a；b).txt")]
    public void NotesThatTogetherSpellAnotherNoteAreNotTheSame(string two, string one)
    {
        Assert.NotEqual(VersionVerdict.Same, Versions.Judge(two, one));
        Assert.Empty(Versions.Find(Files(two, one)).Stacks);
        Assert.Empty(Versions.Find(Files(one, two)).Stacks);
    }

    [Fact]
    public void StacksAreWhatTheJudgementJoinsInAnyOrder()
    {
        FindIsWhatTheJudgementJoins(Many);
        var random = new Random(7);
        var first = Found(Files(Many));
        for (var i = 0; i < 20; i++) Assert.Equal(first, Found(Files([.. Many.OrderBy(_ => random.Next())])));
    }

    [Fact]
    public void OnlyTheLastSeriesCanBridgeNearbyVersions()
    {
        string[] names =
        [
            "清單_1_5.sql", "清單_1_10.sql", "清單_1_15.sql", "清單_2_5.sql", "清單_2_10.sql",
            "清單(1)_5.sql", "清單(1)_10.sql", "清單_1_5.sql.bak", "清單_1_5.sql.old",
        ];
        Assert.Equal(3, Versions.Find(Files(names)).Stacks.Count);
        FindIsWhatTheJudgementJoins(names);
        FindIsWhatTheJudgementJoins([.. names.Reverse()]);
    }

    [Fact]
    public void GeneratedNamesAreStackedAsTheyAreJudged()
    {
        string[] stems = ["報表", "报表", "Plan", "plan b", "Copy of 報表"];
        string[] marks = ["", "_v1", "_v2", "_8", "_20", "_final", "_20260105", "_20260106", "_2026", "_1224", " - 複製", " copy", "(PROD)", "(甲)"];
        string[] numbers = ["", " (1)", " (2)"];
        string[] endings = [".sql", ".csv", ".jpg", ".docx", ".docx.bak", ""];
        var random = new Random(11);
        string Pick(string[] from) => from[random.Next(from.Length)];
        for (var round = 0; round < 100; round++)
        {
            string[] names = [.. Enumerable.Range(0, 30).Select(_ => Pick(stems) + Pick(marks) + Pick(numbers) + Pick(marks) + Pick(numbers) + Pick(endings)).Distinct()];
            FindIsWhatTheJudgementJoins(names);
        }
        // Several notes, and what a note may contain: the signs that could be taken for a join, in both widths.
        string[] notes =
        [
            "", "(a)", "(b)", "(a)(b)", "(b)(a)", "(a;b)", "(a；b)", "【a】(b)", "(a/b)", "(a／b)", "(a,b)", "(a+b)", "(a|b)", "（ａ）（ｂ）",
            "(乾料)", "(幹料)(a)",
        ];
        for (var round = 0; round < 50; round++)
        {
            string[] names = [.. Enumerable.Range(0, 30).Select(_ => "甲乙" + Pick(notes) + Pick(numbers) + Pick(notes) + Pick(endings)).Distinct()];
            FindIsWhatTheJudgementJoins(names);
        }
    }

    [Theory]
    [InlineData("報告_old.docx", "報告_new.docx")]
    [InlineData("報告_final.docx", "報告_final2.docx")]
    [InlineData("報告_初稿.docx", "報告_定稿.docx")]
    public void WordsThatDisagreeWithTheTimeAreUnclear(string older, string newer)
    {
        Assert.True(Assert.Single(Versions.Find(Files((older, 9), (newer, 5))).Stacks).UnclearOrder);
        Assert.False(Assert.Single(Versions.Find(Files((older, 5), (newer, 9))).Stacks).UnclearOrder);
    }

    [Theory]
    [InlineData("轉檔作業(ReRun).sql", "轉檔作業(ReRun2).sql")]
    [InlineData("轉檔作業【final】.docx", "轉檔作業【final2】.docx")]
    public void TheCountOfAWordInBracketsIsRead(string older, string newer) =>
        Assert.True(Assert.Single(Versions.Find(Files((older, 9), (newer, 5))).Stacks).UnclearOrder);

    [Fact]
    public void TheNextNumberInBracketsKeepsTheBracket() => Assert.Equal("甲乙(初稿_9).docx", Versions.NextVersion("甲乙(初稿_8).docx", []));

    [Theory]
    [InlineData("需求.docx", 5, "需求.docx.bak", 9, true)]
    [InlineData("需求.docx", 9, "需求.docx.bak", 5, false)]
    public void ABackupThatIsAheadOfAllOthersIsUnclear(string name, long time, string backup, long backupTime, bool unclear)
    {
        var listing = Files((name, time), (backup, backupTime));
        var stack = Assert.Single(Versions.Find(listing).Stacks);
        Assert.Equal((unclear, name), (stack.UnclearOrder, listing[stack.Shown].Name));
    }

    private static IEnumerable<string> Marked(Listing listing, VersionStack stack) =>
        stack.Files.Select(f => string.Concat(f.Unlike.Select(at => listing[f.Index].Name[at]))).Order(StringComparer.Ordinal);

    [Theory]
    [InlineData("乾料清單_v1.docx", "Copy of 幹料清單_v2.docx")]
    [InlineData("清單(乾料)_v1.docx", "清單(幹料)_v2.docx")]
    [InlineData("清單_v1 (乾料).docx", "清單_v2 ( 幹料 ).docx")]
    public void StemsAndNotesThatOnlyFoldToTheSameAreMarked(string a, string b)
    {
        var listing = Files(a, b);
        var stack = Assert.Single(Versions.Find(listing).Stacks);
        Assert.Equal(["乾", "幹"], Marked(listing, stack));
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseAreNotMarked() =>
        Assert.All(Assert.Single(Versions.Find(Files("Plan(a)_v1.docx", "PLAN(A)_v2.docx")).Stacks).Files, f => Assert.Empty(f.Unlike));

    [Theory]
    [InlineData("報告_old.docx", 9, "報告.docx", 5, true)]
    [InlineData("報告_old.docx", 5, "報告.docx", 9, false)]
    public void AFileCalledOldThatIsNewerThanAPlainOneIsUnclear(string old, long time, string plain, long plainTime, bool unclear) =>
        Assert.Equal(unclear, Assert.Single(Versions.Find(Files((old, time), (plain, plainTime))).Stacks).UnclearOrder);

    [Fact]
    public void ABackupWithAHigherNumberThanAllFilesIsUnclear()
    {
        var stack = Assert.Single(Versions.Find(Files(("甲乙_v2.sql", 9), ("甲乙_v2.sql.bak", 5), ("甲乙_v3.sql.bak", 5))).Stacks);
        Assert.Equal((3, true), (stack.Files.Count, stack.UnclearOrder));
    }

    [Fact]
    public void AnEndingCanHaveSixteenUnitsAfterTheDot()
    {
        var suffix = new string('q', 16);
        Assert.Equal($"甲乙_v2.{suffix}", Versions.NextVersion($"甲乙_v1.{suffix}", []));
        Assert.Equal($"甲乙_v1.{suffix}q_v2", Versions.NextVersion($"甲乙_v1.{suffix}q", []));
    }

    [Theory]
    [InlineData("", 8)]
    [InlineData("(v2_final)", 6)]
    [InlineData("(v2_final_copy)", 5)]
    public void AtMostEightMarksAreTakenEvenInsideBrackets(string first, int count)
    {
        var eight = "甲乙" + first + string.Concat(Enumerable.Repeat("_v1", count));
        Assert.Equal(VersionVerdict.Same, Versions.Judge(eight + ".txt", "甲乙.txt"));
        Assert.Equal(VersionVerdict.Different, Versions.Judge(eight + "_v1.txt", "甲乙.txt"));
    }

    [Fact]
    public void ASeriesOfDownloadsIsSuggestedOnlyUpToTwoHundredFiles()
    {
        static VersionGroups Downloads(int count) =>
            Versions.Find(Files(Enumerable.Range(1, count).Select(i => $"報告 ({i}).pdf").ToArray()));

        var limit = Downloads(200);
        Assert.Empty(limit.Stacks);
        Assert.Equal(Enumerable.Range(0, 200), Assert.Single(limit.Suggestions));
        var over = Downloads(201);
        Assert.Empty(over.Stacks);
        Assert.Empty(over.Suggestions);
    }

    [Fact]
    public void TooLargeAGroupIsLeftApart()
    {
        static string[] Series(int count) => [.. Enumerable.Range(1, count).Select(i => $"紀錄_v{i}.docx")];
        Assert.Single(Versions.Find(Files(Series(Versions.MostInAStack))).Stacks);
        var found = Versions.Find(Files(Series(Versions.MostInAStack + 1)));
        Assert.Empty(found.Stacks);
        Assert.Empty(found.Suggestions);
    }

    [Fact]
    public void HostileNamesDoNotFail()
    {
        string[] names =
        [
            new string('9', 250) + ".txt", "報告_v" + new string('9', 200) + ".docx", "報告_" + new string('1', 200), new string('(', 250),
            new string(')', 250), new string('_', 250), "v", ".", "..", "", " ", "第版", "第十十十版", "a\u0000b_v1", "\uD800_v1.txt", "x" + new string('版', 250),
            "規格書 v1.\uFF12", "規格書_v2.\u2460", "報告V.1\uFF0E2", "報告_v\uFF11\uFF0E\uFF12.docx", "甲乙\uFF08\uFF11\uFF09.docx",
            string.Concat(Enumerable.Repeat("_v1", 80)), string.Concat(Enumerable.Repeat(" - 複製", 30)) + ".docx", new string('長', 300),
        ];
        Versions.Find(Files(names));
        foreach (var a in names)
        {
            var next = Versions.NextVersion(a, names);
            Assert.True(next is null || SafeNames.IsNewName(next) && !names.Contains(next, StringComparer.OrdinalIgnoreCase));
            foreach (var b in names) Versions.Judge(a, b);
        }
    }

    [Fact]
    public void ACancelledSearchStopsBetweenTheGroupsToo()
    {
        // Nothing can cancel from inside the loop, and a clock would make the test a matter of luck: read the source.
        var folder = new DirectoryInfo(Source.App).Parent!.FullName;
        var source = File.ReadAllText(Path.Combine(folder, "FastFiles.Core", "Versions.cs"));
        Assert.Matches(@"foreach \(var head in first\.Values\)\s*\{[^{}]{0,120}stop\.ThrowIfCancellationRequested\(\);[^{}]*?JoinFiles\(", source);
    }

    [Fact]
    public void ACancelledSearchStops() =>
        Assert.ThrowsAny<OperationCanceledException>(() => Versions.Find(Files("甲乙_v1", "甲乙_v2"), new CancellationToken(true)));

    [Theory]
    [InlineData("報告 v1.3.docx", "報告 v1.4.docx")]
    [InlineData("報告_v2.docx", "報告_v3.docx")]
    [InlineData("報告_V09.docx", "報告_V10.docx")]
    [InlineData("報告 第二版.docx", "報告 第三版.docx")]
    [InlineData("報告第十版.docx", "報告第十一版.docx")]
    [InlineData("報告第十九版.docx", "報告第二十版.docx")]
    [InlineData("報告第九十九版.docx", "報告第100版.docx")]
    [InlineData("報告_1_5.sql", "報告_1_6.sql")]
    [InlineData("甲乙(1224_8).txt", "甲乙(1224_8)_v2.txt")]
    [InlineData("甲乙(1224_8)_3.sql", "甲乙(1224_8)_4.sql")]
    [InlineData("手冊第19版.pdf", "手冊第20版.pdf")]
    [InlineData("規格版本2", "規格版本3")]
    [InlineData("對帳程序_8.sql", "對帳程序_9.sql")]
    [InlineData("報告.docx", "報告_v2.docx")]
    [InlineData("報告 - 複製.docx", "報告_v2.docx")]
    [InlineData("報告_v2 - Copy (3).docx", "報告_v3.docx")]
    [InlineData("合約副本.docx", "合約副本_v2.docx")]
    [InlineData("附件(2).docx", "附件(2)_v2.docx")]
    [InlineData("日報_20261224.docx", "日報_20261224_v2.docx")]
    [InlineData("報告_v2_final.docx", "報告_v3_final.docx")]
    [InlineData("腳本.sql.bak", "腳本_v2.sql.bak")]
    [InlineData(".gitignore", ".gitignore_v2")]
    [InlineData("報告(v2).docx", "報告(v3).docx")]
    [InlineData("甲_v1.txt", "甲_v2.txt")]
    [InlineData("v2.sql", "v3.sql")]
    [InlineData("setup_v1.exe", "setup_v2.exe")]
    [InlineData("報告_v9999.docx", null)]
    public void TheNextVersion(string name, string? next) => Assert.Equal(next, Versions.NextVersion(name, []));

    [Theory]
    [InlineData("範例_v1.exe - Copy")]
    [InlineData("範例_v1.exe - Copy (2)")]
    [InlineData("範例_v1.ps1 - 複製")]
    [InlineData("範例_v1.cmd - 副本 - Copy (3)")]
    public void RemovingCopyMarksCannotTurnANonProgramIntoAProgram(string name)
    {
        Assert.False(SafeNames.IsProgram(name));
        // Not just any other name: none is proposed at all.
        Assert.Null(Versions.NextVersion(name, []));
    }

    [Fact]
    public void TheNextVersionStepsOverNamesThatExist()
    {
        Assert.Equal("報告_v4.docx", Versions.NextVersion("報告_v1.docx", ["報告_V2.DOCX", "報告_v3.docx"]));
        // Another writing is another file, so it does not take the name.
        Assert.Equal("报告_v2.docx", Versions.NextVersion("报告.docx", ["報告_v2.docx"]));
        Assert.Null(Versions.NextVersion(new string('長', 250) + ".docx", []));
    }
}

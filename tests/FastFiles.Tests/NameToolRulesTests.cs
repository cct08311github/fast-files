using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

/// <summary>The decisions of docs/reviews/2026-12-24-name-tools.md, each with names that show it.</summary>
public sealed class NameToolRulesTests
{
    private static Listing Files(params (string Name, long Time)[] files) =>
        Listing.Create([.. files.Select(f => new FileEntry(f.Name, 1, f.Time, FileAttributes.Normal))], default);

    private static VersionStack Stack(params (string Name, long Time)[] files) => Assert.Single(Versions.Find(Files(files)).Stacks);

    [Theory]
    [InlineData("頭髮.txt", "頭發.txt")]
    [InlineData("松山報告.docx", "鬆山報告.docx")]
    [InlineData("皇后.docx", "皇後.docx")]
    [InlineData("里程表.xlsx", "裡程表.xlsx")]
    [InlineData("姓范.docx", "姓範.docx")]
    [InlineData("面條.txt", "麵條.txt")]
    // The first name has a compatibility character, which looks like the other one.
    [InlineData("姓\uF9E1.txt", "姓\u674E.txt")]
    public void NamesWithoutMarksThatOnlyFoldingMakesOneAreNotStacked(string a, string b)
    {
        Assert.NotEqual(VersionVerdict.Same, Versions.Judge(a, b));
        Assert.Empty(Versions.Find(Files((a, 1), (b, 2))).Stacks);
    }

    [Theory]
    [InlineData("Report.txt", "REPORT.TXT")]
    [InlineData("報表ABC.txt", "報表ＡＢＣ.txt")]
    public void NamesThatDifferInCaseOrWidthOnlyAreStillOne(string a, string b) => Assert.Equal(VersionVerdict.Same, Versions.Judge(a, b));

    [Theory]
    [InlineData("甲乙.docx", "甲乙_v2.docx")]
    [InlineData("甲乙_v1_20261201.docx", "甲乙_v2_20261208.docx")]
    [InlineData("甲乙.docx", "甲乙.docx.bak")]
    [InlineData("甲乙.docx", "甲乙 - 複製.docx")]
    [InlineData("甲乙_final.docx", "甲乙_final2.docx")]
    [InlineData("甲乙_final_v1.docx", "甲乙_v2_final.docx")]
    [InlineData("甲乙_v2_final.docx", "甲乙_v2_final - 複製.docx")]
    [InlineData("甲乙.docx.bak", "甲乙.docx.old")]
    [InlineData("甲乙(v1_8).sql", "甲乙(v2_8).sql")]
    [InlineData("甲乙_v1.docx", "甲乙_v2.DOCX")]
    [InlineData("甲乙.docx", "甲乙.DOCX.BaK.oLd")]
    [InlineData("甲乙_1_5_v1.sql", "甲乙_1_10_v2.sql")]
    [InlineData("甲乙_1_5_v1.pdf", "甲乙_1_5_v2.pdf")]
    [InlineData("甲乙(1224_8)_v1.docx", "甲乙(1225_8)_v2.docx")]
    [InlineData("甲乙(1224_8).txt", "Copy of 甲乙(1224_8).txt")]
    public void FilesThatDifferByAClearMarkMakeAFirmStack(string a, string b) => Assert.True(Stack((a, 1), (b, 2)).Firm);

    [Theory]
    [InlineData("甲乙_20261201.docx", "甲乙_20261208.docx")]
    [InlineData("甲乙_v2_20261201.docx", "甲乙_v2_20261208.docx")]
    [InlineData("甲乙_8.sql", "甲乙_9.sql")]
    [InlineData("甲乙_20261201_1430.sql", "甲乙_20261201_1530.sql")]
    [InlineData("乾料_v1.docx", "幹料_v2.docx")]
    [InlineData("甲乙_v2.docx", "甲乙_v2.0.docx")]
    [InlineData("甲乙_v2.docx", "甲乙_v2_v2.docx")]
    [InlineData("甲乙_final_v2.docx", "甲乙_v2_final.docx")]
    [InlineData("甲乙_v2_final.docx", "甲乙_v2_final_final.docx")]
    [InlineData("甲乙_v2_final.docx", "甲乙_v2_final_v2.docx")]
    [InlineData("甲乙.docx.bak", "甲乙.docx.bak.bak")]
    [InlineData("甲乙.docx.bak.old", "甲乙.docx.old.bak")]
    public void FilesThatDifferOtherwiseMakeAStackThatStartsOpen(string a, string b) => Assert.False(Stack((a, 1), (b, 2)).Firm);

    [Fact]
    public void InAFirmStackOfGeneratedNamesEveryPairDiffersInAClearMark()
    {
        string[] versions = ["", "_v1", "_v2"];
        string[] words = ["", "_final", "_定稿"];
        string[] copies = ["", " - 複製", " - 複製 (2)"];
        string[] dates = ["", "_20261201", "_20261208"];
        string[] numbers = ["", "_8"];
        string[] backups = ["", ".bak"];
        var random = new Random(3);
        string Pick(string[] from) => from[random.Next(from.Length)];
        var firm = 0;
        for (var round = 0; round < 300; round++)
        {
            var marks = new Dictionary<string, string>();
            for (var i = 0; i < 4; i++)
            {
                var (version, word, copy, backup) = (Pick(versions), Pick(words), Pick(copies), Pick(backups));
                marks["甲乙" + Pick(numbers) + version + word + Pick(dates) + copy + ".sql" + backup] = string.Join('|', version, word, copy, backup);
            }
            var listing = Files([.. marks.Keys.Select(n => (n, 0L))]);
            foreach (var stack in Versions.Find(listing).Stacks.Where(s => s.Firm))
            {
                firm++;
                Assert.Equal(stack.Files.Count, stack.Files.Select(f => marks[listing[f.Index].Name]).Distinct().Count());
            }
        }
        Assert.True(firm > 10);
    }

    [Theory]
    [InlineData("Marketing copy.docx", "Marketing.docx")]
    [InlineData("病毒複製.pptx", "病毒.pptx")]
    [InlineData("資料庫複製.docx", "資料庫.docx")]
    [InlineData("誤差修正.xlsx", "誤差.xlsx")]
    [InlineData("NBA draft.xlsx", "NBA.xlsx")]
    [InlineData("What is new.docx", "What is.docx")]
    [InlineData("合約副本.docx", "合約.docx")]
    [InlineData("甲乙final.docx", "甲乙.docx")]
    public void AWordOfTheNameIsNoMark(string a, string b) => Assert.NotEqual(VersionVerdict.Same, Versions.Judge(a, b));

    [Theory]
    [InlineData("leaf.copy.docx")]
    [InlineData("leaf.draft2.docx")]
    [InlineData("leaf.old.docx")]
    [InlineData("leaf.new.docx")]
    [InlineData("leaf. final.docx")]
    [InlineData("leaf.rerun.docx")]
    [InlineData("leaf．copy 2.docx")]
    public void AnEnglishWordAfterADotIsNotAVersion(string name)
    {
        const string other = "leaf.docx";
        Assert.Equal(VersionVerdict.Different, Versions.Judge(name, other));
        Assert.Equal(VersionVerdict.Different, Versions.Judge(other, name));
        var files = Files((name, 1), (other, 2));
        var groups = Versions.Find(files);
        Assert.Empty(groups.Stacks);
        Assert.Equal(2, StackView.Arrange(files, groups, new HashSet<string>()).Rows.Length);
    }

    [Theory]
    [InlineData("甲乙定稿.docx", "甲乙.docx")]
    [InlineData("甲乙最終版.docx", "甲乙.docx")]
    [InlineData("甲乙 修正.docx", "甲乙.docx")]
    [InlineData("甲乙 副本.docx", "甲乙.docx")]
    [InlineData("甲乙-draft.docx", "甲乙.docx")]
    [InlineData("甲乙_draft.docx", "甲乙.docx")]
    [InlineData("甲乙 – draft.docx", "甲乙.docx")]
    [InlineData("甲乙 — draft.docx", "甲乙.docx")]
    [InlineData("甲乙[copy].docx", "甲乙.docx")]
    [InlineData("甲乙.docx.old", "甲乙.docx")]
    [InlineData("甲乙(new).docx", "甲乙.docx")]
    [InlineData("甲乙 - Copy (2).docx", "甲乙.docx")]
    public void AWordSetApartIsAMark(string a, string b) => Assert.Equal(VersionVerdict.Same, Versions.Judge(a, b));

    [Theory]
    [InlineData("合約_1.pdf", "合約_2.pdf")]
    [InlineData("客戶_1.xlsx", "客戶_2.xlsx")]
    [InlineData("客戶.xlsx", "客戶_2.xlsx")]
    public void ANumberBehindAnUnderscoreIsAVersionOnlyInCodeAndDocuments(string a, string b)
    {
        Assert.Equal(VersionVerdict.Possible, Versions.Judge(a, b));
        Assert.Empty(Versions.Find(Files((a, 1), (b, 2))).Stacks);
    }

    [Theory]
    [InlineData("清單_1_5_v1.pdf", "清單_2_5_v2.pdf")]
    [InlineData("清單_1_5.pdf", "清單_2_5.pdf")]
    [InlineData("清單_1_5_v1.pdf", "清單_5_v2.pdf")]
    [InlineData("清單_1_3_5_v1.xlsx", "清單_1_4_5_v2.xlsx")]
    [InlineData("清單_1_5_v1.sql", "清單_90_5_v2.sql")]
    [InlineData("清單_1_5_v1.sql", "清單(1)_5_v2.sql")]
    [InlineData("清單_1_5_v1.sql", "清單_1_11_v2.sql")]
    public void AnotherSeriesBeforeTheLastOneIsNotForgotten(string a, string b)
    {
        Assert.Equal(VersionVerdict.Possible, Versions.Judge(a, b));
        Assert.Equal(VersionVerdict.Possible, Versions.Judge(b, a));
        var found = Versions.Find(Files((a, 1), (b, 2)));
        Assert.Empty(found.Stacks);
        Assert.Equal(new[] { 0, 1 }, Assert.Single(found.Suggestions));
    }

    [Theory]
    [InlineData("甲乙(1224_8).txt", "甲乙(1225_8).txt")]
    [InlineData("Copy of 甲乙(1224_8).txt", "甲乙(1225_8).txt")]
    [InlineData("甲乙【1224_8_9】.docx", "甲乙【1225_8_9】.docx")]
    public void KeepingAMonthAndDayInTheStemKeepsTheirWholeBracket(string a, string b)
    {
        Assert.Equal(VersionVerdict.Different, Versions.Judge(a, b));
        Assert.Equal(VersionVerdict.Different, Versions.Judge(b, a));
        Assert.Empty(Versions.Find(Files((a, 1), (b, 2))).Stacks);
    }

    [Theory]
    [InlineData("甲乙第十2版.docx")]
    [InlineData("甲乙第3十七版.docx")]
    [InlineData("甲乙第十十版.docx")]
    [InlineData("甲乙第四十2版.docx")]
    public void AnInvalidChineseEditionStaysInTheName(string name)
    {
        Assert.Equal(VersionVerdict.Different, Versions.Judge(name, "甲乙.docx"));
        Assert.Empty(Versions.Find(Files((name, 1), ("甲乙.docx", 2))).Stacks);
        Assert.Equal(name[..^5] + "_v2.docx", Versions.NextVersion(name, []));
    }

    [Theory]
    [InlineData("甲乙_v1．docx", "甲乙_v2.docx")]
    [InlineData("甲乙_v1.ｄｏｃｘ", "甲乙_v2.docx")]
    [InlineData("甲乙_v1.頭髮", "甲乙_v2.頭發")]
    [InlineData("甲乙.docx．bak", "甲乙.docx")]
    public void FoldingCannotHideADifferentOriginalEnding(string a, string b)
    {
        var listing = Files((a, 1), (b, 2));
        var groups = Versions.Find(listing);
        Assert.False(Assert.Single(groups.Stacks).Firm);
        Assert.Equal(2, StackView.Arrange(listing, groups, new HashSet<string>()).Rows.Length);
    }

    [Fact]
    public void DatesThatDisagreeWithTheTimesLeaveTheOrderUnclear()
    {
        Assert.True(Stack(("日報_20261223.docx", 9), ("日報_20261224.docx", 5)).UnclearOrder);
        Assert.False(Stack(("日報_20261223.docx", 5), ("日報_20261224.docx", 9)).UnclearOrder);
    }

    [Fact]
    public void AFileWithoutANumberThatIsNewerThanTheHighestLeavesTheOrderUnclear()
    {
        var stack = Stack(("合約.docx", 9), ("合約_v2.docx", 5), ("合約_v3.docx", 6));
        Assert.True(stack.UnclearOrder);
        Assert.False(Stack(("合約.docx", 4), ("合約_v2.docx", 5), ("合約_v3.docx", 6)).UnclearOrder);
    }

    [Theory]
    [InlineData("甲乙 v  2.docx", "甲乙.docx", VersionVerdict.Different)]
    [InlineData("甲乙_20260105 1430.sql", "甲乙.sql", VersionVerdict.Different)]
    [InlineData("甲乙_20260105-1430.sql", "甲乙.sql", VersionVerdict.Different)]
    [InlineData("甲乙(這是一段很長很長很長很長很長很長很長很長的說明文字).txt", "甲乙.txt", VersionVerdict.Possible)]
    [InlineData("甲乙(a)(b).txt", "甲乙(b)(a).txt", VersionVerdict.Possible)]
    [InlineData("甲乙_v1.docx.bak", "甲乙_v2.docx", VersionVerdict.Possible)]
    [InlineData(".甲乙_v1", ".甲乙_v2", VersionVerdict.Same)]
    [InlineData("甲乙.1-rc", "甲乙_v2.1-rc", VersionVerdict.Different)]
    [InlineData("甲乙(a(b)).txt", "甲乙.txt", VersionVerdict.Different)]
    [InlineData("甲乙_1224 (1).txt", "甲乙_1225 (1).txt", VersionVerdict.Different)]
    [InlineData("甲乙_1224 - 複製.txt", "甲乙_1225 - 複製.txt", VersionVerdict.Possible)]
    [InlineData("notepart_1.sql", "notepart_2.sql", VersionVerdict.Same)]
    [InlineData("part_1.sql", "part_2.sql", VersionVerdict.Different)]
    [InlineData("甲乙.final.2", "甲乙.final.3", VersionVerdict.Different)]
    [InlineData("app.log.1", "app.log.2", VersionVerdict.Different)]
    [InlineData("手冊_v1.chm", "手冊_v2.chm", VersionVerdict.Different)]
    [InlineData("𠮷.txt", "𠮷_v2.txt", VersionVerdict.Different)]
    [InlineData("e\u0301.txt", "e\u0301_v2.txt", VersionVerdict.Same)]
    [InlineData("甲乙第0版.docx", "甲乙第九十九版.docx", VersionVerdict.Same)]
    [InlineData("甲乙第兩版.docx", "甲乙.docx", VersionVerdict.Different)]
    [InlineData("甲.txt", "甲_v2.txt", VersionVerdict.Different)]
    [InlineData("甲𠮷.txt", "甲𠮷_v2.txt", VersionVerdict.Same)]
    [InlineData("setup_v1.exe", "setup_v2.exe", VersionVerdict.Different)]
    [InlineData("甲乙(a[b]).txt", "甲乙.txt", VersionVerdict.Different)]
    [InlineData("甲乙[備註(一)].txt", "甲乙.txt", VersionVerdict.Different)]
    [InlineData("甲乙(a【b】).txt", "甲乙.txt", VersionVerdict.Different)]
    [InlineData("甲乙【a〔b〕】.txt", "甲乙.txt", VersionVerdict.Different)]
    [InlineData("甲乙_v 1.txt", "甲乙.txt", VersionVerdict.Different)]
    [InlineData("甲乙_v1.txt", "甲乙.txt", VersionVerdict.Same)]
    [InlineData("Copy of notes (2).txt", "notes.txt", VersionVerdict.Same)]
    [InlineData("notes (2).txt", "notes.txt", VersionVerdict.Possible)]
    [InlineData("甲乙_v2025.docx", "甲乙_v2026.docx", VersionVerdict.Possible)]
    [InlineData("甲乙_v1224.docx", "甲乙_v1225.docx", VersionVerdict.Different)]
    [InlineData("甲乙(v1_8).jpg", "甲乙(v2_8).jpg", VersionVerdict.Possible)]
    public void TheRulesOfTheReadme(string a, string b, VersionVerdict expected)
    {
        Assert.Equal(expected, Versions.Judge(a, b));
        Assert.Equal(expected, Versions.Judge(b, a));
    }

    [Theory]
    [InlineData("規格書 v1.\uFF12")]
    [InlineData("規格書_v2.\u2460")]
    [InlineData("報告V.1\uFF0E2")]
    [InlineData("報告_v\uFF11\uFF0E\uFF12.docx")]
    public void TheNextVersionOfANameWithWideSignsDoesNotFail(string name)
    {
        var next = Versions.NextVersion(name, []);
        Assert.True(next is null || SafeNames.IsNewName(next));
    }

    [Fact]
    public void ANameAmongTheFilesIsTakenAlsoWhenItIsNotPassedAsExisting()
    {
        var rules = RenameByExample.Rules("報告_1.txt", "1_報告.txt");
        var proposal = RenameByExample.Propose(rules[0], [], ["報告_2.txt", "2_報告.txt"], [])[0];
        Assert.Equal(RenameCertainty.Unsure, proposal.Certainty);
    }

    [Fact]
    public void ASecondReadingKeepsAFileUnsureUntilTheUserChoseAndIsShown()
    {
        var rules = RenameByExample.Rules("台北_3.docx", "第3季_台北.docx");
        var proposal = RenameByExample.Propose(rules[0], [.. rules.Skip(1)], ["高雄_5.docx"], [])[0];
        Assert.Equal(("第5季_高雄.docx", RenameCertainty.Unsure, "第3季_高雄.docx"), (proposal.NewName, proposal.Certainty, proposal.OtherName));
        Assert.Equal(RenameCertainty.Certain, RenameByExample.Propose(rules[0], [], ["高雄_5.docx"], [])[0].Certainty);
    }

    public static TheoryData<int> Unseen() =>
    [
        0x00AD, 0x034F, 0x115F, 0x1160, 0x17B4, 0x180B, 0x180E, 0x200B, 0x2061, 0x2064, 0x206A, 0x206F, 0x2800, 0x3164, 0xFEFF,
        0xFFA0, 0xFFF9, 0xFFFB, 0x0600, 0x1D173, 0xE0001, 0xE0041,
    ];

    [Theory]
    [MemberData(nameof(Unseen))]
    public void ANewNameNeverGetsACharacterThatCannotBeSeen(int code)
    {
        var sign = char.ConvertFromUtf32(code);
        Assert.False(SafeNames.IsNewName($"報告{sign}.docx"));
        Assert.DoesNotContain(sign, SafeNames.Shown($"報告{sign}.docx"), StringComparison.Ordinal);
        // What exists can still be copied and opened.
        Assert.True(SafeNames.IsOneName($"報告{sign}.docx") && SafeNames.IsExact($"報告{sign}.docx"));
        Assert.Empty(RenameByExample.Rules("報告.docx", $"計畫{sign}.docx"));
    }

    [Theory]
    [InlineData("\u200C")]
    [InlineData("\u200D")]
    [InlineData("\uFE0F")]
    public void JoinersMayBeInANewNameAndAreShownAsABox(string sign)
    {
        Assert.True(SafeNames.IsNewName($"報告{sign}.docx"));
        Assert.Equal("報告\u25A1.docx", SafeNames.Shown($"報告{sign}.docx"));
    }

    private static string[] SharedEndings() => [.. File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "shared", "runnable-endings.txt"))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l[0] != '#')];

    [Fact]
    public void TheEndingsOfProgramsAreThoseOfTheSharedFile()
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "shared", "runnable-endings.txt"));
        Assert.DoesNotContain('\r', text);
        var shared = SharedEndings();
        Assert.Equal(shared.Order(StringComparer.Ordinal), shared);
        Assert.All(shared, e => Assert.Equal(e.ToLowerInvariant(), e));
        Assert.Equal(SafeNames.ProgramEndings.Order(StringComparer.Ordinal), shared);
    }

    [Fact]
    public void ALongEndingOrABackupCannotDisguiseAProgramInAPair()
    {
        foreach (var ending in SharedEndings())
        {
            var file = "notes" + ending;
            var copy = "Copy of " + file;
            // A script that is also source code may be judged as a pair but never joins a stack.
            var script = ending is ".js" or ".jse" or ".py" or ".pyw" or ".vb" or ".vbs" or ".wsf"
                or ".ps1" or ".psm1" or ".sh" or ".bat" or ".cmd";
            var expected = script ? VersionVerdict.Same : VersionVerdict.Different;
            Assert.Equal(expected, Versions.Judge(copy, file));
            Assert.Equal(expected, Versions.Judge(file, file + ".bak"));
            var groups = Versions.Find(Files((file, 1), (copy, 2)));
            Assert.Empty(groups.Stacks);
            Assert.Empty(groups.Suggestions);
        }
    }

    [Fact]
    public void BracketsCannotTurnAMediaCounterIntoAVersion()
    {
        var groups = Versions.Find(Files(("照片甲(v1_8).jpg", 1), ("照片甲(v2_8).jpg", 2)));
        Assert.Empty(groups.Stacks);
        Assert.Equal(new[] { 0, 1 }, Assert.Single(groups.Suggestions));
    }

    [Theory]
    [InlineData(".mst"), InlineData(".wsc"), InlineData(".sct"), InlineData(".ws"), InlineData(".hlp"), InlineData(".appinstaller")]
    [InlineData(".searchconnector-ms"), InlineData(".website"), InlineData(".diagcab"), InlineData(".msu"), InlineData(".theme")]
    [InlineData(".themepack"), InlineData(".xll"), InlineData(".xlam"), InlineData(".accde"), InlineData(".mde"), InlineData(".ade")]
    [InlineData(".xbap"), InlineData(".pyz"), InlineData(".pyzw"), InlineData(".wsb"), InlineData(".scr")]
    [InlineData(".cab"), InlineData(".ps1xml"), InlineData(".psd1"), InlineData(".cdxml")]
    public void AnEndingThatRunsCountsForStacksRenamingAndOpening(string ending)
    {
        // Opening asks first for what IsProgram says.
        Assert.True(SafeNames.IsProgram("甲乙" + ending.ToUpperInvariant()));
        Assert.Empty(Versions.Find(Files(("甲乙_v1" + ending, 1), ("甲乙_v2" + ending, 2))).Stacks);
        var proposal = RenameByExample.Propose(RenameByExample.Rules("甲乙" + ending + ".txt", "甲乙" + ending)[0], [], ["丙丁" + ending + ".txt"], [])[0];
        Assert.Null(proposal.NewName);
    }

    [Theory]
    [InlineData(".xlsm"), InlineData(".docm"), InlineData(".pptm"), InlineData(".html")]
    public void DocumentsThatMayCarryCodeKeepTheirStacks(string ending)
    {
        Assert.False(SafeNames.IsProgram("甲乙" + ending));
        Assert.Single(Versions.Find(Files(("甲乙_v1" + ending, 1), ("甲乙_v2" + ending, 2))).Stacks);
    }
}

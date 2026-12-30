using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class RenameByExampleTests
{
    private static IReadOnlyList<RenameProposal> Propose(string from, string to, string[] files, string[]? existing = null)
    {
        var rules = RenameByExample.Rules(from, to);
        return RenameByExample.Propose(rules[0], [.. rules.Skip(1)], files, existing ?? files);
    }

    // The likeliest rule, as after the user chose it.
    private static IReadOnlyList<RenameProposal> Chosen(string from, string to, string[] files, string[]? existing = null) =>
        RenameByExample.Propose(RenameByExample.Rules(from, to)[0], [], files, existing ?? files);

    [Theory]
    // Reorder, delete, insert.
    [InlineData("台北_月報_王小明.docx", "王小明-台北月報.docx", "高雄_週報_李大同.docx", "李大同-高雄週報.docx")]
    [InlineData("報告.docx", "新報告.docx", "清單.xlsx", "新清單.xlsx")]
    [InlineData("会议纪录.docx", "2026会议纪录(定稿).docx", "培训记录.pdf", "2026培训记录(定稿).pdf")]
    [InlineData("IMG_0001.jpg", "旅行_0001.jpg", "IMG_0027.JPG", "旅行_0027.JPG")]
    // Dates, also of the Republic.
    [InlineData("日報_20260105.txt", "1150105_日報.txt", "週報_20261231.txt", "1151231_週報.txt")]
    [InlineData("日報_1150105.txt", "日報_2026-01-05.txt", "日報_1151231.txt", "日報_2026-12-31.txt")]
    [InlineData("紀錄 2026.03.04.md", "115年3月4日 紀錄.md", "紀錄 2026.11.12.md", "115年11月12日 紀錄.md")]
    // Numbers.
    [InlineData("第7課.pdf", "第007課.pdf", "第12課.pdf", "第012課.pdf")]
    [InlineData("track_007.txt", "track_7.txt", "track_012.txt", "track_12.txt")]
    // Without an ending.
    [InlineData("備份_甲", "甲_備份", "備份_乙", "乙_備份")]
    public void TheExampleIsAppliedToOtherNames(string from, string to, string other, string expected)
    {
        var proposals = Chosen(from, to, [from, other]);
        Assert.Equal(to, proposals[0].NewName);
        Assert.Equal((expected, RenameCertainty.Certain), (proposals[1].NewName, proposals[1].Certainty));
    }

    [Theory]
    [InlineData("報告_2026.docx", "2026_報告.docx", "報告 2025.docx")]
    [InlineData("報告_2026.docx", "2026_報告.docx", "報告_2025_v2.docx")]
    [InlineData("日報_20260105.txt", "20260105.txt", "日報_20261345.txt")]
    public void AnotherStructureIsNotRenamed(string from, string to, string other)
    {
        var proposal = Propose(from, to, [other])[0];
        Assert.Equal((null, RenameCertainty.Unsure), (proposal.NewName, proposal.Certainty));
        Assert.NotEqual("", proposal.Reason);
    }

    [Fact]
    public void DroppingAnotherWordIsUnsure()
    {
        var proposals = Chosen("會議_1224.docx", "紀錄_1224.docx", ["會議_1201.docx", "合約_1202.docx"]);
        Assert.Equal(RenameCertainty.Certain, proposals[0].Certainty);
        Assert.Equal(("紀錄_1202.docx", RenameCertainty.Unsure), (proposals[1].NewName, proposals[1].Certainty));
    }

    [Theory]
    [InlineData("照片_2024.jpg", "照片.jpg", "合照_2019.jpg", "合照.jpg")]
    [InlineData("甲_20260105.txt", "甲.txt", "乙_20250301.txt", "乙.txt")]
    public void DroppingAnotherNumberOrDateIsUnsure(string from, string to, string other, string expected)
    {
        var proposal = Propose(from, to, [other])[0];
        Assert.Equal((expected, RenameCertainty.Unsure), (proposal.NewName, proposal.Certainty));
    }

    [Theory]
    [InlineData("2026_報告.txt", "2025_計畫.txt")]
    [InlineData("115_報告.txt", "114_計畫.txt")]
    [InlineData("202601_報告.txt", "202503_計畫.txt")]
    [InlineData("2026-01 報告.txt", "2025-03 計畫.txt")]
    [InlineData("115.01_報告.txt", "114.03_計畫.txt")]
    [InlineData("2026年1月報告.txt", "2025年3月計畫.txt")]
    [InlineData("115年01月報告.txt", "114年03月計畫.txt")]
    public void AYearOrMonthOfADateIsTakenFromEachFile(string to, string expected)
    {
        var proposals = Propose("報告_20260105.txt", to, ["計畫_20250301.txt"]);
        Assert.Equal(expected, proposals[0].NewName);
    }

    [Theory]
    [InlineData("26_報告.txt")]
    [InlineData("1月報告.txt")]
    public void DigitsOfADateInNoKnownWritingMakeEveryFileUnsure(string to)
    {
        var proposals = Propose("報告_20260105.txt", to, ["報告_20260105.txt", "報告_20250301.txt"]);
        Assert.All(proposals, p => Assert.Equal(RenameCertainty.Unsure, p.Certainty));
    }

    [Theory]
    [InlineData("1_2_3_4.txt")]
    [InlineData("1_1_2_2_3_3_4_4_完.txt")]
    public void ReadingsThatWereCutOffAreSaidAlsoForAChosenRule(string to)
    {
        var rules = RenameByExample.Rules("1_1_2_2_3_3_4_4.txt", to);
        Assert.Equal(8, rules.Count);
        foreach (var rule in rules)
        {
            var proposal = RenameByExample.Propose(rule, [], ["5_6_2_2_3_3_4_4.txt"], [])[0];
            Assert.Equal(RenameCertainty.Unsure, proposal.Certainty);
            Assert.Contains("更多解讀", proposal.Reason, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("甲.settingcontent-ms", "甲", "乙.settingcontent-ms", "乙")]
    [InlineData("甲.001", "甲", "乙.001", "乙")]
    [InlineData("甲.001", "甲.002", "甲.001", "甲.002")]
    public void AnEndingThatWindowsSeesMayNotChangeUnnoticed(string from, string to, string file, string expected)
    {
        var proposal = Propose(from, to, [file])[0];
        Assert.Equal((expected, RenameCertainty.Unsure), (proposal.NewName, proposal.Certainty));
        Assert.Contains("副檔名會改變", proposal.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void NoNameThatTurnsAFileIntoAProgramIsGiven()
    {
        var proposal = Propose("hosts", "hosts.example.com", ["hosts"])[0];
        Assert.Equal((null, RenameCertainty.Unsure), (proposal.NewName, proposal.Certainty));
    }

    [Fact]
    public void ANumberTypedOnceMayBeMeantAsTypedUntilTheUserChose()
    {
        var rules = RenameByExample.Rules("報表_12.xlsx", "12月報表.xlsx");
        Assert.Contains("原名的「12」", rules[0].Description, StringComparison.Ordinal);
        var typed = Assert.Single(rules.Skip(1), r => r.Description.Contains("固定文字「12月」", StringComparison.Ordinal));

        var likely = RenameByExample.Propose(rules[0], [.. rules.Skip(1)], ["報表_3.xlsx"], [])[0];
        Assert.Equal(("3月報表.xlsx", RenameCertainty.Unsure, "12月報表.xlsx"), (likely.NewName, likely.Certainty, likely.OtherName));
        Assert.Equal("12月報表.xlsx", RenameByExample.Propose(typed, [], ["報表_3.xlsx"], [])[0].NewName);
    }

    [Fact]
    public void AReadingOfTheFourthNumberCannotBeLostSilently()
    {
        var proposal = Assert.Single(Propose("甲_1_2_3_4.txt", "新版甲_1_2_3_4.txt", ["乙_1_2_3_9.txt"]));
        Assert.Equal(("新版乙_1_2_3_9.txt", RenameCertainty.Unsure), (proposal.NewName, proposal.Certainty));
        Assert.Contains("更多解讀", proposal.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ThreeTypedReadingsThatAgreeAreStillCertain()
    {
        var proposal = Assert.Single(Propose("甲_1_2_3.txt", "新版甲_1_2_3.txt", ["乙_1_2_3.txt"]));
        Assert.Equal(("新版乙_1_2_3.txt", RenameCertainty.Certain), (proposal.NewName, proposal.Certainty));
    }

    [Fact]
    public void AnInvalidFirstReadingStillOffersTheValidAlternative()
    {
        var proposal = Assert.Single(Propose("報表_12.txt", "COM12.txt", ["報表_1.txt"]));
        Assert.Null(proposal.NewName);
        Assert.Equal((RenameCertainty.Unsure, "新名稱無法使用", "COM12.txt"), (proposal.Certainty, proposal.Reason, proposal.OtherName));
    }

    [Fact]
    public void AValidExampleCanMakeAReservedNameForAnotherFile()
    {
        var proposal = Assert.Single(Chosen("甲_乙.txt", "甲乙.txt", ["CO_N.txt"]));
        Assert.Null(proposal.NewName);
        Assert.Equal((RenameCertainty.Unsure, "新名稱無法使用"), (proposal.Certainty, proposal.Reason));
    }

    [Theory]
    [InlineData("cat.txt", "category.txt", "dog.txt", "category.txt")]
    [InlineData("cat.txt", "bobcat.txt", "dog.txt", "bobcat.txt")]
    [InlineData("報告_7.txt", "報告_127.txt", "計畫_8.txt", "計畫_127.txt")]
    public void AWordOrNumberInsideALongerOneIsTypedLiterally(string from, string to, string file, string literal)
    {
        var proposal = Assert.Single(Chosen(from, to, [file]));
        Assert.Equal((literal, RenameCertainty.Unsure), (proposal.NewName, proposal.Certainty));
    }

    [Fact]
    public void AnUnrecognisedPartOfADateIsUnsureEvenWithoutAClash()
    {
        var proposal = Assert.Single(Chosen("報告_20260105.txt", "26_報告.txt", ["計畫_20260105.txt"]));
        Assert.Equal(("26_計畫.txt", RenameCertainty.Unsure), (proposal.NewName, proposal.Certainty));
        Assert.Equal("輸入的數字像是日期的一部分，但看不出寫法", proposal.Reason);
    }

    [Theory]
    [InlineData("127", 2, "7", 0)]
    [InlineData("007", 1, "7", 0)]
    [InlineData("71", 0, "7", 0)]
    [InlineData("x007", 1, "7", 3)]
    [InlineData("7", 0, "7", 1)]
    [InlineData("x00y", 1, "0", 2)]
    [InlineData("xy", 1, "0", 0)]
    public void AReusableNumberNeedsBothBoundaries(string text, int at, string piece, int length) =>
        Assert.Equal(length, RenameByExample.MatchingDigits(text, at, piece));

    [Fact]
    public void DifferentFilesCanAskForTheSameNewNameIgnoringCase()
    {
        var proposals = Chosen("甲_乙.txt", "甲乙.txt", ["Ab_c.txt", "a_Bc.txt"], []);
        Assert.Equal(new[] { "Abc.txt", "aBc.txt" }, proposals.Select(p => p.NewName));
        Assert.All(proposals, p => Assert.Equal((RenameCertainty.Unsure, "和另一個檔案的新名稱相同"), (p.Certainty, p.Reason)));
    }

    [Theory]
    [InlineData("20260229", null)]
    [InlineData("20240431", null)]
    [InlineData("20240229", "2024-02-29_週報.txt")]
    [InlineData("20240430", "2024-04-30_週報.txt")]
    public void ADayMustExistInItsMonth(string date, string? expected)
    {
        var proposal = Assert.Single(Chosen("日報_20260105.txt", "2026-01-05_日報.txt", [$"週報_{date}.txt"]));
        Assert.Equal(expected, proposal.NewName);
        Assert.Equal(expected is null ? RenameCertainty.Unsure : RenameCertainty.Certain, proposal.Certainty);
    }

    [Fact]
    public void ACombiningMarkAfterDigitsThatLookLikeADateStaysWithThem()
    {
        var proposal = Assert.Single(Chosen("報告_123.txt", "123_報告.txt", ["計畫_20260105\u0301.txt"]));
        Assert.Equal("20260105\u0301_計畫.txt", proposal.NewName);
    }

    [Fact]
    public void ACombiningMarkStaysWithItsLetter()
    {
        var proposal = Propose("cafe\u0301_1.txt", "1_cafe\u0301.txt", ["the_2.txt"])[0];
        Assert.Equal("2_the.txt", proposal.NewName);
    }

    [Fact]
    public void AnotherNameThatDiffersOnlyInCaseIsAClash()
    {
        var proposal = Propose("a_1.txt", "A_1.txt", ["a_1.txt"], ["a_1.txt", "A_1.txt"])[0];
        Assert.Equal(RenameCertainty.Unsure, proposal.Certainty);
        Assert.Equal(RenameCertainty.Certain, Propose("a_1.txt", "A_1.txt", ["a_1.txt"])[0].Certainty);
    }

    [Theory]
    [InlineData("2026_報告.txt", "2025_計畫.txt")]
    [InlineData("202601_報告.txt", "202503_計畫.txt")]
    public void APartOfADateThatIsLeftOutAndDiffersIsUnsure(string to, string expected)
    {
        var proposals = Propose("報告_20260105.txt", to, ["計畫_20250301.txt", "計畫_20260105.txt"]);
        Assert.Equal((expected, RenameCertainty.Unsure), (proposals[0].NewName, proposals[0].Certainty));
        Assert.Contains("年、月或日", proposals[0].Reason, StringComparison.Ordinal);
        Assert.Equal(RenameCertainty.Certain, proposals[1].Certainty);
    }

    [Fact]
    public void APartOfADateIsAlsoOfferedAsTyped()
    {
        var rules = RenameByExample.Rules("報告_20260105.txt", "2026預算_報告.txt");
        var typed = Assert.Single(rules, r => r.Description.Contains("固定文字「2026預算", StringComparison.Ordinal));
        Assert.Equal("2026預算_計畫.txt", RenameByExample.Propose(typed, [], ["計畫_20250105.txt"], [])[0].NewName);
    }

    [Fact]
    public void AfterTheCutNoFileIsSure()
    {
        var proposals = Propose("20260105_20260301_1_1_2_2_3_3.txt", "2026_1_2_3.txt", ["20260105_20250301_1_1_2_2_3_3.txt"]);
        Assert.Equal(RenameCertainty.Unsure, proposals[0].Certainty);
        Assert.Contains("更多解讀", proposals[0].Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("第0000012課.txt", RenameCertainty.Unsure)]
    [InlineData("第12課.txt", RenameCertainty.Certain)]
    public void PaddingDoesNotDropZerosThatTheExampleKept(string file, RenameCertainty certainty)
    {
        var proposal = Chosen("第7課.txt", "第007課.txt", [file])[0];
        Assert.Equal(("第012課.txt", certainty), (proposal.NewName, proposal.Certainty));
    }

    [Fact]
    public void TypedReadingsAreOfferedAlsoWhenThereAreTooManyOthers()
    {
        var rules = RenameByExample.Rules("1_1_2_2_3_3_4_4_9.txt", "1_2_3_4_9.txt");
        Assert.Equal(8, rules.Count);
        Assert.Contains(rules, r => r.Description.StartsWith("固定文字「1", StringComparison.Ordinal));
    }

    [Fact]
    public void AChangedEndingMakesEverythingUnsure()
    {
        var proposals = Propose("a_備忘.txt", "a_備忘.md", ["a_備忘.txt", "b_清單.log"]);
        Assert.All(proposals, p => Assert.Equal(RenameCertainty.Unsure, p.Certainty));
        Assert.Equal("b_清單.md", proposals[1].NewName);
    }

    [Fact]
    public void SeveralReadingsAreOfferedAndMakeFilesUnsureWhereTheyDiffer()
    {
        var rules = RenameByExample.Rules("照片_1.jpg", "1月照片_1.jpg");
        Assert.True(rules.Count > 1);
        var proposals = RenameByExample.Propose(rules[0], [.. rules.Skip(1)], ["照片_1.jpg", "照片_2.jpg"], []);
        Assert.Equal(("2月照片_2.jpg", RenameCertainty.Unsure), (proposals[1].NewName, proposals[1].Certainty));
        var results = rules.Select(r => RenameByExample.Propose(r, [], ["照片_2.jpg"], [])[0]).ToList();
        Assert.Contains(results, p => p.NewName == "1月照片_2.jpg" && p.Certainty == RenameCertainty.Certain);
        Assert.All(rules, r => Assert.NotEqual("", r.Description));
    }

    [Fact]
    public void ADateWithTwoWritingsIsUnsureOnlyWhereTheyDiffer()
    {
        var proposals = Propose("會_20261112.txt", "會_2026年11月12日.txt", ["會_20261010.txt", "會_20260304.txt"]);
        Assert.Equal(RenameCertainty.Certain, proposals[0].Certainty);
        Assert.Equal(RenameCertainty.Unsure, proposals[1].Certainty);
    }

    [Fact]
    public void ClashesAreUnsureIgnoringCaseButNotTheWriting()
    {
        var same = Chosen("甲_001.txt", "甲.txt", ["甲_001.txt", "甲_002.txt"]);
        Assert.All(same, p => Assert.Equal(RenameCertainty.Unsure, p.Certainty));
        var taken = Chosen("note_1.txt", "Memo_1.txt", ["note_2.txt"], ["note_2.txt", "memo_2.TXT"]);
        Assert.Equal(RenameCertainty.Unsure, taken[0].Certainty);
        // Another writing is another name.
        Assert.Equal(RenameCertainty.Certain, Chosen("帳_1.txt", "账_1.txt", ["帳_2.txt"], ["帳_2.txt", "賬_2.txt"])[0].Certainty);
        // Only the case of its own name is changed.
        Assert.Equal(RenameCertainty.Certain, Chosen("report_1.txt", "Report_1.txt", ["report_2.txt"])[0].Certainty);
    }

    [Fact]
    public void ANameThatStaysIsUnchanged() =>
        Assert.Equal(RenameCertainty.Unchanged, Chosen("合約_01.pdf", "合約_1.pdf", ["合約_5.pdf"])[0].Certainty);

    [Theory]
    [InlineData("a.txt", "b.txt.")]
    [InlineData("a.txt", "..\\b.txt")]
    [InlineData("a.txt", "NUL.txt")]
    [InlineData("a.txt", "b\u202Etxt.exe")]
    public void ATypedNameThatCannotBeUsedGivesNoRule(string from, string to) => Assert.Empty(RenameByExample.Rules(from, to));

    // The runner ends a run that hangs; a tight time of its own would fail on a busy machine.
    [Fact(Timeout = 180_000)]
    public async Task HostileNamesDoNotFailOrLeadElsewhere()
        => await Task.Run(() => HostileNamesDoNotFailOrLeadElsewhereBody(TestContext.Current.CancellationToken),
            TestContext.Current.CancellationToken);

    private static void HostileNamesDoNotFailOrLeadElsewhereBody(CancellationToken stop)
    {
        var many = string.Concat(Enumerable.Repeat("1_", 120));
        var pairs = new (string From, string To)[]
        {
            (new string('1', 250), new string('1', 100)), (new string('長', 250) + ".txt", "長.txt"), ("a" + new string('_', 200), "a"),
            (many, many[..80]), (many, "20260105_" + new string('1', 100)), ("𠮷_20260105.txt", "20260105_𠮷.txt"),
            ("2026年", "2026"), ("2026-13-45", "45-13"), ("a_1.txt", "..\\..\\1"), ("a_1.txt", "1:a"), ("a_1.txt", "con_1"),
        };
        string[] names =
        [
            new string('1', 250), new string('長', 250) + ".txt", "a" + new string('_', 200), "\uD800.txt", "a\u0000b", "..", "", many, "𠮷_20250301.txt",
            "2025年", "a_2.txt",
        ];
        var files = Enumerable.Repeat(names, 200).SelectMany(n => n).ToArray();
        var given = 0;
        foreach (var (from, to) in pairs)
        {
            // Rules takes no token, so it is asked before each pair.
            stop.ThrowIfCancellationRequested();
            var rules = RenameByExample.Rules(from, to);
            Assert.InRange(rules.Count, SafeNames.IsNewName(to) ? 1 : 0, 8);
            if (rules.Count == 0) continue;
            var proposals = RenameByExample.Propose(rules[0], [.. rules.Skip(1)], files, names, stop);
            Assert.Equal(files.Length, proposals.Count);
            foreach (var p in proposals)
            {
                Assert.True(p.NewName is null || SafeNames.IsNewName(p.NewName));
                if (p.NewName is not null) given++;
            }
        }
        Assert.True(given > 0);
    }

    [Fact]
    public void ACancelledProposalStops() => Assert.ThrowsAny<OperationCanceledException>(() =>
        RenameByExample.Propose(RenameByExample.Rules("a_1", "b_1")[0], [], ["a_2"], [], new CancellationToken(true)));
}

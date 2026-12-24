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
        var proposals = Propose(from, to, [from, other]);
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
        var proposals = Propose("會議_1224.docx", "紀錄_1224.docx", ["會議_1201.docx", "合約_1202.docx"]);
        Assert.Equal(RenameCertainty.Certain, proposals[0].Certainty);
        Assert.Equal(("紀錄_1202.docx", RenameCertainty.Unsure), (proposals[1].NewName, proposals[1].Certainty));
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
        var same = Propose("甲_001.txt", "甲.txt", ["甲_001.txt", "甲_002.txt"]);
        Assert.All(same, p => Assert.Equal(RenameCertainty.Unsure, p.Certainty));
        var taken = Propose("note_1.txt", "Memo_1.txt", ["note_2.txt"], ["note_2.txt", "memo_2.TXT"]);
        Assert.Equal(RenameCertainty.Unsure, taken[0].Certainty);
        // Another writing is another name.
        Assert.Equal(RenameCertainty.Certain, Propose("帳_1.txt", "账_1.txt", ["帳_2.txt"], ["帳_2.txt", "賬_2.txt"])[0].Certainty);
        // Only the case of its own name is changed.
        Assert.Equal(RenameCertainty.Certain, Propose("report_1.txt", "Report_1.txt", ["report_2.txt"])[0].Certainty);
    }

    [Fact]
    public void ANameThatStaysIsUnchanged() =>
        Assert.Equal(RenameCertainty.Unchanged, Propose("合約_01.pdf", "合約_1.pdf", ["合約_5.pdf"])[0].Certainty);

    [Theory]
    [InlineData("a.txt", "b.txt.")]
    [InlineData("a.txt", "..\\b.txt")]
    [InlineData("a.txt", "NUL.txt")]
    [InlineData("a.txt", "b\u202Etxt.exe")]
    public void ATypedNameThatCannotBeUsedGivesNoRule(string from, string to) => Assert.Empty(RenameByExample.Rules(from, to));

    [Fact]
    public void HostileNamesDoNotFailOrLeadElsewhere()
    {
        string[] names =
        [
            new string('1', 250), new string('長', 250) + ".txt", "a" + new string('_', 200), "\uD800.txt", "a\u0000b", "..", "", "2026年", "2026-13-45",
            string.Concat(Enumerable.Repeat("1_", 120)), "𠮷_20260105.txt",
        ];
        foreach (var from in names)
            foreach (var to in (string[])["甲1甲1甲1.txt", "20260105_" + new string('1', 100), "x"])
            {
                var rules = RenameByExample.Rules(from, to);
                if (rules.Count == 0) continue;
                Assert.True(rules.Count <= 8);
                foreach (var p in RenameByExample.Propose(rules[0], [.. rules.Skip(1)], names, names))
                    Assert.True(p.NewName is null || SafeNames.IsNewName(p.NewName));
            }
    }

    [Fact]
    public void ACancelledProposalStops() => Assert.ThrowsAny<OperationCanceledException>(() =>
        RenameByExample.Propose(RenameByExample.Rules("a_1", "b_1")[0], [], ["a_2"], [], new CancellationToken(true)));
}

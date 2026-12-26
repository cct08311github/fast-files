using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

// Prepared fields only. These tests must work with no document on disk, installed viewer or reader.
public class DocumentDisplayTests
{
    [Fact]
    public void The_source_remains_unchanged_and_a_box_that_was_already_there_is_not_a_replacement()
    {
        const string raw = "林\r\n水\u202E田\u2069□";
        var row = DocumentDisplay.Passage(raw);
        Assert.Equal(new DocumentField("內文", "林□□水□田□□", false, true), row);
        Assert.Equal("林\r\n水\u202E田\u2069□", raw);
        Assert.False(DocumentDisplay.Passage(row.Value).Boxed);
        Assert.Equal("甲□乙□", DocumentDisplay.Passage("甲\u200D乙\uFE0F").Value);
        Assert.False(DocumentDisplay.Passage("👩‍💻").Boxed);
    }

    [Fact]
    public void Direction_controls_and_separators_cannot_escape_a_field()
    {
        for (var i = 0; i <= char.MaxValue; i++)
        {
            var c = (char)i;
            if (char.IsControl(c) || SafeNames.TurnsText(c) || c is '\u2028' or '\u2029')
                Assert.Equal(new DocumentField("連結目標", "a□b", false, true), DocumentDisplay.Passage("a" + c + "b", linkTarget: true));
        }
        Assert.Throws<ArgumentException>(() => DocumentDisplay.Passage("a\uD880"));
        Assert.Throws<ArgumentException>(() => DocumentDisplay.Part("a\uDC00", false));
    }

    [Fact]
    public void An_unreadable_run_is_distinct_from_text_and_from_a_replacement_character()
    {
        var bytes = DocumentDisplay.Passage("A4", unreadable: true);
        var text = DocumentDisplay.Passage("A4");
        Assert.Equal("A4", bytes.Value);
        Assert.Contains("位元組", bytes.Caption);
        Assert.NotEqual(bytes.Caption, text.Caption);
        Assert.Equal("�", DocumentDisplay.Passage("�").Value);
        Assert.NotEqual(DocumentDisplay.Passage("乾"), DocumentDisplay.Passage("干"));
    }

    [Fact]
    public void Word_revisions_field_codes_notes_and_a_link_target_stay_separate()
    {
        const string target = "file:///grove/seed.txt";
        var inserted = DocumentDisplay.Passage("同文", inserted: true);
        var deleted = DocumentDisplay.Passage("同文", deleted: true, hidden: true);
        Assert.Equal("＋插入", inserted.Caption);
        Assert.Equal("－刪除 隱藏", deleted.Caption);
        Assert.Equal(inserted.Value, deleted.Value);
        Assert.Equal("欄位代碼", DocumentDisplay.Passage("PAGE", fieldCode: true).Caption);
        Assert.Equal("參照", DocumentDisplay.Passage("1", reference: true).Caption);
        Assert.Equal(new DocumentField("連結目標", target, false, false), DocumentDisplay.Passage(target, linkTarget: true));
        Assert.Equal("欄位代碼 連結目標", DocumentDisplay.Passage("<a>", fieldCode: true, linkTarget: true).Caption);
        Assert.Equal(new DocumentField("未讀取的部分", "objects/seed.bin", false, false),
            DocumentDisplay.Part("objects/seed.bin", false));
        Assert.Equal(new DocumentField("已讀取的部分", "doc□.xml", false, true), DocumentDisplay.Part("doc\u202E.xml", true));
    }

    [Fact]
    public void A_table_preserves_empty_cells_and_literal_delimiters()
    {
        var cells = DocumentDisplay.TableCell(1, [DocumentDisplay.Passage("a | b")])
            .Concat(DocumentDisplay.TableCell(2, []))
            .Concat(DocumentDisplay.TableCell(3, [DocumentDisplay.Passage("松\n柏")])).ToArray();
        Assert.Equal(["a | b", "", "松□柏"], cells.Select(c => c.Value));
        Assert.Equal(["表格第 1 欄 內文", "表格第 2 欄", "表格第 3 欄 內文"], cells.Select(c => c.Caption));
        Assert.True(cells[2].Boxed);
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentDisplay.TableCell(0, []).ToArray());
    }

    [Fact]
    public void Same_cell_runs_are_never_joined_or_relabelled_as_plain_text()
    {
        DocumentField[] passages =
        [
            DocumentDisplay.Passage("字"), DocumentDisplay.Passage("字", deleted: true),
            DocumentDisplay.Passage("新", hidden: true, inserted: true),
            DocumentDisplay.Passage("PAGE", fieldCode: true), DocumentDisplay.Passage("目\u202E標", linkTarget: true),
        ];
        var fields = DocumentDisplay.TableCell(9, passages).ToArray();
        Assert.Equal(passages.Length, fields.Length);
        for (var i = 0; i < fields.Length; i++)
            Assert.Equal(passages[i] with { Caption = "表格第 9 欄 " + passages[i].Caption }, fields[i]);
        Assert.Equal("目□標", fields[^1].Value);
        Assert.True(fields[^1].Boxed);
    }

    [Fact]
    public void Notes_and_sections_are_kept_separate_from_their_supplied_values()
    {
        string[] labels = ["標題", "頁首", "頁尾", "註腳", "章節附註", "註解", "文字方塊", "外部關聯", "巨集", "嵌入物件",
            "合併儲存格", "定義的名稱", "文字編碼", "推測的文字編碼", "日期系統"];
        var names = Enum.GetValues<DocumentDetail>();
        Assert.Equal(names.Length, labels.Length);
        for (var i = 0; i < names.Length; i++)
            Assert.Equal(new DocumentField(labels[i], "巨集□頁首", false, true), DocumentDisplay.Detail(names[i], "巨集\r頁首"));
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentDisplay.Detail((DocumentDetail)999, "x"));
    }

    [Theory]
    [InlineData(1, "A")]
    [InlineData(26, "Z")]
    [InlineData(27, "AA")]
    [InlineData(52, "AZ")]
    [InlineData(703, "AAA")]
    [InlineData(16384, "XFD")]
    public void A_sparse_cell_keeps_its_actual_address_and_all_four_distinct_values(int column, string letters)
    {
        var fields = DocumentDisplay.Cell(1_048_576, column, "1.5", "A3", "150%", "0%", true, true).ToArray();
        Assert.Equal(["A3", "1.5", "150%", "0%"], fields.Select(f => f.Value));
        var where = letters + "1048576 隱藏列 隱藏欄 ";
        Assert.Equal(["公式", "儲存值", "顯示值", "格式"], fields.Select(f => f.Caption[where.Length..]));
        Assert.All(fields, f => Assert.StartsWith(where, f.Caption));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1_048_577, 1)]
    [InlineData(1, 16385)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void A_cell_outside_the_sheet_has_no_display_position(int row, int column) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentDisplay.Cell(row, column, "", "", "", "").ToArray());

    [Fact]
    public void Formulas_are_never_evaluated_and_a_missing_stored_value_stays_empty()
    {
        var fields = DocumentDisplay.Cell(8, 1, "", "1+1", "", "", sharedFormula: true).ToArray();
        Assert.Equal(["A8 共用公式", "A8 儲存值"], fields.Select(f => f.Caption));
        Assert.Equal(["1+1", ""], fields.Select(f => f.Value));
        var empty = Assert.Single(DocumentDisplay.Cell(1, 1, "", "", "", ""));
        Assert.Equal(new DocumentField("A1 儲存值", "", false, false), empty);
        Assert.Contains("共用公式", DocumentDisplay.Cell(2, 3, "5", "", "", "", sharedFormula: true).First().Caption);
    }

    [Fact]
    public void Sheet_visibility_and_slide_notes_are_labels_outside_untrusted_names()
    {
        Assert.Equal("工作表", DocumentDisplay.Sheet("甲", false, false).Caption);
        Assert.Equal("隱藏的工作表", DocumentDisplay.Sheet("甲", true, false).Caption);
        Assert.Equal("深度隱藏的工作表", DocumentDisplay.Sheet("甲", false, true).Caption);
        Assert.Equal("深度隱藏的工作表", DocumentDisplay.Sheet("甲", true, true).Caption);
        Assert.Equal(new DocumentField("投影片", "隱藏的投影片", false, false),
            DocumentDisplay.Slide("隱藏的投影片", false, false));
        Assert.Equal(new DocumentField("隱藏的投影片備忘稿", "林□木", false, true),
            DocumentDisplay.Slide("林\u2029木", true, true));
        Assert.Equal("投影片備忘稿", DocumentDisplay.Slide("乙", true, false).Caption);
    }

    [Theory]
    [InlineData("𠮷")]
    [InlineData("e\u0301")]
    [InlineData("👩🏽‍💻")]
    [InlineData("🇹🇼")]
    [InlineData("1️⃣")]
    public void A_long_line_is_cut_only_before_a_complete_text_element(string element)
    {
        var prefix = new string('y', DocumentDisplay.LineLimit - 2);
        var field = DocumentDisplay.Passage(prefix + element + "end");
        Assert.Equal(prefix + "…", field.Value);
        Assert.True(field.Clipped);
        Assert.False(field.Boxed);
        Assert.True(SafeNames.IsWellFormedUtf16(field.Value));
    }

    [Fact]
    public void The_limit_applies_to_each_visible_field_even_for_one_very_large_element()
    {
        var fits = new string('a', DocumentDisplay.LineLimit);
        Assert.Equal(new DocumentField("內文", fits, false, false), DocumentDisplay.Passage(fits));
        var longText = new string('x', 1_000_000);
        foreach (var field in DocumentDisplay.Cell(1, 1, longText, longText, longText, longText))
        {
            Assert.True(field.Clipped);
            Assert.Equal(DocumentDisplay.LineLimit, field.Value.Length);
            Assert.EndsWith("…", field.Value);
        }
        var one = DocumentDisplay.Passage("x" + new string('\u0301', 999_999));
        Assert.True(one.Clipped);
        Assert.Equal("…", one.Value);
    }

    [Theory]
    [InlineData(null, false, "無法預覽")]
    [InlineData(false, true, "無法預覽")]
    [InlineData(true, true, "無法預覽")]
    [InlineData(false, false, "不完整")]
    [InlineData(true, false, "版面可能不同")]
    public void The_notice_never_claims_that_two_documents_are_equal(bool? complete, bool refused, string expected)
    {
        var notice = DocumentDisplay.Notice(complete, refused, clipped: true, boxed: true);
        Assert.Contains(expected, notice);
        Assert.DoesNotContain("相同", notice);
        if (!refused && complete is not null)
        {
            Assert.Contains("…", notice);
            Assert.Contains("□", notice);
        }
    }
}

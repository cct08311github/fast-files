using System.Globalization;

namespace FastFiles.Core;

/// <summary>
/// Presentation of already supplied text, one visible field at a time. No file, reader, wire format or comparison.
/// A caption belongs to the window. The value beside it can never supply the caption or an action.
/// </summary>
internal readonly record struct DocumentField(string Caption, string Value, bool Clipped, bool Boxed);

// Labels that the view can show. These are not wire tags.
internal enum DocumentDetail
{
    Heading, Header, Footer, Footnotes, Endnotes, Comments, TextBox,
    Outside, Macros, Embedded, Joined, DefinedName, Encoding, GuessedEncoding, Calendar,
}

internal static class DocumentDisplay
{
    internal const int LineLimit = 10_000;

    private static DocumentField Field(string caption, string text)
    {
        if (!SafeNames.IsWellFormedUtf16(text)) throw new ArgumentException("Invalid text.", nameof(text));
        var cut = text.Length > LineLimit;
        var prefix = cut ? text[..SafeNames.TextBoundary(text, LineLimit - 1)] : text;
        var shown = SafeNames.Shown(prefix);
        return new(caption, cut ? shown + "…" : shown, cut, shown != prefix);
    }

    public static DocumentField Passage(string text, bool inserted = false, bool deleted = false, bool hidden = false,
        bool fieldCode = false, bool linkTarget = false, bool unreadable = false, bool reference = false)
    {
        var caption = "";
        if (inserted) caption += "＋插入 ";
        if (deleted) caption += "－刪除 ";
        if (hidden) caption += "隱藏 ";
        if (fieldCode) caption += "欄位代碼 ";
        if (linkTarget) caption += "連結目標 ";
        if (unreadable) caption += "無法解碼的位元組 ";
        if (reference) caption += "參照 ";
        return Field(caption.Length == 0 ? "內文" : caption.TrimEnd(), text);
    }

    public static DocumentField Sheet(string name, bool hidden, bool veryHidden) =>
        Field(veryHidden ? "深度隱藏的工作表" : hidden ? "隱藏的工作表" : "工作表", name);

    public static DocumentField Slide(string name, bool notes, bool hidden) =>
        Field((hidden ? "隱藏的" : "") + (notes ? "投影片備忘稿" : "投影片"), name);

    public static DocumentField Part(string name, bool read) => Field(read ? "已讀取的部分" : "未讀取的部分", name);

    public static DocumentField Detail(DocumentDetail kind, string text) => Field(kind switch
    {
        DocumentDetail.Heading => "標題",
        DocumentDetail.Header => "頁首",
        DocumentDetail.Footer => "頁尾",
        DocumentDetail.Footnotes => "註腳",
        DocumentDetail.Endnotes => "章節附註",
        DocumentDetail.Comments => "註解",
        DocumentDetail.TextBox => "文字方塊",
        DocumentDetail.Outside => "外部關聯",
        DocumentDetail.Macros => "巨集",
        DocumentDetail.Embedded => "嵌入物件",
        DocumentDetail.Joined => "合併儲存格",
        DocumentDetail.DefinedName => "定義的名稱",
        DocumentDetail.Encoding => "文字編碼",
        DocumentDetail.GuessedEncoding => "推測的文字編碼",
        DocumentDetail.Calendar => "日期系統",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    }, text);

    /// <summary>Each run keeps its own marks, even in one table cell. An empty cell still takes a column.</summary>
    public static IEnumerable<DocumentField> TableCell(int column, IEnumerable<DocumentField> passages)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(column, 1);
        var caption = $"表格第 {column} 欄";
        var any = false;
        foreach (var passage in passages)
        {
            any = true;
            yield return passage with { Caption = caption + " " + passage.Caption };
        }
        if (!any) yield return Field(caption, "");
    }

    /// <summary>Generate only the supplied cell. Do not fill a sparse row or evaluate its formula.</summary>
    public static IEnumerable<DocumentField> Cell(int row, int column, string stored, string formula, string shown,
        string format, bool hiddenRow = false, bool hiddenColumn = false, bool sharedFormula = false)
    {
        if (row is < 1 or > 1_048_576) throw new ArgumentOutOfRangeException(nameof(row));
        if (column is < 1 or > 16_384) throw new ArgumentOutOfRangeException(nameof(column));
        var address = "";
        for (var n = column; n > 0; n = (n - 1) / 26) address = (char)('A' + (n - 1) % 26) + address;
        address += row.ToString(CultureInfo.InvariantCulture);
        if (hiddenRow) address += " 隱藏列";
        if (hiddenColumn) address += " 隱藏欄";
        if (formula.Length > 0 || sharedFormula)
            yield return Field(address + (sharedFormula ? " 共用公式" : " 公式"), formula);
        yield return Field(address + " 儲存值", stored);
        if (shown.Length > 0) yield return Field(address + " 顯示值", shown);
        if (format.Length > 0) yield return Field(address + " 格式", format);
    }

    /// <summary>Null means that the answer was missing, truncated or invalid, or the process did not exit normally.</summary>
    public static string Notice(bool? complete, bool refused, bool clipped, bool boxed)
    {
        if (refused || complete is null) return "無法預覽文件。";
        var text = complete.Value ? "顯示文件內容，版面可能不同。" : "文件內容不完整，只顯示已讀取的部分。";
        if (clipped) text += "過長的欄位以 … 標示截斷處。";
        if (boxed) text += "控制或隱藏字元以 □ 顯示。";
        return text;
    }
}

using System.Globalization;
using System.Text;

namespace FastFiles.Core;

/// <summary>Plain text columns. No file content is treated as markup, a link or a Unicode sequence.</summary>
public sealed record ByteView(string Positions, string Hex, string Ascii, string Range, long Last)
{
    public static ByteView Format(PreviewPage page, int width)
    {
        if (width is not (8 or 16)) throw new ArgumentOutOfRangeException(nameof(width));
        if (page.Problem is not null || page.Stamp is not { } stamp || page.Bytes.Length != PreviewFile.Count(stamp.Size, page.Offset))
            throw new ArgumentException("Expected a complete page.", nameof(page));
        var start = page.Offset;
        var bytes = page.Bytes.Span;
        if (bytes.IsEmpty) return new("", "", "", "空白檔案，0 位元組", 0);
        var positions = new StringBuilder();
        var hex = new StringBuilder();
        var ascii = new StringBuilder();
        for (var i = 0; i < bytes.Length; i++)
        {
            if (i % width == 0)
            {
                if (i != 0)
                {
                    positions.Append('\n');
                    hex.Append('\n');
                    ascii.Append('\n');
                }
                positions.Append((start + i).ToString("X8", CultureInfo.InvariantCulture));
            }
            else hex.Append(i % 8 == 0 ? "  " : " ");
            var b = bytes[i];
            hex.Append(b.ToString("X2", CultureInfo.InvariantCulture));
            ascii.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
        }
        var last = (stamp.Size - 1) / PreviewFile.PageSize;
        var range = string.Create(CultureInfo.InvariantCulture,
            $"第 {start / PreviewFile.PageSize + 1:N0} / {last + 1:N0} 頁　{start + 1:N0}–{start + bytes.Length:N0} / {stamp.Size:N0} 位元組");
        return new(positions.ToString(), hex.ToString(), ascii.ToString(), range, last * PreviewFile.PageSize);
    }
}

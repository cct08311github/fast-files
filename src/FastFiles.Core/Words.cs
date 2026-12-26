using System.Globalization;
using System.Text;

namespace FastFiles.Core;

/// <summary>Short words for what the list shows.</summary>
public static class Words
{
    /// <summary>
    /// A date as day and time apart, so that a day which repeats the row above can be written quietly: "今天 10:49",
    /// "昨天 16:02", "12/22 09:00", "2025/12/30 09:00". Times are local.
    /// </summary>
    public static (string Day, string Time) Date(DateTime time, DateTime now)
    {
        var day = time.Date == now.Date ? "今天" : time.Date == now.Date.AddDays(-1) ? "昨天"
            : time.ToString(time.Year == now.Year ? "MM/dd" : "yyyy/MM/dd", CultureInfo.InvariantCulture);
        return (day, time.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// True when the Chinese font lacks a character of the name, so that the whole name is drawn in the other font:
    /// two fonts inside one name look like an error and hide real differences.
    /// </summary>
    public static bool NeedsWholeFont(string name, Func<int, bool> chineseHas)
    {
        foreach (var rune in name.EnumerateRunes())
            // Below this are Latin letters and signs, which come from the font for Latin anyway.
            if (rune.Value >= 0x2E80 && !chineseHas(rune.Value)) return true;
        return false;
    }
}

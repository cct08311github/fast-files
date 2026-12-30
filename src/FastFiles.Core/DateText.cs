using System.Globalization;

namespace FastFiles.Core;

/// <summary>The writings of a full date that names are read by, for version stacks and for renaming alike.</summary>
internal static class DateText
{
    /// <summary>The longest writing, "2026年12月31日".</summary>
    public const int Longest = 11;

    /// <summary>
    /// The date that starts at the given place, and its length: "20261224", "2026-12-24" (also "." and "_"),
    /// "2026年12月4日", and the same with the year of the Republic. Null when none starts there.
    /// </summary>
    public static (DateOnly Date, int Length)? At(ReadOnlySpan<char> name, int at)
    {
        var first = Run(name, at);
        if (first is 7 or 8)
            return Day(Number(name, at, first - 4), Number(name, at + first - 4, 2), Number(name, at + first - 2, 2), first == 7) is { } whole
                ? (whole, first) : null;
        if (first is not (3 or 4) || at + first >= name.Length) return null;
        var gap = name[at + first];
        if (gap is not ('-' or '.' or '_' or '年')) return null;
        var next = at + first + 1;
        var month = Run(name, next);
        if (month is < 1 or > 2 || next + month >= name.Length || name[next + month] != (gap == '年' ? '月' : gap)) return null;
        var third = next + month + 1;
        var day = Run(name, third);
        if (day is < 1 or > 2 || gap != '年' && (month != 2 || day != 2)) return null;
        var end = third + day;
        if (gap == '年')
        {
            if (end >= name.Length || name[end] != '日') return null;
            end++;
        }
        return Day(Number(name, at, first), Number(name, next, month), Number(name, third, day), first == 3) is { } date ? (date, end - at) : null;
    }

    private static int Run(ReadOnlySpan<char> name, int at)
    {
        var end = at;
        while (end < name.Length && char.IsAsciiDigit(name[end])) end++;
        return end - at;
    }

    private static int Number(ReadOnlySpan<char> name, int at, int length) => int.Parse(name.Slice(at, length), CultureInfo.InvariantCulture);

    private static DateOnly? Day(int year, int month, int day, bool republic)
    {
        if (republic) year = year is >= 100 and <= 199 ? year + 1911 : 0;
        return year is >= 1990 and <= 2099 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month)
            ? new DateOnly(year, month, day) : null;
    }
}

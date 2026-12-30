using System.Globalization;

namespace FastFiles.Core.Operations;

internal static class SpareNames
{
    /// <summary>
    /// The name with a number before its ending, cut from the end of the rest to fit. Null when it cannot fit or
    /// nothing of the name would be left.
    /// </summary>
    internal static string? Numbered(string name, string ending, int number)
    {
        var stem = name.Length - ending.Length;
        var suffix = "(" + number.ToString(CultureInfo.InvariantCulture) + ")";
        if (stem != 0) suffix = " " + suffix;
        var room = 255 - ending.Length - suffix.Length;
        if (room < 0) return null;
        var cut = SafeNames.TextBoundary(name, Math.Min(stem, room));
        return cut == 0 && stem != 0 ? null : name[..cut] + suffix + ending;
    }
}

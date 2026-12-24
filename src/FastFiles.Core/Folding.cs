using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace FastFiles.Core;

/// <summary>
/// The one way in which this program FINDS names: Traditional and Simplified Chinese, full and half width, and upper
/// and lower case are the same. It is for filtering, searching, selecting and the commands, and nothing else.
/// It must never decide that two names are the same file, that a name is taken, or that a name is safe: many different
/// files fold to the same text ("頭髮.txt" and "頭發.txt").
/// </summary>
/// <remarks>
/// One UTF-16 unit always becomes one unit, so a place found in folded text is the same place in the name. That leaves
/// out: characters outside the Basic Multilingual Plane (also their upper and lower case); what needs two characters,
/// such as a half width kana with its voiced mark ("ｶﾞ" is not "ガ"), "½" or "ﬁ"; accents written as separate marks;
/// and words that differ between Taiwan and the mainland ("軟體" and "软件"), because only characters are compared.
/// All characters that one Simplified character stands for are one ("乾", "幹" and "干"), so more is found than the
/// text means. The data are shared with FastEdit: shared/folding.txt.
/// </remarks>
public static class FindFolding
{
    private static readonly char[] Map = Build();

    public static char Of(char c) => Map[c];

    public static string Fold(string text) => string.Create(text.Length, text, static (target, source) => Fold(source, target));

    /// <summary>Writes the folded form of each character to the same place of the target, which must not be shorter.</summary>
    public static void Fold(ReadOnlySpan<char> source, Span<char> target)
    {
        target = target[..source.Length];
        // A character can never be outside a table of all characters.
        ref var map = ref MemoryMarshal.GetArrayDataReference(Map);
        for (var i = 0; i < target.Length; i++) target[i] = Unsafe.Add(ref map, source[i]);
    }

    internal static char[] Build()
    {
        var map = new char[char.MaxValue + 1];
        for (var i = 0; i < map.Length; i++) map[i] = (char)i;
        var pairs = FindFoldingTable.Pairs;
        for (var i = 0; i < pairs.Length; i += 2) map[pairs[i]] = pairs[i + 1];
        return map;
    }
}

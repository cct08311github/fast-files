namespace FastFiles.Core;

/// <summary>Finds names that contain every word of a text, in any order. Upper and lower case are the same.</summary>
public sealed class NameFilter
{
    private readonly string[] _words;

    public NameFilter(string text) => _words = text.Split((char[])[' ', '\u3000'], StringSplitOptions.RemoveEmptyEntries);

    public bool IsEmpty => _words.Length == 0;

    internal bool IsOneWord => _words.Length == 1;

    internal string? LongestWord => _words.Length == 0 ? null : _words.MaxBy(w => w.Length);

    public bool Matches(ReadOnlySpan<char> name)
    {
        foreach (var word in _words)
            if (!name.Contains(word, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>The places of all matching lines, in the order of the listing. Null when nothing is filtered.</summary>
    public int[]? Apply(Listing listing)
    {
        if (IsEmpty) return null;
        return Collect(listing.Count, 8192, (from, to, found) =>
        {
            var entries = listing.Entries;
            for (var i = from; i < to; i++) if (Matches(entries[i].Name)) found.Add(i);
        });
    }

    /// <summary>Splits a range over the processors and puts what they find together in order.</summary>
    internal static int[] Collect(int count, int smallest, Action<int, int, List<int>> search)
    {
        var parts = Math.Clamp(count / smallest, 1, Environment.ProcessorCount);
        var found = new List<int>[parts];
        if (parts == 1) search(0, count, found[0] = []);
        else Parallel.For(0, parts, p => search((int)((long)count * p / parts), (int)((long)count * (p + 1) / parts), found[p] = []));
        var all = new int[found.Sum(f => f.Count)];
        var at = 0;
        foreach (var part in found)
        {
            part.CopyTo(all, at);
            at += part.Count;
        }
        return all;
    }
}

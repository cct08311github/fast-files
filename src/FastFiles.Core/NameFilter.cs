using System.Buffers;
using System.Runtime.CompilerServices;

namespace FastFiles.Core;

/// <summary>
/// Finds names that contain every word of a text, in any order. Words and names are compared as
/// <see cref="FindFolding"/> folds them, so this finds files and says nothing about whether two names are the same.
/// </summary>
public sealed class NameFilter
{
    private readonly string[] _words;

    public NameFilter(string text) =>
        _words = FindFolding.Fold(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public bool IsEmpty => _words.Length == 0;

    internal bool IsOneWord => _words.Length == 1;

    internal string? LongestWord => _words.Length == 0 ? null : _words.MaxBy(w => w.Length);

    // Each name is folded on the stack, which need not be cleared first.
    [SkipLocalsInit]
    public bool Matches(ReadOnlySpan<char> name)
    {
        char[]? rented = null;
        var folded = name.Length <= 256 ? stackalloc char[256] : (rented = ArrayPool<char>.Shared.Rent(name.Length));
        FindFolding.Fold(name, folded);
        var matches = MatchesFolded(folded[..name.Length]);
        if (rented is not null) ArrayPool<char>.Shared.Return(rented);
        return matches;
    }

    internal bool MatchesFolded(ReadOnlySpan<char> name)
    {
        foreach (var word in _words)
            if (!name.Contains(word, StringComparison.Ordinal)) return false;
        return true;
    }

    /// <summary>The places of all matching lines, in the order of the listing. Null when nothing is filtered.</summary>
    public int[]? Apply(Listing listing, Func<FileEntry, bool>? also = null)
    {
        if (IsEmpty && also is null) return null;
        return Collect(listing.Count, 8192, (from, to, found) =>
        {
            var entries = listing.Entries;
            for (var i = from; i < to; i++) if (Matches(entries[i].Name) && (also is null || also(entries[i]))) found.Add(i);
        });
    }

    /// <summary>Splits a range over the processors and puts what they find together in order.</summary>
    internal static int[] Collect(int count, int smallest, Action<int, int, List<int>> search, CancellationToken stop = default)
    {
        // More parts than processors, so that the slowest processor does not decide when the search ends.
        var parts = Math.Clamp(count / smallest, 1, Environment.ProcessorCount * 8);
        var found = new List<int>[parts];
        if (parts == 1) search(0, count, found[0] = []);
        else Parallel.For(0, parts, new ParallelOptions { CancellationToken = stop },
            p => search((int)((long)count * p / parts), (int)((long)count * (p + 1) / parts), found[p] = []));
        stop.ThrowIfCancellationRequested();
        var all = new int[found.Sum(f => f.Count)];
        var at = 0;
        foreach (var part in found)
        {
            stop.ThrowIfCancellationRequested();
            part.CopyTo(all, at);
            at += part.Count;
        }
        return all;
    }
}

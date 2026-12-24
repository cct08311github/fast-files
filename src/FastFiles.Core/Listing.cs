namespace FastFiles.Core;

/// <summary>
/// The content of one folder in a sort order. It never changes, so the window can draw it while the next one is made.
/// </summary>
public sealed class Listing
{
    public static readonly Listing Empty = new([], [], new SortOrder(SortColumn.Name, false), true, null);

    private readonly FileEntry[] _entries;
    // Made once per folder and kept when the order changes.
    private readonly byte[]?[] _keys;

    private Listing(FileEntry[] entries, byte[]?[] keys, SortOrder order, bool complete, string? problem)
    {
        (_entries, _keys, Order, Complete, Problem) = (entries, keys, order, complete, problem);
    }

    public SortOrder Order { get; }

    /// <summary>False while the folder is still being read, and for content from an earlier visit.</summary>
    public bool Complete { get; }

    /// <summary>Why the folder could not be read to its end.</summary>
    public string? Problem { get; }

    public int Count => _entries.Length;

    public ref readonly FileEntry this[int index] => ref _entries[index];

    public ReadOnlySpan<FileEntry> Entries => _entries;

    public static Listing Create(ReadOnlySpan<FileEntry> entries, SortOrder order, bool complete, string? problem = null) =>
        Sorted(entries.ToArray(), new byte[entries.Length][], order, complete, problem);

    public Listing SortBy(SortOrder order) => Sorted([.. _entries], [.. _keys], order, Complete, Problem);

    /// <summary>The same content, marked as possibly out of date.</summary>
    public Listing AsEarlier() => new(_entries, _keys, Order, false, null);

    private static Listing Sorted(FileEntry[] entries, byte[]?[] keys, SortOrder order, bool complete, string? problem)
    {
        if (entries.Length > 2000)
            Parallel.For(0, entries.Length, i => keys[i] ??= NameOrder.KeyOf(entries[i].Name));
        else
            for (var i = 0; i < entries.Length; i++) keys[i] ??= NameOrder.KeyOf(entries[i].Name);

        var places = new int[entries.Length];
        for (var i = 0; i < places.Length; i++) places[i] = i;
        var sign = order.Descending ? -1 : 1;
        Comparison<int> byColumn = order.Column switch
        {
            SortColumn.Size => (a, b) => entries[a].Size.CompareTo(entries[b].Size),
            SortColumn.Modified => (a, b) => entries[a].Modified.CompareTo(entries[b].Modified),
            SortColumn.Extension => (a, b) => entries[a].Extension.CompareTo(entries[b].Extension, StringComparison.OrdinalIgnoreCase),
            _ => (_, _) => 0,
        };
        Array.Sort(places, (a, b) =>
        {
            // Folders come first in either direction.
            if (entries[a].IsFolder != entries[b].IsFolder) return entries[a].IsFolder ? -1 : 1;
            var result = byColumn(a, b) * sign;
            if (result != 0) return result;
            result = NameOrder.Compare(keys[a]!, keys[b]!);
            if (result == 0) result = string.CompareOrdinal(entries[a].Name, entries[b].Name);
            // Equal sizes and times stay in the order of names, also when the largest comes first.
            return order.Column == SortColumn.Name ? result * sign : result;
        });
        return new Listing(Array.ConvertAll(places, i => entries[i]), Array.ConvertAll(places, i => keys[i]), order, complete, problem);
    }
}

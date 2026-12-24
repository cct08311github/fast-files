namespace FastFiles.Core;

/// <summary>
/// The content of one folder in a sort order. It never changes, so the window can draw it while the next one is made.
/// </summary>
public sealed class Listing
{
    public static readonly Listing Empty = new([], [], new SortOrder(SortColumn.Name, false), true, null, null);

    private readonly FileEntry[] _entries;
    // Made once per folder and kept when the order changes.
    private readonly byte[]?[] _keys;

    private Listing(FileEntry[] entries, byte[]?[] keys, SortOrder order, bool complete, string? problem, string? folder)
    {
        (_entries, _keys, Order, Complete, Problem, Folder) = (entries, keys, order, complete, problem, folder);
    }

    /// <summary>The folder that this content was read from. Null for content that is not from a folder.</summary>
    public string? Folder { get; }

    public SortOrder Order { get; }

    /// <summary>False while the folder is still being read, and for content from an earlier visit.</summary>
    public bool Complete { get; }

    /// <summary>Why the folder could not be read to its end.</summary>
    public string? Problem { get; }

    public int Count => _entries.Length;

    public ref readonly FileEntry this[int index] => ref _entries[index];

    public ReadOnlySpan<FileEntry> Entries => _entries;

    /// <summary>Content that is from no folder. It is never complete, so nothing in it can be chosen for a change.</summary>
    public static Listing Create(ReadOnlySpan<FileEntry> entries, SortOrder order) => Create(entries, order, false);

    // Internal, so that only the reader of folders can say that content is complete and where it is from.
    internal static Listing Create(ReadOnlySpan<FileEntry> entries, SortOrder order, bool complete, string? problem = null,
        string? folder = null) => Sorted(entries.ToArray(), new byte[entries.Length][], order, complete, problem, folder);

    public Listing SortBy(SortOrder order) => Sorted([.. _entries], [.. _keys], order, Complete, Problem, Folder);

    /// <summary>The same content, marked as possibly out of date.</summary>
    public Listing AsEarlier() => new(_entries, _keys, Order, false, null, Folder);

    private static Listing Sorted(FileEntry[] entries, byte[]?[] keys, SortOrder order, bool complete, string? problem,
        string? folder)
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
        // As the disk gave them, only with folders first.
        if (order.Column == SortColumn.Unsorted)
            places = [.. places.Where(i => entries[i].IsFolder), .. places.Where(i => !entries[i].IsFolder)];
        else Array.Sort(places, (a, b) =>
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
        return new Listing(Array.ConvertAll(places, i => entries[i]), Array.ConvertAll(places, i => keys[i]), order, complete, problem, folder);
    }
}

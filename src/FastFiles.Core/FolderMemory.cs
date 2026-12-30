namespace FastFiles.Core;

/// <summary>
/// Keeps folders that were shown lately, so that going back shows something at once. Only in memory: names of files
/// are never written to the disk.
/// </summary>
public sealed class FolderMemory(int maxEntries = 1_000_000)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Folder, Listing Listing)>> _places = new(StringComparer.Ordinal);
    // A sample carries no path. Its caller's label is case-insensitive, unlike a real folder.
    private readonly Dictionary<string, LinkedListNode<(string Folder, Listing Listing)>> _samples = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Folder, Listing Listing)> _latest = new();
    private long _entries;

    public Listing? Find(string folder)
    {
        lock (_gate)
        {
            if (!_places.TryGetValue(folder, out var node) && !_samples.TryGetValue(folder, out node)) return null;
            _latest.Remove(node);
            _latest.AddFirst(node);
            return node.Value.Listing.AsEarlier();
        }
    }

    public void Keep(string folder, Listing listing)
    {
        if (!listing.Complete || listing.Folder is { } origin && origin != folder) return;
        lock (_gate)
        {
            Remove(folder);
            if (Cost(listing) > maxEntries) return;
            var cache = listing.Folder is null ? _samples : _places;
            cache[folder] = _latest.AddFirst((folder, listing));
            _entries += Cost(listing);
            while (_entries > maxEntries)
            {
                var oldest = _latest.Last!;
                var owner = oldest.Value.Listing.Folder is null ? _samples : _places;
                owner.Remove(oldest.Value.Folder);
                Unlink(oldest);
            }
        }
    }

    public void Forget(string folder)
    {
        lock (_gate) Remove(folder);
    }

    private void Remove(string folder)
    {
        // A real path and a differently cased sample label can both match the next spelling.
        if (_places.Remove(folder, out var place)) Unlink(place);
        if (_samples.Remove(folder, out var sample)) Unlink(sample);
    }

    private void Unlink(LinkedListNode<(string Folder, Listing Listing)> node)
    {
        _latest.Remove(node);
        _entries -= Cost(node.Value.Listing);
    }

    // An empty folder takes room too, so that their number is limited.
    private static int Cost(Listing listing) => Math.Max(1, listing.Count);
}

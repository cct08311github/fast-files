namespace FastFiles.Core;

/// <summary>
/// Keeps folders that were shown lately, so that going back shows something at once. Only in memory: names of files
/// are never written to the disk.
/// </summary>
public sealed class FolderMemory(int maxEntries = 1_000_000)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Folder, Listing Listing)>> _places = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Folder, Listing Listing)> _latest = new();
    private long _entries;

    public Listing? Find(string folder)
    {
        lock (_gate)
        {
            if (!_places.TryGetValue(folder, out var node)) return null;
            _latest.Remove(node);
            _latest.AddFirst(node);
            return node.Value.Listing.AsEarlier();
        }
    }

    public void Keep(string folder, Listing listing)
    {
        if (!listing.Complete) return;
        lock (_gate)
        {
            Remove(folder);
            if (listing.Count > maxEntries) return;
            _places[folder] = _latest.AddFirst((folder, listing));
            _entries += listing.Count;
            while (_entries > maxEntries) Remove(_latest.Last!.Value.Folder);
        }
    }

    public void Forget(string folder)
    {
        lock (_gate) Remove(folder);
    }

    private void Remove(string folder)
    {
        if (!_places.Remove(folder, out var node)) return;
        _latest.Remove(node);
        _entries -= node.Value.Listing.Count;
    }
}

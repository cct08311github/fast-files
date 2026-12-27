namespace FastFiles.Core;

/// <summary>Reads one folder and those below it, one at a time, for whatever searches them.</summary>
internal static class FolderWalk
{
    /// <summary>
    /// Look sees each folder that was read whole, with the names that must not be opened. Visited comes after every
    /// folder, readable or not. When Full is true nothing more is wanted.
    /// </summary>
    internal sealed record Visitor(Action<string, Listing, HashSet<string>> Look, Action Unreadable, Action NotEntered,
        Action Visited, Func<bool> Full);

    private sealed class Level(string folder, List<string> children)
    {
        public readonly string Folder = folder;
        public readonly List<string> Children = children;
        public int Next;
    }

    /// <summary>The folder and depth limits that were reached are added to reached.</summary>
    internal static void Run(string root, Func<string, SortOrder, CancellationToken, Listing> read, SortOrder order,
        bool subfolders, int folders, int depth, Visitor visitor, ref FileFinder.Limits reached, CancellationToken stop)
    {
        // Not by recursion. A level holds only the names of the folders that are still to be read.
        var levels = new Stack<Level>();
        var visits = 0;
        Visit(root);
        while (!visitor.Full() && levels.TryPeek(out var level))
        {
            stop.ThrowIfCancellationRequested();
            if (level.Next == level.Children.Count) { levels.Pop(); continue; }
            var name = level.Children[level.Next++];
            // The root is at depth 0, so the number of open levels is the depth of this folder.
            if (levels.Count > depth) { reached |= FileFinder.Limits.Depth; continue; }
            if (visits == folders) { reached |= FileFinder.Limits.Folders; break; }
            Visit(Path.Join(level.Folder, name));
        }

        void Visit(string folder)
        {
            stop.ThrowIfCancellationRequested();
            visits++;
            Listing listing;
            try { listing = read(folder, order, stop); }
            catch (Exception error) when (FileComparison.Unreadable(error)) { listing = Listing.Empty.AsEarlier(); }
            stop.ThrowIfCancellationRequested();
            // Part of a folder cannot show which names are ambiguous, so nothing in it is used.
            if (listing is not { Complete: true, Problem: null }
                || FileComparison.Ambiguous(listing, stop) is not { } avoid) visitor.Unreadable();
            else
            {
                visitor.Look(folder, listing, avoid);
                if (subfolders && !visitor.Full()) Enter(folder, listing, avoid);
            }
            visitor.Visited();
        }

        void Enter(string folder, Listing listing, HashSet<string> avoid)
        {
            var children = new List<string>();
            foreach (ref readonly var entry in listing.Entries)
            {
                stop.ThrowIfCancellationRequested();
                if (!entry.IsFolder) continue;
                // No links, mount points or cloud folders: they can lead in circles or to other disks.
                if (PreviewFile.Ordinary(entry.Attributes) && SafeNames.IsReachable(entry.Name) && !avoid.Contains(entry.Name))
                    children.Add(entry.Name);
                else visitor.NotEntered();
            }
            if (children.Count > 0) levels.Push(new(folder, children));
        }
    }
}

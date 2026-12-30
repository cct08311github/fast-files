using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;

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

    private sealed class Level(string folder, List<string> children, SafeFileHandle? handle)
    {
        public readonly string Folder = folder;
        public readonly List<string> Children = children;
        public readonly SafeFileHandle? Handle = handle;
        public int Next;
    }

    /// <summary>Record limits reached. Return false if the thread's directory read mode could not be restored.</summary>
    internal static bool Run(string root, Func<string, SortOrder, CancellationToken, Listing>? read, SortOrder order,
        bool subfolders, int folders, int depth, Visitor visitor, ref FileFinder.Limits reached, CancellationToken stop,
        Func<sbyte, sbyte>? mode, bool localOnly)
    {
        // One handle per ancestor, one page for the whole walk. Only the root may be opened by its path.
        if (read is null && OperatingSystem.IsWindows()) mode = Native.RtlSetThreadPlaceholderCompatibilityMode;
        long[]? page = null;
        var levels = new Stack<Level>();
        var visits = 0;
        var restored = true;
        try
        {
            Visit(root, null);
            while (restored && !visitor.Full() && levels.TryPeek(out var level))
            {
                stop.ThrowIfCancellationRequested();
                if (level.Next == level.Children.Count) { levels.Pop().Handle?.Dispose(); continue; }
                var name = level.Children[level.Next++];
                // The root is at depth 0, so the number of open levels is the depth of this folder.
                if (levels.Count > depth) { reached |= FileFinder.Limits.Depth; continue; }
                if (visits == folders) { reached |= FileFinder.Limits.Folders; break; }
                Visit(Path.Join(level.Folder, name), name);
            }
            return restored;
        }
        finally
        {
            while (levels.TryPop(out var level)) level.Handle?.Dispose();
        }

        void Visit(string folder, string? name)
        {
            stop.ThrowIfCancellationRequested();
            visits++;
            SafeFileHandle? handle = null;
            try
            {
                Listing? listing;
                try
                {
                    listing = mode is null ? Read() : PreviewFile.InReadMode<Listing?>(mode, Read, null, () => restored = false);
                }
                catch (OperationCanceledException)
                {
                    // A filter would see the flag before InReadMode's finally ran.
                    if (restored) throw;
                    return;
                }
                catch (Exception error) when (FileComparison.Unreadable(error)) { listing = null; }
                // A read can throw before the finally block reports a failed restore.
                if (!restored) return;
                stop.ThrowIfCancellationRequested();
                // Part of a folder cannot show which names are ambiguous, so nothing in it is used.
                if (listing is not { Complete: true, Problem: null }
                    || FileComparison.Ambiguous(listing, stop) is not { } avoid) visitor.Unreadable();
                else
                {
                    visitor.Look(folder, listing, avoid);
                    if (subfolders && !visitor.Full() && Children(listing, avoid) is { Count: > 0 } children)
                    {
                        levels.Push(new(folder, children, handle));
                        handle = null; // The level owns it until all its children have been visited.
                    }
                }
            }
            finally { handle?.Dispose(); }
            visitor.Visited();

            Listing? Read()
            {
                if (read is not null) return read(folder, order, stop);
                if (!OperatingSystem.IsWindows()) return FolderReader.Read(folder, order, null, stop);
                if (name is null) handle = WindowsFiles.OpenSearchRoot(folder, localOnly);
                else if (levels.Peek().Handle is { } parent) handle = WindowsFiles.OpenSearchChild(parent, name, localOnly);
                if (handle is null) return null;
                page ??= new long[65536 / sizeof(long)];
                return SearchListing.Read(handle, page, folder, order, stop);
            }
        }

        List<string> Children(Listing listing, HashSet<string> avoid)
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
            return children;
        }
    }
}

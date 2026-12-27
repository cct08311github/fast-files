using System.Diagnostics;

namespace FastFiles.Core;

/// <summary>
/// Finds files and folders from one folder down, by name, by content or both. Only reads. What it finds are
/// observations: open the folder of a result and read it again before anything is done with it.
/// </summary>
public static class FileFinder
{
    public const int FolderLimit = 200_000, DepthLimit = 128;

    public enum State { InvalidQuery, LocalOnly, Cancelled, Complete, Limited }

    /// <summary>Why the results are not everything.</summary>
    [Flags]
    public enum Limits { None = 0, Hits = 1, Folders = 2, Depth = 4 }

    /// <summary>Words for names as in the filter box, a text for content, or both.</summary>
    public sealed record FindQuery(string? Names, TextQuery? Text, bool Subfolders);

    /// <summary>Hit is null when only the name was asked for.</summary>
    public sealed record Found(string Folder, FileEntry Entry, TextHit? Hit);

    /// <summary>
    /// Folders that were read, files whose name or content was looked at, files whose content was not (NotText are
    /// among them), folders that could not be read, and links and other folders that are not entered.
    /// </summary>
    public readonly record struct Counts(int Folders, int Files, int Skipped, int NotText, int Unreadable, int NotEntered);

    public readonly record struct Result(State Status, Limits Reached, Counts Counts);

    internal sealed record Source(
        Func<string, SortOrder, CancellationToken, Listing> Read,
        Func<string, string, FileComparison.IInput?>? Open)
    {
        internal TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(100);
        internal int Hits { get; init; } = ContentSearch.HitLimit;
        internal int Folders { get; init; } = FolderLimit;
        internal int Depth { get; init; } = DepthLimit;
        // The content of a large folder is read in parts of about this time, and each part is reported.
        internal TimeSpan Slice { get; init; } = TimeSpan.FromMilliseconds(250);
        // Around each part, so that a test can lose one as a failed change of the read mode would.
        internal Func<Func<ContentSearch.Part>, ContentSearch.Part> Around { get; init; } = part => part();
    }

    private static readonly Source Disk = new((folder, order, stop) => FolderReader.Read(folder, order, null, stop), null);

    private sealed class Level(string folder, List<string> children)
    {
        public readonly string Folder = folder;
        public readonly List<string> Children = children;
        public int Next;
    }

    /// <summary>Runs on the calling thread, which must not be the window's. The last batch comes before the return.</summary>
    public static Result Find(string root, FindQuery query, SortOrder order, IProgress<Found[]>? found,
        IProgress<Counts>? progress, CancellationToken stop) => Find(root, query, order, found, progress, stop, Disk);

    internal static Result Find(string root, FindQuery query, SortOrder order, IProgress<Found[]>? found,
        IProgress<Counts>? progress, CancellationToken stop, Source source)
    {
        var names = new NameFilter(query.Names ?? "");
        if (names.IsEmpty && query.Text is null) return new(State.InvalidQuery, default, default);
        if (query.Text is not null && !PreviewFile.LocalPath(root)) return new(State.LocalOnly, default, default);

        Counts counts = default;
        var reached = Limits.None;
        var hits = 0;
        var batch = new List<Found>();
        var watch = Stopwatch.StartNew();
        var due = TimeSpan.Zero;
        // Not by recursion. A level holds only the names of the folders that are still to be read.
        var levels = new Stack<Level>();
        try
        {
            Visit(root);
            while (!reached.HasFlag(Limits.Hits) && levels.TryPeek(out var level))
            {
                stop.ThrowIfCancellationRequested();
                if (level.Next == level.Children.Count) { levels.Pop(); continue; }
                var name = level.Children[level.Next++];
                // The root is at depth 0, so the number of open levels is the depth of this folder.
                if (levels.Count > source.Depth) { reached |= Limits.Depth; continue; }
                if (counts.Folders + counts.Unreadable == source.Folders) { reached |= Limits.Folders; break; }
                Visit(Path.Join(level.Folder, name));
            }
            stop.ThrowIfCancellationRequested();
            Report();
            stop.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return new(State.Cancelled, reached, counts); }
        return new(reached == Limits.None ? State.Complete : State.Limited, reached, counts);

        void Visit(string folder)
        {
            stop.ThrowIfCancellationRequested();
            Listing listing;
            try { listing = source.Read(folder, order, stop); }
            catch (Exception error) when (FileComparison.Unreadable(error)) { listing = Listing.Empty.AsEarlier(); }
            stop.ThrowIfCancellationRequested();
            // Part of a folder cannot show which names are ambiguous, so nothing in it is used.
            if (listing is not { Complete: true, Problem: null }
                || FileComparison.Ambiguous(listing, stop) is not { } avoid) Unreadable();
            else
            {
                Look(folder, listing, avoid);
                if (query.Subfolders && !reached.HasFlag(Limits.Hits)) Enter(folder, listing, avoid);
            }
            if (watch.Elapsed >= due) Report();
        }

        void Unreadable() => counts = counts with { Unreadable = counts.Unreadable + 1 };

        void Look(string folder, Listing listing, HashSet<string> avoid)
        {
            if (query.Text is { } text)
            {
                Func<FileEntry, bool> wanted = entry => names.Matches(entry.Name);
                var from = 0;
                do
                {
                    var part = source.Around(() => ContentSearch.FindPart(listing, text, stop, null, source.Open, wanted,
                        source.Hits - hits, from, source.Slice, avoid));
                    stop.ThrowIfCancellationRequested();
                    var result = part.Result;
                    // What the earlier parts saw stays.
                    if (result.Status is not (ContentSearch.State.Complete or ContentSearch.State.Limited))
                    {
                        Unreadable();
                        return;
                    }
                    counts = counts with
                    {
                        Files = counts.Files + result.Checked, Skipped = counts.Skipped + result.Skipped,
                        NotText = counts.NotText + result.NotText,
                    };
                    foreach (var hit in result.Hits)
                        batch.Add(new(folder, listing[hit.Index], new TextHit(hit.Line, hit.Column, hit.Excerpt, hit.Code)));
                    hits += result.Hits.Length;
                    if (result.Status == ContentSearch.State.Limited) reached |= Limits.Hits;
                    from = part.Next;
                    // After the last part the folder is counted, and then reported.
                    if (from < listing.Count && !reached.HasFlag(Limits.Hits) && watch.Elapsed >= due) Report();
                }
                while (from < listing.Count && !reached.HasFlag(Limits.Hits));
                counts = counts with { Folders = counts.Folders + 1 };
                return;
            }

            var files = 0;
            foreach (ref readonly var entry in listing.Entries)
            {
                stop.ThrowIfCancellationRequested();
                var match = names.Matches(entry.Name);
                if (match && hits == source.Hits) { reached |= Limits.Hits; break; }
                if (!entry.IsFolder) files++;
                if (!match) continue;
                batch.Add(new(folder, entry, null));
                hits++;
            }
            counts = counts with { Folders = counts.Folders + 1, Files = counts.Files + files };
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
                else counts = counts with { NotEntered = counts.NotEntered + 1 };
            }
            if (children.Count > 0) levels.Push(new(folder, children));
        }

        void Report()
        {
            if (batch.Count > 0)
            {
                found?.Report([.. batch]);
                batch.Clear();
            }
            progress?.Report(counts);
            due = watch.Elapsed + source.Interval;
        }
    }
}

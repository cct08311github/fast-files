using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using FastFiles.Core.Operations;

namespace FastFiles.Core;

/// <summary>
/// Finds files of equal content from one folder down. Only reads. Equal main streams are not permission to remove a file.
/// </summary>
public static class DuplicateFiles
{
    public enum State { Unavailable, LocalOnly, Cancelled, Complete, Limited }

    /// <summary>
    /// Folders and files met while reading folders. Once comparing: reads done and reads known to be needed, which
    /// grows as more files turn out to be alike.
    /// </summary>
    public readonly record struct Progress(bool Comparing, int Folders, int Files, int Done, int Total);

    public readonly record struct Item(string Folder, FileEntry Entry);
    public readonly record struct Group(long Size, ImmutableArray<Item> Files)
    {
        /// <summary>The bytes of all but one of them.</summary>
        public long Extra => Size * (Files.Length - 1);
    }

    /// <summary>
    /// Folders that were read, files that were looked at, files whose content could not be checked, empty files (which
    /// are not compared), folders that could not be read, and links and other folders that are not entered.
    /// </summary>
    public readonly record struct Counts(int Folders, int Files, int Skipped, int Empty, int Unreadable, int NotEntered);

    public readonly record struct Result(State Status, Counts Counts, ImmutableArray<Group> Groups);

    // Bounds the working memory. Report exactly when the search is partial.
    public const int FileLimit = 100_000;
    // Files of one size that differ at the start are told apart without reading them to the end.
    internal const int HeadSize = 65536;

    internal sealed record Source(
        Func<string, SortOrder, CancellationToken, Listing>? Read,
        Func<string, string, FileComparison.IInput?>? Open)
    {
        internal TimeSpan Interval { get; init; } = TimeSpan.FromMilliseconds(100);
        internal int Folders { get; init; } = FileFinder.FolderLimit;
        internal int Depth { get; init; } = FileFinder.DepthLimit;
        internal Func<sbyte, sbyte>? Mode { get; init; }
        internal Func<sbyte, sbyte>? DirectoryMode { get; init; }
        // Between finding candidates and confirming them, so that a test can change a file there.
        internal Action? Confirming { get; init; }
    }

    internal static readonly Source Disk = new(null, null);

    private readonly record struct Fingerprint(UInt128 First, UInt128 Last);
    private readonly record struct Candidate(Item File, ItemStamp Stamp);
    private readonly record struct Compared(bool Ran, int Failed, ImmutableArray<Group> Groups);

    /// <summary>Runs on the calling thread, which must not be the window's. A cancelled search gives nothing.</summary>
    public static Result Find(string root, bool subfolders, IProgress<Progress>? progress, CancellationToken stop) =>
        Find(root, subfolders, progress, stop, Disk);

    internal static Result Find(string root, bool subfolders, IProgress<Progress>? progress, CancellationToken stop,
        Source source)
    {
        var inputs = new FileComparison.ReadSession(source.Open, source.Mode);
        Counts counts = default;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (!PreviewFile.LocalPath(root)) return new(State.LocalOnly, default, []);

            var files = new List<Item>();
            var lengths = new Dictionary<long, int>();
            var full = false;
            var reached = FileFinder.Limits.None;
            var watch = Stopwatch.StartNew();
            var due = TimeSpan.Zero;
            var visitor = new FolderWalk.Visitor(Look,
                () => counts = counts with { Unreadable = counts.Unreadable + 1 },
                () => counts = counts with { NotEntered = counts.NotEntered + 1 },
                () => { if (watch.Elapsed >= due) Report(false, 0, 0); },
                () => full);
            var restored = FolderWalk.Run(root, source.Read, new(SortColumn.Name, false), subfolders, source.Folders,
                source.Depth, visitor, ref reached, stop, source.DirectoryMode, localOnly: true);
            if (!restored) return new(State.Unavailable, counts, []);
            stop.ThrowIfCancellationRequested();
            // Nothing is known when not even the start folder could be read.
            if (counts is { Folders: 0, Unreadable: > 0 }) return new(State.Unavailable, counts, []);
            Report(false, 0, 0);

            // Only files that share their size with another one are opened.
            var sizes = new Dictionary<long, List<Item>>();
            var total = 0;
            foreach (var file in files)
            {
                stop.ThrowIfCancellationRequested();
                if (lengths[file.Entry.Size] == 1) continue;
                if (!sizes.TryGetValue(file.Entry.Size, out var same)) sizes[file.Entry.Size] = same = [];
                same.Add(file);
                total++;
            }

            var compared = new Compared(true, 0, []);
            if (total > 0) compared = inputs.Inspect(Compare);
            stop.ThrowIfCancellationRequested();
            if (!compared.Ran) return new(State.Unavailable, counts, []);
            counts = counts with { Files = files.Count - compared.Failed, Skipped = counts.Skipped + compared.Failed };
            return new(full || reached != FileFinder.Limits.None ? State.Limited : State.Complete, counts, compared.Groups);

            void Look(string folder, Listing listing, HashSet<string> avoid)
            {
                foreach (ref readonly var entry in listing.Entries)
                {
                    stop.ThrowIfCancellationRequested();
                    if (entry.IsFolder) continue;
                    if (avoid.Contains(entry.Name) || FileComparison.Refusal(entry) is not null)
                        counts = counts with { Skipped = counts.Skipped + 1 };
                    // Any number of empty files is equal and takes no room.
                    else if (entry.Size == 0) counts = counts with { Empty = counts.Empty + 1 };
                    else if (files.Count == FileLimit) { full = true; break; }
                    else
                    {
                        files.Add(new(folder, entry));
                        lengths[entry.Size] = lengths.GetValueOrDefault(entry.Size) + 1;
                    }
                }
                counts = counts with { Folders = counts.Folders + 1 };
            }

            void Report(bool comparing, int done, int of)
            {
                progress?.Report(new(comparing, counts.Folders, files.Count + counts.Skipped + counts.Empty, done, of));
                due = watch.Elapsed + source.Interval;
            }

            Compared Compare(Func<string, string, FileComparison.IInput?> acquire)
            {
                var groups = new List<Group>();
                int done = 0, failed = 0;
                var buffer = new byte[65536];
                try
                {
                    Report(true, 0, total);
                    foreach (var (size, same) in sizes)
                        foreach (var head in Sort(same, (int)Math.Min(size, HeadSize), acquire, null))
                        {
                            if (head.Count < 2) continue;
                            var alike = new List<List<Candidate>> { head };
                            // A small file was read to its end already.
                            if (size > HeadSize)
                            {
                                total += head.Count;
                                alike = Sort(head.ConvertAll(c => c.File), size, acquire, head);
                            }
                            foreach (var bucket in alike)
                            {
                                if (bucket.Count < 2) continue;
                                total += bucket.Count;
                                source.Confirming?.Invoke();
                                stop.ThrowIfCancellationRequested();
                                // A digest only identifies candidates. Keep one representative open and compare each
                                // other file byte by byte. If any check on the representative fails, discard the group.
                                var start = done;
                                var confirmed = Verify(acquire, bucket, stop, Step);
                                done = start + bucket.Count;
                                failed += bucket.Count - confirmed.Length;
                                if (confirmed.Length >= 2) groups.Add(new(size, InOrder(confirmed)));
                            }
                        }
                    Report(true, done, total);
                }
                finally { Array.Clear(buffer); }
                return new(true, failed, Ranked(groups));

                void Step()
                {
                    done++;
                    if (watch.Elapsed >= due) Report(true, done, total);
                }

                // Reads this much of each file and puts those with the same digest together. A file that was read
                // before must still be the same as it was then.
                List<List<Candidate>> Sort(List<Item> items, long length,
                    Func<string, string, FileComparison.IInput?> open, List<Candidate>? before)
                {
                    var found = new Dictionary<Fingerprint, List<Candidate>>();
                    var order = new List<List<Candidate>>();
                    for (var i = 0; i < items.Count; i++)
                    {
                        stop.ThrowIfCancellationRequested();
                        try
                        {
                            var hash = Read(items[i], length, before?[i].Stamp, open, buffer, stop, out var stamp);
                            if (hash is not { } key || stamp is null) failed++;
                            else
                            {
                                if (!found.TryGetValue(key, out var bucket))
                                {
                                    found[key] = bucket = [];
                                    order.Add(bucket);
                                }
                                bucket.Add(new(items[i], stamp));
                            }
                        }
                        catch (Exception error) when (FileComparison.Unreadable(error)) { failed++; }
                        Step();
                    }
                    return order;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (FileComparison.Unreadable(error)) { }
        if (inputs.RestoreFailed) return new(State.Unavailable, counts, []);
        return stop.IsCancellationRequested ? new(State.Cancelled, default, []) : new(State.Unavailable, default, []);
    }

    private static string PathOf(Item item) => Path.Join(item.Folder, item.Entry.Name);

    private static int ByPath(string a, string b)
    {
        var order = StringComparer.OrdinalIgnoreCase.Compare(a, b);
        return order != 0 ? order : string.CompareOrdinal(a, b);
    }

    private static ImmutableArray<Item> InOrder(ImmutableArray<Item> files) =>
        files.Sort((a, b) => ByPath(PathOf(a), PathOf(b)));

    // The most room first, then by path, so that the same files always come in the same order.
    private static ImmutableArray<Group> Ranked(List<Group> groups)
    {
        groups.Sort((a, b) => a.Extra != b.Extra ? b.Extra.CompareTo(a.Extra) : ByPath(PathOf(a.Files[0]), PathOf(b.Files[0])));
        return [.. groups];
    }

    private static Fingerprint? Read(Item item, long length, ItemStamp? original,
        Func<string, string, FileComparison.IInput?> acquire, byte[] buffer, CancellationToken stop, out ItemStamp? stamp)
    {
        stamp = null;
        var entry = item.Entry;
        using var input = acquire(item.Folder, entry.Name);
        stop.ThrowIfCancellationRequested();
        if (input is null || FileComparison.AtPath(input) is not { Links: 1 } first
            || !PreviewFile.Matches(entry, first, original)) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        PreviewFile.ReadBytes read = input.Read;
        long at = 0;
        while (at < length)
        {
            var block = buffer.AsSpan(0, (int)Math.Min(length - at, buffer.Length));
            if (!PreviewFile.Fill(at, block, read, stop)) return null;
            hash.AppendData(block);
            at += block.Length;
        }
        stop.ThrowIfCancellationRequested();
        if (length == entry.Size && (!read(at, buffer.AsSpan(0, 1), out var got) || got != 0)) return null;
        if (!Matches(input, entry, first)) return null;
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        stamp = first;
        return new(BinaryPrimitives.ReadUInt128LittleEndian(digest),
            BinaryPrimitives.ReadUInt128LittleEndian(digest[16..]));
    }

    private static bool Matches(FileComparison.IInput input, FileEntry entry, ItemStamp stamp) =>
        FileComparison.AtPath(input) is { } now && PreviewFile.Matches(entry, now, stamp);

    private static ImmutableArray<Item> Verify(Func<string, string, FileComparison.IInput?> acquire, List<Candidate> same,
        CancellationToken stop, Action step)
    {
        try
        {
            var first = same[0];
            var anchor = first.File.Entry;
            using var held = acquire(first.File.Folder, anchor.Name);
            if (held is null || !Matches(held, anchor, first.Stamp)) return [];
            var found = ImmutableArray.CreateBuilder<Item>();
            found.Add(first.File);
            var ids = new HashSet<FileIdentity> { first.Stamp.Id };
            step();
            for (var i = 1; i < same.Count; i++, step())
            {
                stop.ThrowIfCancellationRequested();
                var next = same[i];
                if (!ids.Add(next.Stamp.Id)) continue;
                var entry = next.File.Entry;
                try
                {
                    using var other = acquire(next.File.Folder, entry.Name);
                    if (other is null || !Matches(other, entry, next.Stamp)) continue;
                    var check = FileComparison.MainStreams(held.Read, anchor.Size, other.Read, entry.Size, stop, null);
                    if (check.Kind != ComparisonKind.Equal || !Matches(other, entry, next.Stamp)) continue;
                }
                catch (Exception error) when (FileComparison.Unreadable(error)) { continue; }
                found.Add(next.File);
            }
            stop.ThrowIfCancellationRequested();
            return Matches(held, anchor, first.Stamp) ? found.ToImmutable() : [];
        }
        catch (Exception error) when (FileComparison.Unreadable(error)) { return []; }
    }
}

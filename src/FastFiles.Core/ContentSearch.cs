using System.Collections.Immutable;

namespace FastFiles.Core;

/// <summary>Search the main streams of one local listing. Results are observations, never operation inputs.</summary>
public static class ContentSearch
{
    public enum State { Unavailable, InvalidQuery, Cancelled, Complete, Limited }
    public readonly record struct Hit(int Index, long Offset);
    public readonly record struct Progress(int Visited, int Total);
    public readonly record struct Result(State Status, int Checked, int Skipped, ImmutableArray<Hit> Hits);
    public const int HitLimit = 10000;

    // Only the caller keeps a reference to the exact listing. Never return the query, file contents or paths.
    public static Result Find(Listing listing, string text, LiteralEncoding encoding,
        CancellationToken stop, IProgress<Progress>? progress = null) =>
        Find(listing, text, encoding, stop, progress, null);

    internal static Result Find(Listing listing, string text, LiteralEncoding encoding,
        CancellationToken stop, IProgress<Progress>? progress, Func<string, string, FileComparison.IInput?>? open)
    {
        Result result = default;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (LiteralBytes.Create(text, encoding) is not { } needle) return new(State.InvalidQuery, 0, 0, []);
            if (listing is not { Complete: true, Problem: null, Folder: { } folder } || !PreviewFile.LocalPath(folder))
                return default;
            var avoid = FileComparison.Ambiguous(listing, stop);
            if (avoid is null) return default;
            result = open is null ? FileComparison.WithLocalInputs(Scan) : Scan(open);

            Result Scan(Func<string, string, FileComparison.IInput?> acquire)
            {
                var hits = ImmutableArray.CreateBuilder<Hit>();
                int scanned = 0, skipped = 0;
                var step = listing.Count / 100 + 1;
                for (var i = 0; i < listing.Count; i++)
                {
                    stop.ThrowIfCancellationRequested();
                    if (i % step == 0) progress?.Report(new(i, listing.Count));
                    stop.ThrowIfCancellationRequested();
                    ref readonly var entry = ref listing[i];
                    if (entry.IsFolder) continue;
                    if (avoid.Contains(entry.Name) || FileComparison.Refusal(entry) is not null)
                    {
                        skipped++;
                        continue;
                    }
                    // Only truncate when another eligible file would actually need to be scanned.
                    if (hits.Count == HitLimit)
                        return new(State.Limited, scanned, skipped, hits.ToImmutable());
                    long? offset;
                    try
                    {
                        if (!Inspect(entry, out offset)) { skipped++; continue; }
                    }
                    catch (Exception error) when (FileComparison.Unreadable(error)) { skipped++; continue; }
                    stop.ThrowIfCancellationRequested();
                    scanned++;
                    if (offset is not { } at) continue;
                    hits.Add(new Hit(i, at));
                }
                progress?.Report(new(listing.Count, listing.Count));
                return new(State.Complete, scanned, skipped, hits.ToImmutable());

                // Count the file only after it has closed, even when a stale handle also fails to close.
                bool Inspect(FileEntry item, out long? offset)
                {
                    offset = null;
                    using var input = acquire(folder, item.Name);
                    stop.ThrowIfCancellationRequested();
                    if (input is null || FileComparison.AtPath(input) is not { } first
                        || !PreviewFile.Matches(item, first, null)) return false;
                    offset = needle.Find(input, item.Size, stop);
                    stop.ThrowIfCancellationRequested();
                    return FileComparison.AtPath(input) is { } after && PreviewFile.Matches(item, after, first);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (FileComparison.Unreadable(error)) { }
        return stop.IsCancellationRequested ? new(State.Cancelled, 0, 0, []) : result;
    }
}

using System.Collections.Immutable;
using System.Diagnostics;

namespace FastFiles.Core;

/// <summary>Search the main streams of one local listing. Results are observations, never operation inputs.</summary>
public static class ContentSearch
{
    public enum State { Unavailable, InvalidQuery, Cancelled, Complete, Limited }
    public readonly record struct Hit(int Index, long Line, int Column, string Excerpt, TextCode Code);
    public readonly record struct Progress(int Visited, int Total);
    /// <summary>NotText are those of Skipped whose content is not text.</summary>
    public readonly record struct Result(State Status, int Checked, int Skipped, int NotText, ImmutableArray<Hit> Hits);
    public const int HitLimit = 10000;

    // Only the caller keeps a reference to the exact listing. Never return the query, file contents or paths,
    // except the excerpt around a match.
    public static Result Find(Listing listing, TextQuery? query, CancellationToken stop,
        IProgress<Progress>? progress = null) => Find(listing, query, stop, progress, null);

    /// <param name="wanted">Which rows to look at. The others are neither checked nor skipped.</param>
    internal static Result Find(Listing listing, TextQuery? query, CancellationToken stop, IProgress<Progress>? progress,
        Func<string, string, FileComparison.IInput?>? open, Func<FileEntry, bool>? wanted = null, int limit = HitLimit) =>
        FindPart(listing, query, stop, progress, open, wanted, limit, 0, Timeout.InfiniteTimeSpan, null).Result;

    /// <summary>What was seen in some rows of a listing, and the row to go on with: the count of rows at the end.</summary>
    internal readonly record struct Part(Result Result, int Next);

    /// <summary>
    /// Looks at the rows from <paramref name="from"/> on, and ends between two files when the time is up, after one file
    /// at least. The result counts this part only, and there is none unless the thread's read mode was restored.
    /// </summary>
    /// <param name="ambiguous">From <see cref="FileComparison.Ambiguous"/>, so that parts do not make it again.</param>
    internal static Part FindPart(Listing listing, TextQuery? query, CancellationToken stop, IProgress<Progress>? progress,
        Func<string, string, FileComparison.IInput?>? open, Func<FileEntry, bool>? wanted, int limit, int from,
        TimeSpan time, HashSet<string>? ambiguous)
    {
        Part result = default;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (query is null) return new(new(State.InvalidQuery, 0, 0, 0, []), 0);
            if (listing is not { Complete: true, Problem: null, Folder: { } folder } || !PreviewFile.LocalPath(folder))
                return default;
            var avoid = ambiguous ?? FileComparison.Ambiguous(listing, stop);
            if (avoid is null) return default;
            result = open is null ? FileComparison.WithLocalInputs(Scan) : Scan(open);

            Part Scan(Func<string, string, FileComparison.IInput?> acquire)
            {
                var hits = ImmutableArray.CreateBuilder<Hit>();
                int scanned = 0, skipped = 0, notText = 0;
                var step = listing.Count / 100 + 1;
                var watch = Stopwatch.StartNew();
                var tried = false;
                for (var i = from; i < listing.Count; i++)
                {
                    stop.ThrowIfCancellationRequested();
                    if (tried && time != Timeout.InfiniteTimeSpan && watch.Elapsed >= time)
                        return new(new(State.Complete, scanned, skipped, notText, hits.ToImmutable()), i);
                    if (i % step == 0) progress?.Report(new(i, listing.Count));
                    stop.ThrowIfCancellationRequested();
                    ref readonly var entry = ref listing[i];
                    if (entry.IsFolder || wanted?.Invoke(entry) == false) continue;
                    if (avoid.Contains(entry.Name) || FileComparison.Refusal(entry) is not null)
                    {
                        skipped++;
                        continue;
                    }
                    // Only truncate when another eligible file would actually need to be scanned.
                    if (hits.Count == limit)
                        return new(new(State.Limited, scanned, skipped, notText, hits.ToImmutable()), i);
                    TextScanResult seen;
                    tried = true;
                    try
                    {
                        if (!Inspect(entry, out seen)) { skipped++; continue; }
                    }
                    catch (Exception error) when (FileComparison.Unreadable(error)) { skipped++; continue; }
                    stop.ThrowIfCancellationRequested();
                    if (seen.State == TextState.NotText)
                    {
                        skipped++;
                        notText++;
                        continue;
                    }
                    scanned++;
                    if (seen.Hit is { } hit) hits.Add(new Hit(i, hit.Line, hit.Column, hit.Excerpt, hit.Code));
                }
                progress?.Report(new(listing.Count, listing.Count));
                return new(new(State.Complete, scanned, skipped, notText, hits.ToImmutable()), listing.Count);

                // Count the file only after it has closed, even when a stale handle also fails to close.
                bool Inspect(FileEntry item, out TextScanResult seen)
                {
                    seen = default;
                    using var input = acquire(folder, item.Name);
                    stop.ThrowIfCancellationRequested();
                    if (input is null || FileComparison.AtPath(input) is not { } first
                        || !PreviewFile.Matches(item, first, null)) return false;
                    seen = TextScan.Find(input, item.Size, query, stop);
                    stop.ThrowIfCancellationRequested();
                    return FileComparison.AtPath(input) is { } after && PreviewFile.Matches(item, after, first);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (FileComparison.Unreadable(error)) { }
        return stop.IsCancellationRequested ? new(new(State.Cancelled, 0, 0, 0, []), 0) : result;
    }
}

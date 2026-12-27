using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using FastFiles.Core.Operations;

namespace FastFiles.Core;

/// <summary>Read-only observations in one listing. Equal main streams are not permission to remove a file.</summary>
public static class DuplicateFiles
{
    public enum State { Unavailable, Cancelled, Complete, Limited }
    public readonly record struct Progress(int Visited, int Count, bool Verifying);
    public readonly record struct Group(long Size, ImmutableArray<int> Indexes);
    public readonly record struct Result(State Status, int Checked, int Skipped, ImmutableArray<Group> Groups);
    // Bound working memory even if every file is empty. Report exactly when the scan is partial.
    public const int FileLimit = 100_000;
    private readonly record struct Fingerprint(long Size, UInt128 First, UInt128 Last);
    private readonly record struct Candidate(int Index, ItemStamp Stamp);

    public static Result Find(Listing listing, CancellationToken stop, IProgress<Progress>? progress = null) =>
        Find(listing, stop, progress, null);

    internal static Result Find(Listing listing, CancellationToken stop, IProgress<Progress>? progress,
        Func<string, string, FileComparison.IInput?>? open)
    {
        Result result = default;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (listing is not { Complete: true, Problem: null, Folder: { } folder } || !PreviewFile.LocalPath(folder)
                || FileComparison.Ambiguous(listing, stop) is not { } avoid) return default;
            var indexes = new List<int>();
            var lengths = new Dictionary<long, int>();
            int skipped = 0;
            bool limited = false;
            for (var i = 0; i < listing.Count; i++)
            {
                stop.ThrowIfCancellationRequested();
                ref readonly var row = ref listing[i];
                if (row.IsFolder) continue;
                if (avoid.Contains(row.Name) || FileComparison.Refusal(row) is not null) { skipped++; continue; }
                if (indexes.Count == FileLimit) { limited = true; break; }
                indexes.Add(i);
                lengths[row.Size] = lengths.GetValueOrDefault(row.Size) + 1;
            }
            result = open is null ? FileComparison.WithLocalInputs(Scan) : Scan(open);

            Result Scan(Func<string, string, FileComparison.IInput?> acquire)
            {
                var buckets = new Dictionary<Fingerprint, List<Candidate>>();
                int step = indexes.Count / 100 + 1, seen = 0, failed = 0, verify = 0;
                var buffer = new byte[65536];
                try
                {
                    foreach (var index in indexes)
                    {
                        if (seen % step == 0) progress?.Report(new(seen, indexes.Count, false));
                        seen++;
                        stop.ThrowIfCancellationRequested();
                        var entry = listing[index];
                        if (lengths[entry.Size] == 1) continue;
                        try
                        {
                            var hash = Read(folder, entry, acquire, buffer, stop, out var stamp);
                            if (hash is not { } key || stamp is null) { failed++; continue; }
                            if (!buckets.TryGetValue(key, out var same)) buckets[key] = same = [];
                            same.Add(new(index, stamp));
                            if (same.Count > 1) verify += same.Count == 2 ? 2 : 1;
                        }
                        catch (Exception error) when (FileComparison.Unreadable(error)) { failed++; }
                    }
                }
                finally { Array.Clear(buffer); }
                progress?.Report(new(seen, indexes.Count, false));
                stop.ThrowIfCancellationRequested();

                var groups = ImmutableArray.CreateBuilder<Group>();
                int visited = 0;
                step = verify / 100 + 1;
                foreach (var same in buckets.Values)
                {
                    stop.ThrowIfCancellationRequested();
                    if (same.Count < 2) continue;
                    if (visited / step != (visited + same.Count) / step || visited == 0)
                        progress?.Report(new(visited, verify, true));
                    visited += same.Count;
                    stop.ThrowIfCancellationRequested();
                    // A digest only identifies candidates. Keep one representative open and compare each
                    // other file byte by byte. If any check on the representative fails, discard the group.
                    var confirmed = Verify(listing, folder, acquire, same, stop);
                    if (confirmed.Length >= 2) groups.Add(new(same[0].Stamp.Size, confirmed));
                    failed += same.Count - confirmed.Length;
                }
                if (verify > 0) progress?.Report(new(visited, verify, true));
                return new(limited ? State.Limited : State.Complete, seen - failed, skipped + failed, groups.ToImmutable());
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (FileComparison.Unreadable(error)) { }
        return stop.IsCancellationRequested ? new(State.Cancelled, 0, 0, []) : result;
    }

    private static Fingerprint? Read(string folder, FileEntry entry, Func<string, string, FileComparison.IInput?> acquire,
        byte[] buffer, CancellationToken stop, out ItemStamp? stamp)
    {
        stamp = null;
        using var input = acquire(folder, entry.Name);
        stop.ThrowIfCancellationRequested();
        if (input is null || FileComparison.AtPath(input) is not { Links: 1 } first
            || !PreviewFile.Matches(entry, first, null)) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        PreviewFile.ReadBytes read = input.Read;
        long at = 0;
        while (at < entry.Size)
        {
            var block = buffer.AsSpan(0, (int)Math.Min(entry.Size - at, buffer.Length));
            if (!PreviewFile.Fill(at, block, read, stop)) return null;
            hash.AppendData(block);
            at += block.Length;
        }
        stop.ThrowIfCancellationRequested();
        if (!read(at, buffer.AsSpan(0, 1), out var got) || got != 0 || !Matches(input, entry, first)) return null;
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hash.GetHashAndReset(digest);
        stamp = first;
        return new(entry.Size, BinaryPrimitives.ReadUInt128LittleEndian(digest),
            BinaryPrimitives.ReadUInt128LittleEndian(digest[16..]));
    }

    private static bool Matches(FileComparison.IInput input, FileEntry entry, ItemStamp stamp) =>
        FileComparison.AtPath(input) is { } now && PreviewFile.Matches(entry, now, stamp);

    private static ImmutableArray<int> Verify(Listing listing, string folder,
        Func<string, string, FileComparison.IInput?> acquire, List<Candidate> same, CancellationToken stop)
    {
        try
        {
            var first = same[0];
            var anchor = listing[first.Index];
            using var held = acquire(folder, anchor.Name);
            if (held is null || !Matches(held, anchor, first.Stamp)) return [];
            var found = ImmutableArray.CreateBuilder<int>();
            found.Add(first.Index);
            var ids = new HashSet<FileIdentity> { first.Stamp.Id };
            for (var i = 1; i < same.Count; i++)
            {
                stop.ThrowIfCancellationRequested();
                var next = same[i];
                if (!ids.Add(next.Stamp.Id)) continue;
                var entry = listing[next.Index];
                try
                {
                    using var other = acquire(folder, entry.Name);
                    if (other is null || !Matches(other, entry, next.Stamp)) continue;
                    var check = FileComparison.MainStreams(held.Read, anchor.Size, other.Read, entry.Size, stop, null);
                    if (check.Kind != ComparisonKind.Equal || !Matches(other, entry, next.Stamp)) continue;
                }
                catch (Exception error) when (FileComparison.Unreadable(error)) { continue; }
                found.Add(next.Index);
            }
            stop.ThrowIfCancellationRequested();
            return Matches(held, anchor, first.Stamp) ? found.ToImmutable() : [];
        }
        catch (Exception error) when (FileComparison.Unreadable(error)) { return []; }
    }
}

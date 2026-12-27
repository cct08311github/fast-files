using System.Collections.Immutable;

namespace FastFiles.Core;

/// <summary>
/// Preview the two current folders, one level only. No operation, proof of equality of named streams,
/// or authority to delete. Missing means absent from the opposite listing, not a reservation of that name.
/// </summary>
public static partial class FolderComparison
{
    public enum State { Unavailable, Complete, Cancelled, TooMany }
    public enum Kind { Unverified, LeftOnly, RightOnly, SameFile, EqualMainStream, DifferentMainStream,
        Directory, TypeConflict, CaseConflict, Ambiguous, Unsupported }
    public readonly record struct Row(int? Left, int? Right, Kind Difference, long? FirstDifference = null);
    public readonly record struct Progress(int Checked, int Total);
    public const int Limit = 100_000;

    public static Result Compare(Listing left, Listing right, CancellationToken stop, IProgress<Progress>? report = null) =>
        Compare(left, right, stop, report, null);

    internal static Result Compare(Listing left, Listing right, CancellationToken stop, IProgress<Progress>? report,
        Func<string, string, FileComparison.IInput?>? open)
    {
        Result result = default;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (!Usable(left) || !Usable(right) ||
                string.Equals(Key(left), Key(right), StringComparison.OrdinalIgnoreCase)) return default;
            if ((long)left.Count + right.Count > Limit) return new(State.TooMany, []);
            if (FileComparison.Ambiguous(left, stop) is not { } ambiguous ||
                FileComparison.Ambiguous(right, stop) is not { } other) return default;
            ambiguous.UnionWith(other);
            var lookup = new Dictionary<string, int>(right.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < right.Count; i++)
            {
                stop.ThrowIfCancellationRequested();
                if (!ambiguous.Contains(right[i].Name)) lookup.Add(right[i].Name, i);
            }
            result = open is null ? FileComparison.WithLocalInputs(Inspect) : Inspect(open);

            Result Inspect(Func<string, string, FileComparison.IInput?> acquire)
            {
                var visited = new bool[right.Count];
                var different = new Dictionary<int, FileComparison.Observation>();
                var rows = ImmutableArray.CreateBuilder<Row>();
                int total = left.Count + right.Count, step = total / 100 + 1;
                for (int i = 0; i < total; i++)
                {
                    stop.ThrowIfCancellationRequested();
                    if (i % step == 0) report?.Report(new(i, total));
                    stop.ThrowIfCancellationRequested();
                    var first = i < left.Count;
                    int index = first ? i : i - left.Count;
                    if (!first && visited[index]) continue;
                    var entry = (first ? left : right)[index];
                    if (ambiguous.Contains(entry.Name))
                    {
                        rows.Add(first ? new Row(index, null, Kind.Ambiguous) : new Row(null, index, Kind.Ambiguous));
                        continue;
                    }
                    if (first && lookup.TryGetValue(entry.Name, out var paired))
                    {
                        visited[paired] = true;
                        try
                        {
                            var row = Pair(left, index, right, paired, acquire, stop, out var pair);
                            if (row.Difference == Kind.DifferentMainStream) different.Add(rows.Count, pair);
                            rows.Add(row);
                        }
                        catch (Exception e) when (FileComparison.Unreadable(e)) { rows.Add(new(index, paired, Kind.Unverified)); }
                        continue;
                    }
                    var kind = !Ordinary(entry) ? Kind.Unsupported : entry.IsFolder ? Kind.Directory :
                        first ? Kind.LeftOnly : Kind.RightOnly;
                    rows.Add(first ? new Row(index, null, kind) : new Row(null, index, kind));
                }
                report?.Report(new(total, total));
                return new(State.Complete, rows.ToImmutable(), left, right, different);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (FileComparison.Unreadable(error)) { }
        return stop.IsCancellationRequested ? new(State.Cancelled, []) : result;
    }

    private static bool Usable(Listing list) =>
        list is { Complete: true, Problem: null, Folder: { } folder } && PreviewFile.LocalPath(folder);
    private static string Key(Listing list) => list.Folder!.Replace('/', '\\').TrimEnd('\\');
    private static bool Ordinary(FileEntry entry) => entry.IsFolder
        ? SafeNames.IsReachable(entry.Name) && PreviewFile.Ordinary(entry.Attributes)
        : FileComparison.Refusal(entry) is null;

    private static Row Pair(Listing left, int i, Listing right, int j,
        Func<string, string, FileComparison.IInput?> acquire, CancellationToken stop, out FileComparison.Observation pair)
    {
        pair = default;
        var a = left[i];
        var b = right[j];
        if (a.Name != b.Name) return new(i, j, Kind.CaseConflict);
        if (!Ordinary(a) || !Ordinary(b)) return new(i, j, Kind.Unsupported);
        if (a.IsFolder != b.IsFolder) return new(i, j, Kind.TypeConflict);
        if (a.IsFolder) return new(i, j, Kind.Directory);
        pair = FileComparison.CompareListed(left, a, right, b, stop, null, acquire);
        var check = pair.Comparison;
        return new(i, j, check.Kind switch
        {
            ComparisonKind.SameFile => Kind.SameFile,
            ComparisonKind.Equal => Kind.EqualMainStream,
            ComparisonKind.Different => Kind.DifferentMainStream,
            _ => Kind.Unverified,
        }, check.FirstDifference);
    }
}

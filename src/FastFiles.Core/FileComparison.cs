using System.Buffers;
using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core;

public enum ComparisonKind { Unknown, Cancelled, SameFile, Equal, Different }

/// <summary>A main-stream observation only. FirstDifference is zero-based, including the end of a shorter prefix.</summary>
public readonly record struct ComparisonResult(ComparisonKind Kind, long? FirstDifference = null);

/// <summary>Compares two local main streams. No parser, named streams, or authority to modify either file.</summary>
public static class FileComparison
{
    public static string? Refusal(FileEntry entry) => PreviewFile.Refusal(entry, comparing: true);

    /// <summary>Run on a worker. Progress counts matching bytes and does not imply either final check has passed.</summary>
    public static ComparisonResult Compare(PreviewTarget left, PreviewTarget right, CancellationToken stop,
        IProgress<long>? progress = null) => Compare(left, right, stop, progress, null);

    internal interface IInput : IDisposable
    {
        string? Device { get; }
        ItemStamp? Inspect();
        bool PathMatches();
        bool Read(long offset, Span<byte> into, out int read);
    }

    internal static ComparisonResult Compare(PreviewTarget left, PreviewTarget right, CancellationToken stop,
        IProgress<long>? progress, Func<string, string, IInput?>? open, Func<sbyte, sbyte>? mode = null)
    {
        var inputs = new ReadSession(open, mode);
        ComparisonResult result;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (!Valid(left) || !Valid(right)) result = default;
            else result = inputs.Inspect(Held);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { result = default; }
        catch (Exception error) when (Unreadable(error)) { result = default; }
        if (inputs.RestoreFailed) return default;
        return stop.IsCancellationRequested ? new(ComparisonKind.Cancelled) : result;

        bool Valid(PreviewTarget target) => target.Problem is null && target.File is { } file
            && target.Listing is not null && PreviewFile.Check(target.Listing, file, stop, comparing: true) is null;

        ComparisonResult Held(Func<string, string, IInput?> acquire) =>
            CompareListed(left.Listing, left.File!.Value, right.Listing, right.File!.Value, stop, progress, acquire).Comparison;
    }

    internal readonly record struct Observation(ComparisonResult Comparison, ItemStamp? Left, ItemStamp? Right);

    // Callers have checked complete local listings, exact membership, unique spellings and supported entries.
    // Checking those once per listing avoids scanning both directories for every file in a folder comparison.
    internal static Observation CompareListed(Listing left, FileEntry a, Listing right, FileEntry b,
        CancellationToken stop, IProgress<long>? progress, Func<string, string, IInput?> acquire, bool sizesDecide = false)
    {
        stop.ThrowIfCancellationRequested();
        using var first = acquire(left.Folder!, a.Name);
        if (first is null) return default;
        stop.ThrowIfCancellationRequested();
        using var second = acquire(right.Folder!, b.Name);
        if (second is null) return default;
        stop.ThrowIfCancellationRequested();
        if (AtPath(first) is not { } one || !PreviewFile.Matches(a, one, null)
            || AtPath(second) is not { } two || !PreviewFile.Matches(b, two, null)) return default;

        ComparisonResult observation;
        if (one.Id.IsSameAs(two.Id))
        {
            // A copied disk can have the same volume serial number and file IDs as its original.
            if (one != two || first.Device is not { } volume || volume != second.Device) return default;
            observation = new(ComparisonKind.SameFile);
        }
        else if (sizesDecide && a.Size != b.Size) observation = new(ComparisonKind.Different);
        else observation = MainStreams(first.Read, a.Size, second.Read, b.Size, stop, progress);

        stop.ThrowIfCancellationRequested();
        if (observation.Kind == ComparisonKind.Unknown
            || AtPath(first) is not { } afterA || !PreviewFile.Matches(a, afterA, one)
            || AtPath(second) is not { } afterB || !PreviewFile.Matches(b, afterB, two)) return default;
        return new(observation, one, two);
    }

    internal static ItemStamp? AtPath(IInput input) =>
        input.Inspect() is { } stamp && input.PathMatches() ? stamp : null;

    // All opens, reads, checks and disposal must stay on this thread. A mode failure yields no observations.
    internal static T WithLocalInputs<T>(Func<Func<string, string, IInput?>, T> inspect) where T : struct =>
        new ReadSession().Inspect(inspect);

    // One worker, one search or scan. A failed entry skips this batch. Losing the previous mode ends the job.
    internal sealed class ReadSession
    {
        private readonly Func<string, string, IInput?>? _open;
        private readonly Func<sbyte, sbyte>? _mode;
        internal bool RestoreFailed { get; private set; }

        internal ReadSession(Func<string, string, IInput?>? open = null, Func<sbyte, sbyte>? mode = null)
        {
            if (open is not null)
            {
                _open = open;
                _mode = mode;
            }
            else if (OperatingSystem.IsWindows())
            {
                _open = WindowsInput.Open;
                _mode = Native.RtlSetThreadPlaceholderCompatibilityMode;
            }
        }

        internal T Inspect<T>(Func<Func<string, string, IInput?>, T> inspect) where T : struct
        {
            if (_open is null || RestoreFailed) return default;
            if (_mode is null) return inspect(_open);
            return PreviewFile.InReadMode(_mode, () => inspect(_open), default, () => RestoreFailed = true);
        }
    }

    internal static bool Unreadable(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or EntryPointNotFoundException or NotSupportedException;

    // Include directories when ruling out ambiguous spelling, without rescanning the listing for each file.
    internal static HashSet<string>? Ambiguous(Listing listing, CancellationToken stop)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var avoid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ref readonly var row in listing.Entries)
        {
            stop.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(row.Name)) return null;
            if (!names.Add(row.Name)) avoid.Add(row.Name);
        }
        return avoid;
    }

    internal static ComparisonResult MainStreams(PreviewFile.ReadBytes first, long a, PreviewFile.ReadBytes second, long b,
        CancellationToken stop, IProgress<long>? progress, ArrayPool<byte>? pool = null)
    {
        var common = Math.Min(a, b);
        var length = (int)Math.Clamp(common, 1, 65536);
        // A duplicate scan can verify thousands of pairs. Rent once per comparison, never expose the
        // pool's extra capacity to the reader, and wipe both slices even on cancellation or an I/O fault.
        pool ??= ArrayPool<byte>.Shared;
        var buffer = pool.Rent(2 * length);
        try
        {
            var one = buffer.AsSpan(0, length);
            var two = buffer.AsSpan(length, length);
            long at = 0, reported = 0;
            var step = common / 100 + 1; // Bound queued progress messages independently of file size.
            progress?.Report(0);
            while (at < common)
            {
                var count = (int)Math.Min(length, common - at);
                if (!PreviewFile.Fill(at, one[..count], first, stop)
                    || !PreviewFile.Fill(at, two[..count], second, stop)) return default;
                var same = one[..count].CommonPrefixLength(two[..count]);
                at += same;
                if (at > reported && (at - reported >= step || at == common || same < count))
                {
                    progress?.Report(at);
                    reported = at;
                }
                if (same < count) return new(ComparisonKind.Different, at);
            }

            // At the boundary prove EOF on the shorter side and a real extra byte on a longer side.
            // This also checks both ends for empty files and exact multiples of the buffer size.
            stop.ThrowIfCancellationRequested();
            if (!first(at, one[..1], out var x) || x != (a == at ? 0 : 1)) return default;
            stop.ThrowIfCancellationRequested();
            if (!second(at, two[..1], out var y) || y != (b == at ? 0 : 1)) return default;
            return a == b ? new(ComparisonKind.Equal) : new(ComparisonKind.Different, at);
        }
        finally
        {
            pool.Return(buffer, clearArray: true);
        }
    }

    internal static string? DeviceOf(string path)
    {
        const string prefix = @"\Device\";
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var end = path.IndexOf('\\', prefix.Length);
        return end > prefix.Length && end < path.Length - 1 && PreviewFile.LocalVolume(path.AsSpan(0, end))
            ? path[..end] : null;
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsInput(SafeFileHandle handle, string folder, string name, string path) : IInput
    {
        internal static WindowsInput? Open(string folder, string name)
        {
            var file = WindowsFiles.OpenPreview(folder, name, out var expected, comparing: true);
            return file is null ? null : new WindowsInput(file, folder, name, expected);
        }

        public string? Device => DeviceOf(path);

        public ItemStamp? Inspect() => WindowsFiles.ReadStamp(handle, out var stamp) == 0 ? stamp : null;

        public bool PathMatches() => WindowsFiles.PreviewPathStillMatches(handle, folder, name, path);

        public bool Read(long offset, Span<byte> into, out int read) => WindowsFiles.Read(handle, offset, into, out read) == 0;

        public void Dispose() => handle.Dispose();
    }
}

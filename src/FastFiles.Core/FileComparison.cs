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
        IProgress<long>? progress, Func<string, string, IInput?>? open)
    {
        ComparisonResult result;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (!Valid(left) || !Valid(right)) result = default;
            else if (open is not null) result = Held(open);
            else if (!OperatingSystem.IsWindows()) result = default;
            else
            {
                // Both opens, the reads and the checks run synchronously on this thread.
                const sbyte expose = 2;
                var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(expose);
                if (previous < 0) result = default;
                else
                {
                    bool restored;
                    try { result = Held(WindowsInput.Open); }
                    finally { restored = Native.RtlSetThreadPlaceholderCompatibilityMode(previous) == expose; }
                    if (!restored) result = default;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { result = default; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or EntryPointNotFoundException or NotSupportedException) { result = default; }
        return stop.IsCancellationRequested ? new(ComparisonKind.Cancelled) : result;

        bool Valid(PreviewTarget target) => target.Problem is null && target.File is { } file
            && target.Listing is not null && PreviewFile.Check(target.Listing, file, stop, comparing: true) is null;

        static ItemStamp? AtPath(IInput input) =>
            input.Inspect() is { } stamp && input.PathMatches() ? stamp : null;

        ComparisonResult Held(Func<string, string, IInput?> acquire)
        {
            var a = left.File!.Value;
            var b = right.File!.Value;
            stop.ThrowIfCancellationRequested();
            using var first = acquire(left.Listing.Folder!, a.Name);
            if (first is null) return default;
            stop.ThrowIfCancellationRequested();
            using var second = acquire(right.Listing.Folder!, b.Name);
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
            else observation = MainStreams(first.Read, a.Size, second.Read, b.Size, stop, progress);

            stop.ThrowIfCancellationRequested();
            if (observation.Kind == ComparisonKind.Unknown
                || AtPath(first) is not { } afterA || !PreviewFile.Matches(a, afterA, one)
                || AtPath(second) is not { } afterB || !PreviewFile.Matches(b, afterB, two)) return default;
            return observation;
        }
    }

    private static ComparisonResult MainStreams(PreviewFile.ReadBytes first, long a, PreviewFile.ReadBytes second, long b,
        CancellationToken stop, IProgress<long>? progress)
    {
        var common = Math.Min(a, b);
        var length = (int)Math.Clamp(common, 1, 65536);
        var one = new byte[length];
        var two = new byte[length];
        try
        {
            long at = 0, reported = 0;
            var step = common / 100 + 1; // Bound queued progress messages independently of file size.
            progress?.Report(0);
            while (at < common)
            {
                var count = (int)Math.Min(length, common - at);
                if (!PreviewFile.Fill(at, one.AsSpan(0, count), first, stop)
                    || !PreviewFile.Fill(at, two.AsSpan(0, count), second, stop)) return default;
                var same = one.AsSpan(0, count).CommonPrefixLength(two.AsSpan(0, count));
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
            if (!first(at, one.AsSpan(0, 1), out var x) || x != (a == at ? 0 : 1)) return default;
            stop.ThrowIfCancellationRequested();
            if (!second(at, two.AsSpan(0, 1), out var y) || y != (b == at ? 0 : 1)) return default;
            return a == b ? new(ComparisonKind.Equal) : new(ComparisonKind.Different, at);
        }
        finally
        {
            Array.Clear(one);
            Array.Clear(two);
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

using System.Diagnostics;
using System.IO.Enumeration;

namespace FastFiles.Core;

/// <summary>Reads folders, in parts when they take long. Only reads.</summary>
public static class FolderReader
{
    // Large, so that a folder on a server needs few round trips.
    private static readonly EnumerationOptions Options = new()
    {
        BufferSize = 1 << 16, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false,
    };

    // A file can carry any number as a time. One that is no date must not end the reading of the whole folder.
    private static long Written(ref FileSystemEntry entry)
    {
        try { return entry.LastWriteTimeUtc.UtcTicks; }
        catch (ArgumentOutOfRangeException) { return 0; }
    }

    private static long Created(ref FileSystemEntry entry)
    {
        try { return entry.CreationTimeUtc.UtcTicks; }
        catch (ArgumentOutOfRangeException) { return 0; }
    }

    /// <summary>
    /// Reads a folder on the calling thread, which must not be the window's: a server that is gone can take a minute
    /// to answer. Reports the content so far, sorted, after a short time and then ever more rarely.
    /// </summary>
    public static Listing Read(string folder, SortOrder order, Action<Listing>? soFar, CancellationToken stop,
        DiagnosticEvents? reports = null)
    {
        var entries = new List<FileEntry>(256);
        string? problem = null;
        var watch = Stopwatch.StartNew();
        var next = TimeSpan.FromMilliseconds(40);
        try
        {
            foreach (var entry in new FileSystemEnumerable<FileEntry>(folder, (ref FileSystemEntry e) =>
                new FileEntry(e.FileName.ToString(), e.IsDirectory ? 0 : e.Length, Written(ref e), e.Attributes)
                { Created = Created(ref e) }, Options))
            {
                stop.ThrowIfCancellationRequested();
                entries.Add(entry);
                if (soFar is null || watch.Elapsed < next) continue;
                soFar(Listing.Create(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(entries), order, false, folder: folder));
                next = watch.Elapsed * 2;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            problem = Problems.Explain(e);
            if (!stop.IsCancellationRequested) reports?.Report(DiagnosticStage.Browsing, e);
        }
        return Listing.Create(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(entries), order, problem is null, problem, folder);
    }
}

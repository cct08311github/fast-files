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

    /// <summary>
    /// Reads a folder on the calling thread, which must not be the window's: a server that is gone can take a minute
    /// to answer. Reports the content so far, sorted, after a short time and then ever more rarely.
    /// </summary>
    public static Listing Read(string folder, SortOrder order, Action<Listing>? soFar, CancellationToken stop)
    {
        var entries = new List<FileEntry>(256);
        string? problem = null;
        var watch = Stopwatch.StartNew();
        var next = TimeSpan.FromMilliseconds(40);
        try
        {
            foreach (var entry in new FileSystemEnumerable<FileEntry>(folder, (ref FileSystemEntry e) =>
                new FileEntry(e.FileName.ToString(), e.IsDirectory ? 0 : e.Length, e.LastWriteTimeUtc.UtcTicks, e.Attributes)
                { Created = e.CreationTimeUtc.UtcTicks }, Options))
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
        }
        return Listing.Create(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(entries), order, problem is null, problem, folder);
    }
}

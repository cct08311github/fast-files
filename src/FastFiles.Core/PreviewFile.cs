using FastFiles.Core.Operations;

namespace FastFiles.Core;

/// <summary>A snapshot of at most one page. It never owns an open handle.</summary>
public sealed record PreviewPage(long Offset, ReadOnlyMemory<byte> Bytes, ItemStamp? Stamp, string? Problem)
{
    internal static PreviewPage Failed(string why) => new(0, default, null, why);
}

/// <summary>Raw bytes of a single local file. No detection, decoding, document parser or shell handler.</summary>
public static class PreviewFile
{
    public const int PageSize = 256;
    public const long Limit = 200_000_000;
    public const string LocalOnly = "只能預覽本機磁碟上的一般檔案。";
    public const string Changed = "清單或檔案已變更，請重新整理後再選取。";
    public const string Unavailable = "無法確認或讀取這個檔案，未顯示內容。";

    public static bool LocalPath(string folder) =>
        folder.Length >= 3 && char.IsAsciiLetter(folder[0]) && folder[1] == ':' && folder[2] is '\\' or '/'
        && Launching.CanSendFolder(folder) && !folder.Replace('/', '\\').Contains(@"\\", StringComparison.Ordinal);

    internal static bool LocalVolume(ReadOnlySpan<char> device)
    {
        const string prefix = @"\Device\HarddiskVolume";
        return device.StartsWith(prefix, StringComparison.Ordinal) && device.Length > prefix.Length
            && !device[prefix.Length..].ContainsAnyExceptInRange('0', '9');
    }

    // Recall on open, recall on data access, and all reparse points, including placeholders.
    internal static bool Ordinary(FileAttributes attributes) =>
        (attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device
            | (FileAttributes)0x0004_0000 | (FileAttributes)0x0040_0000)) == 0;

    public static string? Refusal(FileEntry entry) => Refusal(entry, comparing: false);

    internal static string? Refusal(FileEntry entry, bool comparing)
    {
        if (entry.IsFolder) return "請選取一個檔案。";
        if (!Ordinary(entry.Attributes) || entry.Name is null || !SafeNames.IsReachable(entry.Name))
            return comparing ? "只能比對本機磁碟上的一般檔案。" : LocalOnly;
        if (!comparing && entry.Size > Limit) return "檔案超過 200 MB，無法預覽。";
        if (entry.Size < 0 || entry.Modified <= ItemStamp.Ticks(0) || entry.Created <= ItemStamp.Ticks(0))
            return comparing ? "無法確認檔案的大小或時間。" : Unavailable;
        return null;
    }

    internal static string? Check(Listing listing, FileEntry entry, CancellationToken stop, bool comparing = false)
    {
        stop.ThrowIfCancellationRequested();
        if (!listing.Complete || listing.Problem is not null || listing.Folder is null) return Changed;
        if (!LocalPath(listing.Folder)) return LocalOnly;
        if (Refusal(entry, comparing) is { } why) return why;
        // Run after the cursor has settled, off the UI thread. No name table for a one-file lookup.
        var found = false;
        foreach (ref readonly var other in listing.Entries)
        {
            stop.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(other.Name)) return Changed;
            if (!entry.Name.Equals(other.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found || other != entry) return Changed;
            found = true;
        }
        return found ? null : Changed;
    }

    internal static int Count(long length, long offset)
    {
        if (length is < 0 or > Limit) throw new ArgumentOutOfRangeException(nameof(length));
        if (offset < 0 || offset % PageSize != 0 || offset != 0 && offset >= length)
            throw new ArgumentOutOfRangeException(nameof(offset));
        return (int)Math.Min(PageSize, length - offset);
    }

    internal static bool Matches(FileEntry entry, ItemStamp stamp, ItemStamp? original) =>
        stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Links > 0 && stamp.ReparseTag == 0
        && Ordinary(stamp.Attributes) && !stamp.IsFolder && stamp.Size == entry.Size
        && stamp.Attributes == entry.Attributes && stamp.Changed > ItemStamp.Ticks(0)
        && stamp.Modified == entry.Modified && stamp.Created == entry.Created
        && (original is null || original == stamp);

    internal delegate bool ReadBytes(long offset, Span<byte> into, out int read);

    internal static bool Fill(long start, Span<byte> into, ReadBytes read, CancellationToken stop)
    {
        var at = 0;
        while (at < into.Length)
        {
            stop.ThrowIfCancellationRequested();
            if (!read(start + at, into[at..], out var got) || got <= 0 || got > into.Length - at) return false;
            at += got;
        }
        stop.ThrowIfCancellationRequested();
        return true;
    }

    /// <summary>Read a page, checking every later request against the stamp of the very first page.</summary>
    public static PreviewPage Read(Listing listing, FileEntry entry, long offset, ItemStamp? original, CancellationToken stop)
    {
        if (Check(listing, entry, stop) is { } problem) return PreviewPage.Failed(problem);
        if (!OperatingSystem.IsWindows()) return PreviewPage.Failed(LocalOnly);
        return ReadOnWindows(listing.Folder!, entry, offset, original, stop);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static PreviewPage ReadOnWindows(string folder, FileEntry entry, long offset, ItemStamp? original, CancellationToken stop)
    {
        try
        {
            return InReadMode(Native.RtlSetThreadPlaceholderCompatibilityMode,
                () => ReadLocal(folder, entry, offset, original, stop), PreviewPage.Failed(Unavailable));
        }
        catch (EntryPointNotFoundException) { return PreviewPage.Failed(Unavailable); }
    }

    // Enter, read and restore synchronously on the same worker. Never publish a result after a mode failure.
    // restoreFailed runs in finally. It must only set a flag and never throw or mask a pending exception.
    internal static T InReadMode<T>(Func<sbyte, sbyte> mode, Func<T> read, T unavailable, Action? restoreFailed = null)
    {
        const sbyte expose = 2;
        var previous = mode(expose);
        if (previous < 0) return unavailable;
        var restored = false;
        T value;
        try { value = read(); }
        finally
        {
            try { restored = mode(previous) == expose; }
            finally { if (!restored) restoreFailed?.Invoke(); }
        }
        return restored ? value : unavailable;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static PreviewPage ReadLocal(string folder, FileEntry entry, long offset, ItemStamp? original, CancellationToken stop)
    {
        if (offset != 0 && original is null) return PreviewPage.Failed(Changed);
        var bytes = new byte[Count(entry.Size, offset)];
        stop.ThrowIfCancellationRequested();
        using var file = WindowsFiles.OpenPreview(folder, entry.Name, out var path);
        if (file is null) return PreviewPage.Failed(Unavailable);
        if (WindowsFiles.ReadStamp(file, out var before) != 0 || !Matches(entry, before!, original)
            || !WindowsFiles.PreviewPathStillMatches(file, folder, entry.Name, path)) return PreviewPage.Failed(Changed);
        var keep = false;
        try
        {
            if (!Fill(offset, bytes, (long at, Span<byte> buffer, out int got) =>
                    WindowsFiles.Read(file, at, buffer, out got) == 0, stop)) return PreviewPage.Failed(Unavailable);
            if (WindowsFiles.ReadStamp(file, out var after) != 0 || !Matches(entry, after!, before)
                || !WindowsFiles.PreviewPathStillMatches(file, folder, entry.Name, path)) return PreviewPage.Failed(Changed);
            stop.ThrowIfCancellationRequested();
            keep = true;
            return new PreviewPage(offset, bytes, before, null);
        }
        finally { if (!keep) Array.Clear(bytes); }
    }
}

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.Core.Operations;

/// <summary>A possible run, identified only by its canonical file name. The time is a directory hint.</summary>
public sealed record JournalRun(Guid Id, DateTime? ModifiedUtc);

/// <summary>In directory order. Even a page with no matches may have a continuation.</summary>
public sealed record JournalRuns(IReadOnlyList<JournalRun> Runs, JournalProblem Problem);

/// <summary>Display text only. No path resolution, stamps, proof of an outcome or right to act on a name.</summary>
public sealed record JournalRow(Guid Operation, int Number, Guid Attempt, JournalStep Step, DateTime Utc,
    string SourceFolder, string SourceName, string TargetFolder, string TargetName, string? TempName,
    bool DidReplace, bool SameVolume, bool RetainsFolder, bool ContentsVerified)
{
    public bool ReplacementPlanned { get; init; }
    public override string ToString() => $"{Step} ({Number})";
}

/// <summary>
/// Unfinished is the reader's pending set at this boundary, including earlier pages. EarlierUnfinished
/// means there are also earlier attempts to inspect. A damaged or unavailable end is never a clean result.
/// </summary>
public sealed record JournalPage(IReadOnlyList<JournalRow> Records, IReadOnlyList<JournalRow> Unfinished,
    bool EarlierUnfinished, JournalProblem Problem);

/// <summary>
/// Consume one page at a time off the window thread. LimitReached means continue on the same enumerator.
/// Dispose it when leaving the view. Cancellation throws and never supplies a partial answer.
/// </summary>
public static class JournalBrowser
{
    internal const int PageSize = 64, ScanLimit = 512;
    private const int PageBytes = 1024 * 1024;

    public static IEnumerable<JournalRuns> Runs(CancellationToken stop = default) => Runs(null, stop);

    public static IEnumerable<JournalPage> ReadPages(Guid id, CancellationToken stop = default) =>
        ReadPages(null, id, stop);

    internal static IEnumerable<JournalPage> ReadPages(string? localData, Guid id, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        if (id == Guid.Empty)
        {
            yield return new([], [], false, JournalProblem.Unavailable);
            yield break;
        }
        foreach (var page in FileJournal.ReadPages(localData, id, stop, PageBytes, PageSize, PageSize))
        {
            var records = Show(page.Records, stop);
            var unfinished = Show(page.Unfinished, stop);
            stop.ThrowIfCancellationRequested();
            yield return new(records, unfinished, page.EarlierUnfinished, page.Problem);
        }
    }

    private static IReadOnlyList<JournalRow> Show(IReadOnlyList<JournalRecord> records, CancellationToken stop)
    {
        var rows = new List<JournalRow>(records.Count);
        foreach (var r in records)
        {
            stop.ThrowIfCancellationRequested();
            rows.Add(new(r.Operation, r.Number, r.Attempt, r.Step, r.Utc,
                Shown(r.SourceFolder.FinalPath), Shown(r.SourceName), Shown(r.TargetFolder.FinalPath),
                Shown(r.TargetName), r.TempName is null ? null : Shown(r.TempName),
                r.DidReplace, r.SameVolume, r.RetainsFolder, r.ContentsVerified)
                { ReplacementPlanned = r.Replaced is not null });
        }
        return rows.AsReadOnly();
    }

    private static string Shown(string text)
    {
        // FFJ1 preserves even unpaired UTF-16 units. Keep them visible without passing them to the renderer.
        var shown = SafeNames.Shown(text);
        if (SafeNames.IsWellFormedUtf16(shown)) return shown;
        var units = shown.ToCharArray();
        for (var i = 0; i < units.Length; i++)
        {
            if (char.IsSurrogatePair(shown, i)) i++;
            else if (char.IsSurrogate(units[i])) units[i] = '□';
        }
        return new string(units);
    }

    internal static IEnumerable<JournalRuns> Runs(string? localData, CancellationToken stop = default)
    {
        using var entries = Candidates(localData, stop).GetEnumerator();
        var more = false;
        do
        {
            var runs = new List<JournalRun>();
            JournalProblem problem;
            try
            {
                stop.ThrowIfCancellationRequested();
                // Count rejected entries too. Keep at most one candidate as lookahead.
                if (!more) more = entries.MoveNext();
                for (var seen = 0; more && seen < ScanLimit && runs.Count < PageSize; seen++)
                {
                    if (entries.Current is { } run) runs.Add(run);
                    stop.ThrowIfCancellationRequested();
                    more = entries.MoveNext();
                }
                problem = more ? JournalProblem.LimitReached : JournalProblem.None;
            }
            catch (InvalidDataException) { problem = JournalProblem.Damaged; }
            catch (Exception e) when (FileJournal.Unavailable(e)) { problem = JournalProblem.Unavailable; }
            stop.ThrowIfCancellationRequested();
            yield return new(runs.AsReadOnly(), problem);
            if (problem != JournalProblem.LimitReached) yield break;
        } while (more);
    }

    private static IEnumerable<JournalRun?> Candidates(string? localData, CancellationToken stop)
    {
        var folder = LocalStateFiles.Folder(localData ?? FileJournal.LocalData());
        if (OperatingSystem.IsWindows())
        {
            using var directory = LocalStateFiles.OpenListing(folder);
            var buffer = new long[4096 / sizeof(long)];
            var kind = Native.FileFullDirectoryRestartInfo;
            while (ReadDirectory(directory, buffer, kind))
            {
                var offset = 0;
                int next;
                do
                {
                    stop.ThrowIfCancellationRequested();
                    yield return FromEntry(MemoryMarshal.AsBytes(buffer.AsSpan())[offset..], out next);
                    offset += next;
                } while (next != 0);
                kind = Native.FileFullDirectoryInfo;
            }
            yield break;
        }

        // Only the internal test entry point can supply a directory on other hosts.
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            stop.ThrowIfCancellationRequested();
            yield return Candidate(entry.Name, entry.Attributes, out var id) ? new(id, entry.LastWriteTimeUtc) : null;
        }
    }

    private static bool Candidate(ReadOnlySpan<char> name, FileAttributes attributes, out Guid id)
    {
        id = default;
        const int prefix = 11, digits = 32, extension = 4;
        return name.Length == prefix + digits + extension && PreviewFile.Ordinary(attributes)
            && (attributes & FileAttributes.Directory) == 0
            && Guid.TryParseExact(name.Slice(prefix, digits), "N", out id) && id != Guid.Empty
            && name.SequenceEqual(FileJournal.Name(id));
    }

    internal static JournalRun? FromEntry(ReadOnlySpan<byte> entry, out int next)
    {
        if (!DirectoryEntries.TryEntry(entry, out var bytes, out next)) throw new InvalidDataException();
        var name = MemoryMarshal.Cast<byte, char>(entry.Slice(DirectoryEntries.NameOffset, bytes));
        var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]);
        if (!Candidate(name, attributes, out var id)) return null;
        var ticks = ItemStamp.Ticks(BinaryPrimitives.ReadInt64LittleEndian(entry[24..]));
        return new(id, ticks > ItemStamp.Ticks(0) ? new DateTime(ticks, DateTimeKind.Utc) : null);
    }

    [SupportedOSPlatform("windows")]
    private static unsafe bool ReadDirectory(SafeFileHandle directory, long[] buffer, int kind)
    {
        Array.Clear(buffer);
        fixed (long* start = buffer)
        {
            if (Native.GetFileInformationByHandleEx(directory, kind, start, (uint)(buffer.Length * sizeof(long)))) return true;
            const int noMoreFiles = 18;
            if (Marshal.GetLastPInvokeError() == noMoreFiles) return false;
            throw new IOException();
        }
    }
}

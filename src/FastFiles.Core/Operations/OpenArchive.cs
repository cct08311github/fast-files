using System.Text;
using FastFiles.Core.Archives;

namespace FastFiles.Core.Operations;

/// <summary>The internet mark of an archive. NotKept: the volume surely has no named streams.</summary>
internal enum ZoneState { None, Marked, NotKept }

/// <summary>
/// An archive held open until disposed, so that nobody can write to it or delete it: what is shown and what is
/// unpacked are the same bytes.
/// </summary>
internal sealed class HeldArchive(FolderRef folder, string name, ItemStamp stamp, ZipReader reader, ZoneState zone,
    int zoneId, IHeld item, Stream content) : IDisposable
{
    private readonly Lock _gate = new();
    private bool _busy, _disposed;

    public FolderRef Folder => folder;
    internal IHeld Item => item;
    public string Name => name;
    public ItemStamp Stamp => stamp;
    public ZipReader Reader => reader;
    public ZoneState Zone => zone;
    public int ZoneId => zoneId;
    public bool Disposed { get { lock (_gate) return _disposed; } }

    // The reader is not to be used twice at once, nor again from what it calls.
    internal void Enter()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_busy) throw new InvalidOperationException("The archive is being unpacked.");
            _busy = true;
        }
    }

    internal void Leave()
    {
        lock (_gate)
        {
            _busy = false;
            if (!_disposed) return;
        }
        Release();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // A running extraction owns both handles until its finally calls Leave.
            if (_busy) return;
        }
        Release();
    }

    private void Release()
    {
        try { content.Dispose(); }
        finally { item.Dispose(); }
    }
}

internal sealed record ArchiveOpening(HeldArchive? Archive, Reason Reason, int WindowsError, ZipProblem Problem);

public sealed partial class FileOperations
{
    private const string ZoneStream = ":Zone.Identifier:$DATA";
    private const int LargestZone = 4096, InternetZone = 3, RestrictedZone = 4;

    internal ArchiveOpening OpenArchive(Selection one, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(one);
        IHeld? item = null;
        Stream? content = null;
        HeldArchive? opened = null;
        var name = "";
        var onServer = false;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_drop, one.Drop)) throw Refuse(Reason.NotSupported);
            if (one.Items.Count != 1) throw Refuse(Reason.NothingSelected);
            var listed = one.Items[0];
            name = listed.Name;
            if ((listed.Attributes & OnlineOnly) != 0) throw Refuse(Reason.OnlineOnly);
            FolderRef about;
            ItemStamp stamp;
            ZoneState zone;
            int zoneId;
            using (var folder = HoldSource(one.Folder))
            {
                (about, onServer) = (folder.Ref, folder.OnServer);
                (item, stamp) = Chosen(folder, listed, Use.Read, checkCreation: true);
                if (stamp.IsLink || !stamp.IsOrdinary) throw Refuse(Reason.UnsupportedLink);
                if (stamp.IsFolder) throw Refuse(Reason.NotSupported);
                StillLocal(stamp);
                using var sourceZone = ReadZone(item, onServer);
                (zone, zoneId) = (sourceZone.State, sourceZone.Id);
            }
            var error = _files.OpenContent(item, "", pastCache: false, noWriters: true, out var bytes);
            if (!error.Ok) throw Fail(error, name, onServer);
            content = new BufferedStream(new ContentStream(bytes!, stamp.Size), 65536);
            // Check the original handle again before trusting its size for the new reader.
            stop.ThrowIfCancellationRequested();
            var current = Read(item, name, onServer);
            if (current != stamp || current.Id.OnServer != stamp.Id.OnServer) throw Refuse(Reason.SourceChanged);
            var reader = ZipReader.Open(content, TimeZoneInfo.Local, stop);
            opened = new HeldArchive(about, name, stamp, reader, zone, zoneId, item, content);
            return new(opened, Reason.None, 0, ZipProblem.None);
        }
        catch (Halt halt) { return new(null, halt.Reason, halt.Code, ZipProblem.None); }
        catch (ZipException e) { return new(null, Reason.None, 0, e.Problem); }
        catch (ArchiveIoException e) { return new(null, Why(e.Error, name, onServer), e.Error.Code, ZipProblem.None); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            _reports?.Report(DiagnosticStage.Planning, e);
            return new(null, Reason.SystemError, e.HResult, ZipProblem.None);
        }
        finally
        {
            if (opened is null)
            {
                try { content?.Dispose(); }
                finally { item?.Dispose(); }
            }
        }
    }

    // A separate stream has its own sharing rules. The file handle alone cannot exclude its writers.
    private readonly record struct ZoneReading(ZoneState State, int Id, IContent? Reader = null) : IDisposable
    {
        public void Dispose() => Reader?.Dispose();
    }

    private ZoneReading CheckSourceZone(HeldArchive archive)
    {
        var current = ReadZone(archive.Item, archive.Folder.Id.OnServer);
        if (current.State == archive.Zone && current.Id == archive.ZoneId) return current;
        current.Dispose();
        throw Refuse(Reason.SourceChanged);
    }

    // Query the volume of the open file itself. Its old path may no longer reach the same folder.
    private ZoneReading ReadZone(IHeld item, bool onServer)
    {
        var error = _files.KeepsStreams(item, out var keeps);
        if (!error.Ok) throw Fail(error, "", onServer);
        if (!keeps) return new(ZoneState.NotKept, 0);
        error = _files.Streams(item, out var streams);
        if (!error.Ok) throw Fail(error, "", onServer);
        foreach (var stream in streams)
        {
            if (!stream.Name.Equals(ZoneStream, StringComparison.OrdinalIgnoreCase)) continue;
            error = _files.OpenContent(item, stream.Name, pastCache: false, noWriters: true, out var content);
            if (!error.Ok) throw Fail(error, "", onServer);
            if (content is null) throw Refuse(Reason.CannotKeepStreams);
            try
            {
                if (stream.Size is < 0 or > LargestZone) return new(ZoneState.Marked, RestrictedZone, content);
                var bytes = new byte[LargestZone + 1];
                var total = 0;
                while (total < bytes.Length)
                {
                    error = content.Read(total, bytes.AsSpan(total), out var read);
                    if (!error.Ok) throw Fail(error, "", onServer);
                    if (read == 0) break;
                    total += read;
                }
                var id = total == stream.Size ? ParseZone(bytes.AsSpan(0, total)) : RestrictedZone;
                return new(ZoneState.Marked, id, content);
            }
            catch
            {
                content.Dispose();
                throw;
            }
        }
        return new(ZoneState.None, 0);
    }

    /// <summary>Keep an unambiguous zone. An unreadable mark must not lower the restriction on a file.</summary>
    internal static int ParseZone(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > LargestZone) return RestrictedZone;
        string text;
        try
        {
            text = bytes is [0xFF, 0xFE, ..]
                ? new UnicodeEncoding(false, false, throwOnInvalidBytes: true).GetString(bytes[2..])
                : new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..] : bytes);
        }
        catch (ArgumentException) { return RestrictedZone; }
        if (text.Contains('\0')) return RestrictedZone;
        int? zone = null;
        var inside = false;
        var sections = 0;
        foreach (var whole in text.Split('\r', '\n'))
        {
            var line = whole.Trim(' ', '\t');
            if (line.StartsWith('['))
            {
                inside = line.Equals("[ZoneTransfer]", StringComparison.OrdinalIgnoreCase);
                if (inside && ++sections > 1) return RestrictedZone;
                continue;
            }
            var equals = line.IndexOf('=');
            if (!inside || equals < 0 || !line.AsSpan(0, equals).TrimEnd(" \t").Equals("ZoneId", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = line.AsSpan(equals + 1).Trim(" \t");
            if (zone is not null || value is not [>= '0' and <= '4']) return RestrictedZone;
            zone = value[0] - '0';
        }
        return zone ?? RestrictedZone;
    }
}

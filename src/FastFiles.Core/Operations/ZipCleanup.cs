using System.Security.Cryptography;
using System.Text;
using FastFiles.Core.Archives;

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private static byte[] ZipMark(int zone) => Encoding.ASCII.GetBytes($"[ZoneTransfer]\r\nZoneId={zone}\r\n");

    // A missing capability affects one file. Cancellation, loss of the connection or a full disk stops the run.
    private static Halt ZipMarkFailure(FsError error) => error.Kind switch
    {
        FsKind.Cancelled => new(Outcome.Cancelled, Reason.Cancelled, error.Code),
        FsKind.ConnectionLost or FsKind.DiskFull => new(Outcome.Failed, Why(error, "", false), error.Code),
        _ => new(Outcome.Failed, Reason.CannotKeepStreams, error.Code),
    };

    // We always create this exact spelling. A change in case on an output is not ours to discard.
    private static bool ExpectedZipStreams(IReadOnlyList<NamedStream> streams, byte[]? mark) => mark is null
        ? streams.Count == 0 : streams is [{ Name: ZoneStream } one] && one.Size == mark.Length;

    // A failed read is different from a mark that we have proved to be wrong.
    private static Halt ZipStreamFailure(FsError error) => error.Kind switch
    {
        FsKind.InUse => new(Outcome.Failed, Reason.InUse, error.Code),
        FsKind.Cancelled => new(Outcome.Cancelled, Reason.Cancelled, error.Code),
        _ => new(Outcome.Failed, Reason.CannotKeepStreams, error.Code),
    };

    // Called while the verified mark, if any, is still held against writes.
    private void CheckZipStreams(IHeld file, byte[]? mark)
    {
        var streams = _files.Streams(file, out var names);
        if (!streams.Ok || !ExpectedZipStreams(names, mark))
            throw ZipStreamFailure(streams);
    }

    private static bool AtZipEnd(IContent stream, long length)
    {
        var error = stream.CheckHandle(out var size);
        if (!error.Ok) throw ZipStreamFailure(error);
        if (size != length) return false;
        error = stream.Read(length, stackalloc byte[1], out var read);
        if (!error.Ok) throw ZipStreamFailure(error);
        return read == 0;
    }

    // Keep the checked stream open through the decision. Its reader permits rename but excludes writers.
    private ContentStream? HoldZipMark(IHeld file, byte[]? mark)
    {
        if (mark is null) return null;
        var error = _files.OpenContent(file, ZoneStream, false, true, out var zone);
        if (!error.Ok || zone is null) throw ZipStreamFailure(error);
        var reader = new ContentStream(zone, mark.Length);
        try
        {
            Span<byte> actual = stackalloc byte[mark.Length];
            reader.ReadExactly(actual);
            if (!actual.SequenceEqual(mark) || !AtZipEnd(zone, mark.Length))
                throw new Halt(Outcome.Failed, Reason.CannotKeepStreams);
            return reader;
        }
        catch (ArchiveIoException e)
        {
            reader.Dispose();
            throw ZipStreamFailure(e.Error);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    // Until the writer closes, it excludes other writers of the main stream only. A closed output also
    // needs the original stamp and digest. A cleanup failure must never replace the reason for stopping.
    private FsError RemoveZipOutput(IHeld file, byte[]? mark, (ItemStamp Stamp, byte[] Digest)? closed = null,
        bool markUncertain = false)
    {
        var keep = new FsError(FsKind.ProofLost);
        try
        {
            if (!Ours() || !_files.Streams(file, out var names).Ok) return keep;
            // A lost reply to creating a mark can mean that it never arrived. A name collision, on the
            // other hand, gives us no ownership of that stream, even if its bytes look just like ours.
            if (markUncertain && names.Count == 0) mark = null;
            if (!ExpectedZipStreams(names, mark)) return keep;

            IContent? data = null;
            if (closed is not null && (!_files.OpenContent(file, "", false, true, out data).Ok || data is null))
                return keep;
            using var main = data is null ? null : new ContentStream(data, closed!.Value.Stamp.Size);
            if (closed is { } was && (!SHA256.HashData(main!).AsSpan().SequenceEqual(was.Digest)
                || !AtZipEnd(data!, was.Stamp.Size))) return keep;

            using var reader = HoldZipMark(file, mark);

            // Keep all readers until after the decision. Each shares delete but excludes writes to its stream.
            if (!Ours() || !_files.Streams(file, out names).Ok || !ExpectedZipStreams(names, mark)) return keep;
            return _files.Delete(file);
        }
        catch (Exception) { return keep; }

        bool Ours() => file.KeepsWritersOut && _files.Stamp(file, out var now).Ok
            && now is { Id.OnServer: false, Id.IsKnown: true, IsFolder: false, Links: 1, ReparseTag: 0 }
            && PreviewFile.Ordinary(now.Attributes) && (closed is null || now == closed.Value.Stamp);
    }
}

using System.Text;
using FastFiles.Core.Archives;

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private static byte[] ZipMark(int zone) => Encoding.ASCII.GetBytes($"[ZoneTransfer]\r\nZoneId={zone}\r\n");

    // A failed mark stops the run before we write any of the file's content.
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
    private static Halt ZipStreamFailure(FsError error) => error.Kind == FsKind.InUse
        ? new(Outcome.Failed, Reason.InUse, error.Code) : ZipMarkFailure(error);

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
}

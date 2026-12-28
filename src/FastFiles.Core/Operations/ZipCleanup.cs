using System.Security.Cryptography;
using System.Text;
using FastFiles.Core.Archives;

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private static byte[] ZipMark(int zone) => Encoding.ASCII.GetBytes($"[ZoneTransfer]\r\nZoneId={zone}\r\n");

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
            if (!Expected(names)) return keep;

            IContent? data = null;
            if (closed is not null && (!_files.OpenContent(file, "", false, true, out data).Ok || data is null))
                return keep;
            using var main = data is null ? null : new ContentStream(data, closed!.Value.Stamp.Size);
            if (closed is { } was && (!SHA256.HashData(main!).AsSpan().SequenceEqual(was.Digest)
                || !AtEnd(data!, was.Stamp.Size))) return keep;

            IContent? zone = null;
            if (mark is not null && (!_files.OpenContent(file, ZoneStream, false, true, out zone).Ok || zone is null))
                return keep;
            using var reader = zone is null ? null : new ContentStream(zone, mark!.Length);
            if (mark is not null)
            {
                Span<byte> actual = stackalloc byte[mark.Length];
                reader!.ReadExactly(actual);
                if (!actual.SequenceEqual(mark) || !AtEnd(zone!, mark.Length)) return keep;
            }

            // Keep all readers until after the decision. Each shares delete but excludes writes to its stream.
            if (!Ours() || !_files.Streams(file, out names).Ok || !Expected(names)) return keep;
            return _files.Delete(file);
        }
        catch (Exception) { return keep; }

        bool Ours() => file.KeepsWritersOut && _files.Stamp(file, out var now).Ok
            && now is { Id.OnServer: false, Id.IsKnown: true, IsFolder: false, Links: 1, ReparseTag: 0 }
            && PreviewFile.Ordinary(now.Attributes) && (closed is null || now == closed.Value.Stamp);
        bool Expected(IReadOnlyList<NamedStream> streams) => mark is null
            ? streams.Count == 0 : streams is [{ Name: ZoneStream } one] && one.Size == mark.Length;
        static bool AtEnd(IContent stream, long length) =>
            stream.CheckHandle(out var size).Ok && size == length
            && stream.Read(length, stackalloc byte[1], out var read).Ok && read == 0;
    }
}

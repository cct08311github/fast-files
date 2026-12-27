using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FastFiles.Core.Operations;

/// <summary>
/// A successful check transfers the copy to the proof. The caller keeps the source open and must use the same
/// two handles for the final check. The only stronger proof, which permits removal, requires a byte comparison.
/// </summary>
internal class ReplaceProof : IDisposable
{
    private readonly IFileSystem _files;
    private readonly IHeld _source, _copy;
    private readonly int _sourceVersion, _copyVersion;
    private readonly ItemStamp _before, _made;
    private readonly NamedStream[] _streams;
    private readonly List<(IContent Stream, long Size)> _held;
    private readonly CancellationToken _stop;
    private const int Active = 0, Retired = 1, Disposed = 2;
    private int _state;

    private ReplaceProof(IFileSystem files, IHeld source, ItemStamp before, IHeld copy, ItemStamp made,
        NamedStream[] streams, List<(IContent Stream, long Size)> held, CancellationToken stop, (int, int) versions)
    {
        (_files, _source, _before, _copy, _made) = (files, source, before, copy, made);
        (_streams, _held, _stop) = (streams, held, stop);
        (_sourceVersion, _copyVersion) = versions;
    }

    // A stamp, even one with a known ID, cannot attest to holding either file continuously.
    public bool IsFor(IHeld source, IHeld copy)
    {
        if (!ReferenceEquals(source, _source) || !ReferenceEquals(copy, _copy) || Volatile.Read(ref _state) != Active)
            return false;
        try
        {
            if (SameVersion() && Recheck() == Reason.None && SameVersion())
                return Volatile.Read(ref _state) == Active;
        }
        catch (Exception) { /* A failed query breaks continuity too. */ }
        // A later answer cannot tell us what happened while the pair was in doubt.
        Interlocked.CompareExchange(ref _state, Retired, Active);
        return false;
    }

    private bool SameVersion() => _source.ComparisonVersion == _sourceVersion && _copy.ComparisonVersion == _copyVersion;

    // Retirement alone does not mean all stream handles were successfully closed.
    internal bool Released { get; private set; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, Disposed) == Disposed) return;
        foreach (var held in _held) held.Stream.Dispose();
        _copy.Dispose();
        Released = true;
    }

    // A stream may be added even while all the old ones are held. Check both lists, including sizes, immediately
    // before use. Even with an ID, a new change time requires another check of the contents.
    private Reason Recheck()
    {
        if (_stop.IsCancellationRequested) return Reason.Cancelled;
        if (!_source.KeepsWritersOut || !_copy.KeepsWritersOut) return Reason.InUse;
        // A long list of open streams may take many queries. Check the file stamps and both stream
        // lists after those queries, ending with the source. These reads do not make deletion atomic.
        foreach (var (stream, size) in _held)
        {
            if (_stop.IsCancellationRequested) return Reason.Cancelled;
            var error = stream.CheckHandle(out var actual);
            if (!error.Ok) return Of(error);
            if (actual != size) return Reason.ContentsDiffer;
        }
        if (_stop.IsCancellationRequested) return Reason.Cancelled;
        var why = Check(_copy, _made, Reason.ContentsDiffer);
        if (why == Reason.None) why = Check(_source, _before, Reason.SourceChanged);
        if (!_source.KeepsWritersOut || !_copy.KeepsWritersOut) return Reason.InUse;
        return _stop.IsCancellationRequested ? Reason.Cancelled : why;
    }

    private Reason Check(IHeld item, ItemStamp expected, Reason changed)
    {
        var error = _files.Stamp(item, out var now);
        if (!error.Ok) return Of(error);
        if (!FileOperations.Unchanged(now!, expected) || now!.Changed != expected.Changed
            || now.Id.OnServer != expected.Id.OnServer || now.Size != _before.Size) return changed;
        error = _files.Streams(item, out var streams);
        if (!error.Ok) return Of(error);
        return SameStreams(_streams, streams) ? Reason.None : changed;
    }

    /// <summary>
    /// Only local NTFS can replace without comparing. Hold both sets of named streams against writers too.
    /// A failure leaves the copy with the caller.
    /// </summary>
    public static ReplaceProof? WithoutComparing(IFileSystem files, IHeld source, ItemStamp before, IHeld copy,
        CancellationToken stop)
    {
        if (stop.IsCancellationRequested || !before.Id.IsKnown || before.Id.OnServer || ReferenceEquals(source, copy)) return null;
        var held = new List<(IContent Stream, long Size)>();
        ReplaceProof? proof = null;
        try
        {
            var versions = (source.ComparisonVersion, copy.ComparisonVersion);
            if (!source.KeepsWritersOut || !copy.KeepsWritersOut) return null;
            if (!files.Stamp(copy, out var made).Ok || !made!.Id.IsKnown || before.Id.MayBeSameAs(made.Id)) return null;
            if (!files.FileSystem(source, out var name).Ok || !name.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!files.Streams(source, out var streams).Ok) return null;
            var names = Sorted(streams);
            foreach (var stream in names)
            {
                if (stop.IsCancellationRequested) return null;
                if (!files.OpenContent(source, stream.Name, false, true, out var first).Ok) return null;
                held.Add((first!, stream.Size));
                if (!files.OpenContent(copy, stream.Name, false, true, out var second).Ok) return null;
                held.Add((second!, stream.Size));
            }
            var candidate = new ReplaceProof(files, source, before, copy, made, names, held, stop, versions);
            if (candidate.Recheck() != Reason.None || versions != (source.ComparisonVersion, copy.ComparisonVersion))
                return null;
            return proof = candidate;
        }
        catch (Exception) { return null; }
        finally
        {
            if (proof is null)
                foreach (var content in held) content.Stream.Dispose();
        }
    }

    internal static NamedStream[] Sorted(IReadOnlyList<NamedStream> streams) =>
        streams.Count == 0 ? [] : streams.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();

    private static bool SameStreams(NamedStream[] names, IReadOnlyList<NamedStream> other) =>
        names.Length == other.Count && names.AsSpan().SequenceEqual(Sorted(other));

    private static Reason Of(FsError error) => error.Kind switch
    {
        FsKind.ConnectionLost => Reason.ConnectionLost,
        FsKind.InUse => Reason.InUse,
        _ => Reason.SystemError,
    };

    /// <summary>Only a byte-for-byte comparison of all streams can give this proof.</summary>
    internal sealed class RemovalProof : ReplaceProof
    {
        private const int Chunk = 1 << 20, Sector = 4096;
        // Only for a later in-memory undo. Never a substitute for comparing both live files.
        internal ImmutableArray<byte> ComparedDigest { get; private init; }

        private RemovalProof(IFileSystem files, IHeld source, ItemStamp before, IHeld copy, ItemStamp made,
            NamedStream[] streams, List<(IContent Stream, long Size)> held, CancellationToken stop, (int, int) versions)
            : base(files, source, before, copy, made, streams, held, stop, versions) { }

        /// <summary>
        /// Reads the source a second time and compares it byte by byte with the flushed copy, named streams too. A file on a
        /// server is read past the cache of this computer, which only knows what was read or sent; one here through it, which
        /// shows the same pages as a mapping. Then identity, size, times and the list of streams of both are looked at again.
        /// Gives a proof only when all of it holds; every failure and doubt gives the reason instead, and then the source and
        /// any file in the way stay. Named streams of both stay held until the proof is disposed; on success the proof also
        /// takes over the copy handle, which lets nobody else write.
        /// </summary>
        /// <param name="streamsKept">A copy that loses a stream is never proof for removing the source.</param>
        /// <param name="so">Where the run stands; the bytes compared are added to it and reported.</param>
        public static (RemovalProof? Proof, Reason Why) Compare(IFileSystem files, IHeld source, ItemStamp before, IHeld copy,
            bool streamsKept, OperationProgress so, IProgress<OperationProgress>? progress, CancellationToken stop,
            TimeProvider? clock = null, bool rememberContents = false)
        {
            var held = new List<(IContent Stream, long Size)>();
            RemovalProof? proof = null;
            try
            {
                var versions = (source.ComparisonVersion, copy.ComparisonVersion);
                using var reports = new OperationReports(progress, clock ?? TimeProvider.System, stop, so);
                if (stop.IsCancellationRequested) return (null, Reason.Cancelled);
                var error = files.Stamp(copy, out var made);
                if (!error.Ok) return (null, Of(error));
                // A file compared with itself is always equal, and would be removed with its "copy".
                if (!before.Id.IsKnown || !made!.Id.IsKnown) return (null, Reason.UnknownIdentity);
                if (before.Id.MayBeSameAs(made.Id) || ReferenceEquals(source, copy)) return (null, Reason.SameFile);
                if (!source.KeepsWritersOut || !copy.KeepsWritersOut) return (null, Reason.InUse);
                error = files.Streams(source, out var expected);
                if (!error.Ok) return (null, Of(error));
                error = files.Streams(copy, out var found);
                if (!error.Ok) return (null, Of(error));
                if (!streamsKept && expected.Count != 0) return (null, Reason.CannotKeepStreams);
                var names = Sorted(expected);
                if (!SameStreams(names, found)) return (null, Reason.ContentsDiffer);

                // Boundaries are fixed by the separately checked main length and sorted name/size list.
                using var digest = rememberContents ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
                long compared = 0;
                void Count(int bytes)
                {
                    compared += bytes;
                    reports.Report(so with { Bytes = so.Bytes + compared, Phase = OperationPhase.Comparing });
                }

                Reason Stream(string name, long size)
                {
                    if (stop.IsCancellationRequested) return Reason.Cancelled;
                    var opened = files.OpenContent(source, name, before.Id.OnServer, true, out var first);
                    if (!opened.Ok) return Of(opened);
                    held.Add((first!, size));
                    // The caller's handle has the content of the copy open for writing, so only a named stream is held here.
                    opened = files.OpenContent(copy, name, made.Id.OnServer, name.Length > 0, out var second);
                    if (!opened.Ok) return Of(opened);
                    if (name.Length > 0) held.Add((second!, size));
                    try
                    {
                        return SameBytes(first!, second!, size, before.Id.OnServer, made.Id.OnServer, Count, stop, digest);
                    }
                    finally
                    {
                        if (name.Length == 0) second!.Dispose();
                    }
                }

                var why = Stream("", before.Size);
                foreach (var stream in names)
                    if (why == Reason.None) why = Stream(stream.Name, stream.Size);
                if (why != Reason.None) return (null, why);

                if (versions != (source.ComparisonVersion, copy.ComparisonVersion)) return (null, Reason.VerificationLost);
                var candidate = new RemovalProof(files, source, before, copy, made, names, held, stop, versions)
                {
                    ComparedDigest = digest is null ? default : ImmutableArray.Create(digest.GetHashAndReset()),
                };
                why = candidate.Recheck();
                if (why != Reason.None) return (null, why);
                if (!candidate.SameVersion()) return (null, Reason.VerificationLost);
                return (proof = candidate, Reason.None);
            }
            catch (Exception) { return (null, Reason.SystemError); }
            finally
            {
                if (proof is null)
                    foreach (var content in held) content.Stream.Dispose();
            }
        }

        private static Reason SameBytes(IContent first, IContent second, long size, bool firstPast, bool secondPast,
            Action<int> count, CancellationToken stop, IncrementalHash? digest)
        {
            if (size < 0) return Reason.ContentsDiffer;
            var length = size >= Chunk ? Chunk : Math.Max(Sector, ((int)size + Sector - 1) / Sector * Sector);
            var one = Aligned(length);
            var other = Aligned(length);
            for (long at = 0; at < size;)
            {
                if (stop.IsCancellationRequested) return Reason.Cancelled;
                var want = (int)Math.Min(size - at, length);
                var error = Fill(first, at, one, want, firstPast, out var read);
                if (!error.Ok) return Of(error);
                error = Fill(second, at, other, want, secondPast, out var found);
                if (!error.Ok) return Of(error);
                if (read != want || found != want) return Reason.ContentsDiffer;
                if (!one.Span[..want].SequenceEqual(other.Span[..want])) return Reason.ContentsDiffer;
                digest?.AppendData(one.Span[..want]);
                at += want;
                count(want);
            }
            if (stop.IsCancellationRequested) return Reason.Cancelled;
            var end = End(first, size, one, firstPast);
            return end == Reason.None ? End(second, size, other, secondPast) : end;
        }

        // A full block or a short read that supplied exactly the expected bytes says nothing about what follows.
        // Past the cache, start on the last sector boundary. An aligned or empty stream must give zero bytes.
        private static Reason End(IContent content, long size, Memory<byte> buffer, bool past)
        {
            var tail = past ? size % Sector : 0;
            var error = content.Read(size - tail, buffer.Span[..Sector], out var read);
            if (!error.Ok) return Of(error);
            if (read != tail) return Reason.ContentsDiffer;
            // A short, unbuffered read may happen to stop exactly at the expected end. Check the length
            // on the very stream we read, independently of the file's list of streams.
            if (tail == 0) return Reason.None;
            error = content.CheckHandle(out var actual);
            if (!error.Ok) return Of(error);
            return actual == size ? Reason.None : Reason.ContentsDiffer;
        }

        // A read may give less than was asked. Past the cache the next one has to start on a sector again, so what lies
        // between is read once more; a read that brings nothing new ends it, and the block counts as too short.
        private static FsError Fill(IContent content, long at, Memory<byte> into, int want, bool past, out int got)
        {
            got = 0;
            while (got < want)
            {
                var from = past ? got / Sector * Sector : got;
                var error = content.Read(at + from, into.Span[from..], out var read);
                if (!error.Ok) return error;
                if (from + read <= got) break;
                got = from + read;
            }
            return default;
        }

        // Reading past the cache takes only a buffer whose address is a multiple of the sector size.
        private static Memory<byte> Aligned(int length)
        {
            var all = GC.AllocateUninitializedArray<byte>(length + Sector, pinned: true);
            var skip = (int)(-Marshal.UnsafeAddrOfPinnedArrayElement(all, 0) & (Sector - 1));
            return all.AsMemory(skip, length);
        }
    }
}

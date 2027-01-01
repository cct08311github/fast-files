using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static FastFiles.Core.Operations.ReplaceProof;

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private static void CheckReplacementStreamName(string name, HashSet<string> names)
    {
        if (name.Length <= 7 || name[0] != ':' || !name.EndsWith(":$DATA", StringComparison.Ordinal)
            || !SafeNames.IsOneName(name[1..^6]) || !SafeNames.IsWellFormedUtf16(name) || !names.Add(name))
            throw Refuse(Reason.CannotKeepStreams);
    }

    // The main guard does not keep writers out of a named stream. Hold every stream we have
    // read until the plan is ready or the operation is ready to release the old file for rename.
    private sealed class OldContents(IFileSystem files, IHeld guard, string name, ItemStamp old,
        IReadOnlyList<NamedStream> streams, CancellationToken stop) : IDisposable
    {
        private readonly List<(IContent Stream, long Size)> _held = new(streams.Count + 1);

        public ImmutableArray<byte> Digest()
        {
            CheckStop();
            var past = old.Id.OnServer;
            var buffer = RemovalProof.ReadBuffer(TransferSize(old.Size, streams));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Append("", old.Size);
            foreach (var stream in Sorted(streams)) Append(stream.Name, stream.Size);
            CheckHeld();
            return ImmutableArray.Create(hash.GetHashAndReset());

            void Append(string stream, long size)
            {
                CheckStop();
                // A sync row retains only this digest. Include boundaries and exact UTF-16 names,
                // so even a new empty stream or moving bytes between streams changes the input.
                Span<byte> header = stackalloc byte[12];
                BinaryPrimitives.WriteInt32LittleEndian(header, stream.Length);
                BinaryPrimitives.WriteInt64LittleEndian(header[4..], size);
                hash.AppendData(header);
                hash.AppendData(MemoryMarshal.AsBytes(stream.AsSpan()));
                var opened = files.OpenContent(guard, stream, past, noWriters: true, out var content);
                if (content is not null) _held.Add((content, size));
                Check(opened);
                if (content is null) throw Refuse(Reason.TargetChanged);
                for (long at = 0; at < size;)
                {
                    var want = (int)Math.Min(size - at, buffer.Length);
                    Check(RemovalProof.Fill(content, at, buffer, want, past, out var read, stop));
                    if (read != want) throw Refuse(Reason.TargetChanged);
                    hash.AppendData(buffer.Span[..want]);
                    at += want;
                }
                CheckStop();
                Check(RemovalProof.CheckEnd(content, size, buffer, past, out var complete));
                if (!complete) throw Refuse(Reason.TargetChanged);
            }
        }

        public void CheckHeld()
        {
            CheckStop();
            foreach (var (stream, size) in _held)
            {
                Check(stream.CheckHandle(out var actual));
                if (actual != size) throw Refuse(Reason.TargetChanged);
            }
        }

        private void Check(FsError error)
        {
            CheckStop();
            if (error.Kind == FsKind.Cancelled) throw new Halt(Outcome.Cancelled, Reason.Cancelled, error.Code);
            if (!error.Ok) throw Fail(error, name, old.Id.OnServer, Reason.TargetChanged);
        }

        private void CheckStop()
        {
            if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
        }

        public void Dispose()
        {
            foreach (var (stream, _) in _held) stream.Dispose();
            _held.Clear();
        }
    }
}

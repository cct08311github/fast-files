using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FastFiles.Core.Operations;

public enum JournalProblem { None, Unavailable, Damaged, LimitReached }

/// <summary>
/// Untrusted history, only for display. Show names through SafeNames.Shown. A missing last step calls for inspection,
/// never a retry, cleanup or undo. A problem means only the prefix up to that point could be read.
/// </summary>
public sealed record JournalHistory(IReadOnlyList<JournalRecord> Records, IReadOnlyList<JournalRecord> Unfinished,
    JournalProblem Problem)
{
    /// <summary>Earlier pages had more unresolved attempts than can be carried. Inspect those pages too.</summary>
    public bool EarlierUnfinished { get; init; }
}

/// <summary>
/// One new file per run, beside the user's settings. Contains exact paths, names and stamps, never file contents.
/// Keep the original handle throughout. No existing journal is changed or removed, even when it cannot be read.
/// </summary>
public sealed class FileJournal : IOperationJournal, IDisposable
{
    private const int MostUnits = 32_767, MostFrame = 5 * MostUnits * 2 + 512, Digest = SHA256.HashSizeInBytes;
    private const int PageBytes = 32 * 1024 * 1024, PageRecords = 65_536;
    private readonly Lock _gate = new();
    private readonly FileStream _output;
    private long _next;
    private bool _failed, _disposed;

    public Guid Id { get; }

    /// <summary>The current user's private FastFiles settings folder on a local Windows volume.</summary>
    public FileJournal() : this(LocalData(), Guid.NewGuid(), prepareFolder: true) { }

    internal static string LocalData() => OperatingSystem.IsWindows()
        ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify)
        : throw new PlatformNotSupportedException();

    // Isolated test folders and streams are not public destinations.
    internal FileJournal(string localData) : this(localData, Guid.NewGuid()) { }

    internal FileJournal(string localData, Guid id, bool prepareFolder = false)
        : this(id, Open(localData, id, create: true, prepareFolder)) { }

    internal FileJournal(Guid id, FileStream output)
    {
        Id = id;
        _output = output;
        try
        {
            if (_output.Position != 0 || _output.Length != 0) throw new IOException();
            LocalStateFiles.CheckOutput(_output);
            _output.Write("FFJ1"u8);
            _output.Write(id.ToByteArray());
            _output.Flush(flushToDisk: true);
        }
        catch
        {
            _output.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _output.Dispose();
        }
    }

    public void Write(JournalRecord record)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new IOException("The journal stopped after a failed write.");
            // Leave this set on any exception, including an invalid record or an uncertain flush.
            _failed = true;
            using var frame = new MemoryStream();
            using var writer = new BinaryWriter(frame);
            writer.Write(0); // byte count, filled in below
            writer.Write(Id.ToByteArray());
            writer.Write(_next);
            Encode(writer, record);
            writer.Flush();
            var bytes = frame.GetBuffer().AsSpan(0, (int)frame.Length);
            BinaryPrimitives.WriteInt32LittleEndian(bytes, bytes.Length);
            // Detect torn or damaged records. Anyone able to change the journal can make another checksum.
            writer.Write(SHA256.HashData(bytes));
            LocalStateFiles.CheckOutput(_output);
            _output.Write(frame.GetBuffer(), 0, (int)frame.Length);
            _output.Flush(flushToDisk: true);
            _next++;
            _failed = false;
        }
    }

    /// <summary>The first page. For the rest use ReadPages, even if the first page has no unfinished items.</summary>
    public static JournalHistory Read(Guid id, CancellationToken stop = default) => ReadPages(id, stop).First();

    /// <summary>
    /// Read the run up to the size seen at open, on one handle. Each page holds at most 32 MiB or 65,536
    /// records. LimitReached means continue to the next page. Never follow paths from a journal.
    /// A complete final frame does not prove later frames were never lost. Cancellation throws.
    /// </summary>
    public static IEnumerable<JournalHistory> ReadPages(Guid id, CancellationToken stop = default) =>
        ReadPages(null, id, stop);

    internal static JournalHistory Read(string localData, Guid id, CancellationToken stop = default) =>
        ReadPages(localData, id, stop).First();

    internal static IEnumerable<JournalHistory> ReadPages(string? localData, Guid id, CancellationToken stop = default,
        int maxBytes = PageBytes, int maxRecords = PageRecords, int maxPending = PageRecords)
    {
        stop.ThrowIfCancellationRequested();
        FileStream? input = null;
        var problem = JournalProblem.Unavailable;
        try { input = Open(localData ?? LocalData(), id, create: false); }
        catch (InvalidDataException) { problem = JournalProblem.Damaged; }
        catch (Exception error) when (Unavailable(error)) { problem = JournalProblem.Unavailable; }
        if (input is null)
        {
            yield return new([], [], problem);
            yield break;
        }
        using (input)
            foreach (var page in ReadPages(input, id, maxBytes, maxRecords, maxPending, stop)) yield return page;
    }

    internal static bool Unavailable(Exception error) =>
        error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or System.Security.SecurityException;

    internal static JournalHistory Read(Stream input, Guid id, int maxBytes = PageBytes, int maxRecords = PageRecords,
        CancellationToken stop = default) => ReadPages(input, id, maxBytes, maxRecords, stop: stop).First();

    internal static IEnumerable<JournalHistory> ReadPages(Stream input, Guid id, int maxBytes = PageBytes,
        int maxRecords = PageRecords, int maxPending = PageRecords, CancellationToken stop = default)
    {
        var reader = new Reader(input, id);
        while (true)
        {
            var page = reader.Page(maxBytes, maxRecords, maxPending, stop);
            yield return page;
            if (page.Problem != JournalProblem.LimitReached || page.Records.Count == 0) yield break;
        }
    }

    private sealed class Reader(Stream input, Guid id)
    {
        private readonly record struct AttemptKey(Guid Operation, int Number, Guid Attempt, string? TempName);
        private sealed record Pending(AttemptKey Key, JournalRecord Record, int Bytes);

        private readonly LinkedList<Pending> _open = new();
        private readonly Dictionary<AttemptKey, LinkedListNode<Pending>> _latest = [];

        // Avoid scanning the whole history for each unnumbered last step. Only direct callers
        // that supply no attempt ID need a name index.
        private readonly Dictionary<(Guid, int), SortedSet<string?>> _names = [];

        // The engine identifies every attempt. For callers without that value, distinguish temporary names.
        private static AttemptKey Key(JournalRecord r) =>
            new(r.Operation, r.Number, r.Attempt, r.Attempt == Guid.Empty ? r.TempName : null);
        private long _next, _end = -1;
        private int _bytes;
        private bool _earlier;

        private void ForgetName(AttemptKey record)
        {
            if (record.Attempt != Guid.Empty) return;
            var id = (record.Operation, record.Number);
            var names = _names[id];
            names.Remove(record.TempName);
            if (names.Count == 0) _names.Remove(id);
        }

        private void Note(JournalRecord record, int bytes)
        {
            var key = Key(record);
            // An older caller can omit the temporary name in the last record. Only a unique open
            // attempt with the same operation and item is unambiguous in that case.
            if (record.Attempt == Guid.Empty && record.TempName is null && record.Step != JournalStep.Intended
                && _names.TryGetValue((record.Operation, record.Number), out var names))
            {
                // A missing name may refer to any of them, even one left on a previous page.
                if (names.Count != 1 || _earlier) return;
                key = key with { TempName = names.Min };
            }
            // Plans can be retried after a lost answer. Each intent starts another attempt. Only the latest one
            // can advance, and a fresh intent leaves its predecessor in the list for manual inspection.
            if (_latest.Remove(key, out var previous))
            {
                ForgetName(key);
                if (record.Step != JournalStep.Intended)
                {
                    _bytes -= previous.Value.Bytes;
                    _open.Remove(previous);
                }
            }
            if (record.Step is JournalStep.Finished or JournalStep.Failed or JournalStep.Retained
                || record.Step == JournalStep.SourceKept && record.ContentsVerified) return;
            if (record.Attempt == Guid.Empty)
            {
                var id = (record.Operation, record.Number);
                if (!_names.TryGetValue(id, out var open)) _names.Add(id, open = new(StringComparer.Ordinal));
                open.Add(key.TempName);
            }
            _latest.Add(key, _open.AddLast(new Pending(key, record, bytes)));
            _bytes += bytes;
        }

        private JournalHistory Finish(List<JournalRecord> records, JournalProblem problem, int maxPending, int maxBytes)
        {
            var page = new JournalHistory(records.AsReadOnly(), _open.Select(p => p.Record).ToArray(), problem)
            { EarlierUnfinished = _earlier };
            // A journal may contain nothing but abandoned attempts. Keep a bounded amount of context across
            // pages and explicitly flag old attempts left on earlier pages, even if later records look complete.
            while (_open.First is { } oldest && (_bytes > Math.Min(maxBytes, PageBytes) || _open.Count > maxPending))
            {
                var key = oldest.Value.Key;
                if (_latest.GetValueOrDefault(key) == oldest)
                {
                    _latest.Remove(key);
                    ForgetName(key);
                }
                _bytes -= oldest.Value.Bytes;
                _open.RemoveFirst();
                _earlier = true;
            }
            return page;
        }

        public JournalHistory Page(int maxBytes, int maxRecords, int maxPending, CancellationToken stop)
        {
            var records = new List<JournalRecord>();
            JournalHistory End(JournalProblem problem) => Finish(records, problem, maxPending, maxBytes);
            try
            {
                stop.ThrowIfCancellationRequested();
                var start = input.Position;
                if (_end < 0)
                {
                    _end = input.Length;
                    Span<byte> header = stackalloc byte[20];
                    if (maxBytes < header.Length) return End(JournalProblem.LimitReached);
                    if (_end < header.Length) return End(JournalProblem.Damaged);
                    input.ReadExactly(header);
                    if (!header[..4].SequenceEqual("FFJ1"u8) || new Guid(header[4..]) != id) return End(JournalProblem.Damaged);
                }
                Span<byte> size = stackalloc byte[4];
                while (input.Position < _end)
                {
                    stop.ThrowIfCancellationRequested();
                    var left = maxBytes - (input.Position - start);
                    if (records.Count >= maxRecords || left < size.Length) return End(JournalProblem.LimitReached);
                    if (_end - input.Position < size.Length) return End(JournalProblem.Damaged);
                    input.ReadExactly(size);
                    int length = BinaryPrimitives.ReadInt32LittleEndian(size);
                    if (length is < 28 or > MostFrame) return End(JournalProblem.Damaged);
                    int bytes = length + Digest;
                    if (bytes > left)
                    {
                        input.Position -= size.Length; // the next page starts at this frame
                        return End(JournalProblem.LimitReached);
                    }
                    if (bytes - size.Length > _end - input.Position) return End(JournalProblem.Damaged);
                    var frame = new byte[bytes];
                    size.CopyTo(frame);
                    input.ReadExactly(frame.AsSpan(size.Length));
                    var record = Decode(frame, length, id, _next++);
                    Note(record, bytes);
                    records.Add(record);
                }
                stop.ThrowIfCancellationRequested();
                return End(JournalProblem.None);
            }
            catch (Exception error) when (error is EndOfStreamException or InvalidDataException or ArgumentException)
            {
                return End(JournalProblem.Damaged);
            }
            catch (Exception error) when (Unavailable(error)) { return End(JournalProblem.Unavailable); }
        }
    }

    // FFJ1 uses BinaryWriter's little-endian numbers. Strings count raw UTF-16 code units, including lone
    // surrogates in existing Windows names. Neither a replacement character nor a display spelling is reversible.
    private static void Text(BinaryWriter writer, string text)
    {
        if (text.Length > MostUnits) throw new InvalidDataException();
        writer.Write((ushort)text.Length);
        foreach (var unit in text) writer.Write((ushort)unit);
    }

    private static string Text(BinaryReader reader)
    {
        int count = reader.ReadUInt16();
        if (count > MostUnits || 2 * count > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException();
        return string.Create(count, reader, static (units, input) =>
        {
            for (int i = 0; i < units.Length; i++) units[i] = (char)input.ReadUInt16();
        });
    }

    private static bool Flag(BinaryReader reader) => reader.ReadByte() switch
    {
        0 => false, 1 => true, _ => throw new InvalidDataException()
    };

    private static void Identity(BinaryWriter writer, FileIdentity id)
    {
        writer.Write(id.Volume);
        writer.Write((ulong)(id.File >> 64));
        writer.Write((ulong)id.File);
        writer.Write(id.OnServer);
    }

    private static FileIdentity Identity(BinaryReader reader) =>
        new(reader.ReadUInt64(), new UInt128(reader.ReadUInt64(), reader.ReadUInt64())) { OnServer = Flag(reader) };

    private static void Stamp(BinaryWriter writer, ItemStamp stamp)
    {
        Identity(writer, stamp.Id);
        writer.Write(stamp.Size);
        writer.Write(stamp.Modified);
        writer.Write(stamp.Changed);
        writer.Write((int)stamp.Attributes);
        writer.Write(stamp.ReparseTag);
        writer.Write(stamp.Links);
        writer.Write(stamp.Created);
    }

    private static ItemStamp Stamp(BinaryReader reader) =>
        new(Identity(reader), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), (FileAttributes)reader.ReadInt32(),
            reader.ReadUInt32(), reader.ReadUInt32()) { Created = reader.ReadInt64() };

    private static void Encode(BinaryWriter writer, JournalRecord record)
    {
        if (record.Number < 0 || !Enum.IsDefined(record.Step) || record.Utc.Kind != DateTimeKind.Utc)
            throw new InvalidDataException();
        writer.Write(record.Operation.ToByteArray());
        writer.Write(record.Number);
        writer.Write((int)record.Step);
        writer.Write(record.Utc.Ticks);
        Text(writer, record.SourceFolder.FinalPath);
        Identity(writer, record.SourceFolder.Id);
        Text(writer, record.TargetFolder.FinalPath);
        Identity(writer, record.TargetFolder.Id);
        Text(writer, record.SourceName);
        Text(writer, record.TargetName);
        writer.Write(record.TempName is not null);
        if (record.TempName is { } temp) Text(writer, temp);
        Stamp(writer, record.Source);
        writer.Write(record.Replaced is not null);
        if (record.Replaced is { } replaced) Stamp(writer, replaced);
        writer.Write(record.Result is not null);
        if (record.Result is { } result) Stamp(writer, result);
        writer.Write(record.DidReplace);
        writer.Write(record.SameVolume);
        writer.Write(record.RetainsFolder);
        writer.Write(record.Attempt.ToByteArray());
        if (record.Step == JournalStep.SourceKept)
        {
            if (record.ContentsVerified && record.Result is null) throw new InvalidDataException();
            writer.Write(record.ContentsVerified);
        }
        else if (record.ContentsVerified) throw new InvalidDataException();
    }

    private static JournalRecord Decode(byte[] bytes, int length, Guid id, long expected)
    {
        if (!SHA256.HashData(bytes.AsSpan(0, length)).AsSpan().SequenceEqual(bytes.AsSpan(length)))
            throw new InvalidDataException();
        using var body = new MemoryStream(bytes, 4, length - 4, writable: false);
        using var reader = new BinaryReader(body);
        if (new Guid(reader.ReadBytes(16)) != id || reader.ReadInt64() != expected) throw new InvalidDataException();
        var operation = new Guid(reader.ReadBytes(16));
        int number = reader.ReadInt32();
        var step = (JournalStep)reader.ReadInt32();
        if (number < 0 || !Enum.IsDefined(step)) throw new InvalidDataException();
        var utc = new DateTime(reader.ReadInt64(), DateTimeKind.Utc);
        var record = new JournalRecord(operation, number, step, utc, new(Text(reader), Identity(reader)),
            new(Text(reader), Identity(reader)), Text(reader), Text(reader), Flag(reader) ? Text(reader) : null,
            Stamp(reader), Flag(reader) ? Stamp(reader) : null, Flag(reader) ? Stamp(reader) : null, Flag(reader), Flag(reader))
        { RetainsFolder = Flag(reader), Attempt = new Guid(reader.ReadBytes(16)) };
        // Before the flag existed SourceKept covered both cancellation and success. Such
        // records remain pending. A saved result can inform the user, never issue a live proof.
        if (step == JournalStep.SourceKept && body.Position < body.Length)
        {
            record = record with { ContentsVerified = Flag(reader) };
            if (record.ContentsVerified && record.Result is null) throw new InvalidDataException();
        }
        if (body.Position != body.Length) throw new InvalidDataException();
        return record;
    }

    internal static string Name(Guid id) => $"operations-{id:N}.ffj";

    private static FileStream Open(string localData, Guid id, bool create, bool prepareFolder = false) =>
        LocalStateFiles.Open(localData, Name(id), create, prepareFolder);
}

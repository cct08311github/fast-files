using FastFiles.Core.Operations;

namespace FastFiles.Tests.Fakes;

public enum TransferPoint
{
    Begin, OpenSource, OpenCopy, Mark, Marked, Commit, Committed, Rollback, RolledBack, VerifyAbsent, Dispose,
    OpenOriginal, Replace, Replaced, VerifyReplacement
}

internal sealed partial class FakeFiles
{
    // A writable mapping may outlive the handle that created it.
    public HashSet<Body> WritableViews { get; } = [];
    public List<TransferPoint> TransferCalls { get; } = [];
    public Func<TransferPoint, FsError>? AtTransfer;
    public int ReservedFiles => _bodies.Count(b => b.InTransfer);

    private FsError Visit(TransferPoint point)
    {
        TransferCalls.Add(point);
        return AtTransfer?.Invoke(point) ?? default;
    }

    public FsError BeginTransfer(out ITransferTransaction? transaction)
    {
        var error = Visit(TransferPoint.Begin);
        transaction = error.Ok ? new Transfer(this) : null;
        return error;
    }

    // An opened name identifies a particular directory entry and body. The reservation survives
    // closing the comparison handles. A rollback never removes the separately published copy.
    private sealed class Reservation(Handle folder, string name, Handle file)
    {
        public Handle Folder { get; } = folder;
        public string Name { get; } = name;
        public Handle File { get; } = file;
        public Body Original { get; } = file.Node.Body;

        public bool Present => Folder.Alive && Child(Folder.Node, Name) == File.Node
            && File.Node.Body == Original && File.Node.Links == 1 && Original.InTransfer;
        public bool Closed => !Original.Open.Any(h => h == File || h.ReaderOf == File);

        private readonly ulong _parent = folder.Node.Id;
        public FileIdentity Id { get; } = new(file.Node.Volume.Serial, file.Node.Id);

        public bool Exact => Present && File.Node.Name == Name && SameFile;
        public bool SameFile => Folder.Alive && File.Node.Parent == Folder.Node
            && File.Node.Body == Original && File.Node.Links == 1
            && Folder.Node.Id == _parent && _parent != 0 && Folder.Node.Volume == Original.Volume
            && Id.IsKnown && Id.File == Original.Id && Id.Volume == Original.Volume.Serial
            && Original.Volume.GivesIds && !Original.Volume.OnServer && Original.Volume.KeepsStreams
            && Original.Volume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
            && Original.Tag == 0 && (Original.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint
                | FileAttributes.Device | FileAttributes.Encrypted | FileAttributes.ReadOnly | FileOperations.OnlineOnly)) == 0;
    }

    private sealed class Transfer(FakeFiles disk) : ITransferTransaction
    {
        private Reservation? _source, _copy, _original;
        private ReplaceProof? _replaced;
        private ReplaceProof.RemovalProof? _marked;
        private Ace[]? _entries;
        private bool _protected;
        private bool _requested, _moving, _uncertain, _ended, _attempted, _committed, _disposed;

        public FsError OpenSource(IHeld folder, string name, out IHeld? item) =>
            Open(folder, name, TransferPoint.OpenSource, out item);

        public FsError OpenCopy(IHeld folder, string name, out IHeld? item) =>
            Open(folder, name, TransferPoint.OpenCopy, out item);

        public FsError OpenOriginal(IHeld folder, string name, out IHeld? item) =>
            Open(folder, name, TransferPoint.OpenOriginal, out item);

        private FsError Open(IHeld folder, string name, TransferPoint point, out IHeld? item)
        {
            item = null;
            if (_ended || _attempted || _requested) return Error(FsKind.Other);
            // From the first attempt, even a refusal to open the old name forbids the ordinary move path.
            _requested = point == TransferPoint.OpenOriginal;
            var error = disk.Visit(point);
            if (!error.Ok) return error;
            if (_marked is not null || _source is not null && !_source.File.Alive) return Error(FsKind.Other);
            if (_requested)
            {
                if (_source is null || _copy is null || !_copy.File.Alive || !ReferenceEquals(folder, _copy.Folder)
                    || !name.Equals(_source.Name, StringComparison.OrdinalIgnoreCase)) return Error(FsKind.Other);
            }
            else if (_copy is not null || (point == TransferPoint.OpenCopy) != (_source is not null))
                return Error(FsKind.Other);
            if (folder is not Handle { Alive: true } parent || !parent.Node.IsFolder
                || Child(parent.Node, name) is not { } node || _requested && node.Name != name) return Error(FsKind.NotFound);
            if (node.Body.InTransfer || disk.WritableViews.Contains(node.Body)
                || node.Open.Any(h => !h.Dead && (h.Access & (Right.Write | Right.Delete)) != 0))
                return new(FsKind.InUse, 6800);
            error = disk.Open(parent, name, Use.ReadForMove, out item);
            if (!error.Ok) return error;
            var reservation = new Reservation(parent, name, (Handle)item!);
            node.Body.InTransfer = true;
            if (_requested)
            {
                _original = reservation;
                // Hold a value copy. Even changes to the old body after commit cannot redefine this list.
                _entries = node.Access?.Aces.ToArray();
                _protected = node.Protected;
            }
            else if (point == TransferPoint.OpenCopy) _copy = reservation;
            else _source = reservation;
            return default;
        }

        private bool Matches(Body file) => _entries is not null && file.Access is { } list
            && file.Protected == _protected && _entries.SequenceEqual(list.Aces);

        private bool CanReplace => _source is { Exact: true } && _copy is { Exact: true } && _original is { Exact: true }
            && !_source.Id.MayBeSameAs(_copy.Id) && !_source.Id.MayBeSameAs(_original.Id)
            && !_copy.Id.MayBeSameAs(_original.Id)
            && Matches(_original.Original) && Matches(_copy.Original);

        public FsError Replace(IHeld source, IHeld copy, IHeld original, ReplaceProof proof, bool moving)
        {
            _requested = true;
            var error = disk.Visit(TransferPoint.Replace);
            if (!error.Ok) return error;
            if (_ended || _attempted || _uncertain || _replaced is not null || _marked is not null
                || _source is null || _copy is null || _original is null
                || !ReferenceEquals(source, _source.File) || !ReferenceEquals(copy, _copy.File)
                || !ReferenceEquals(original, _original.File) || !original.KeepsWritersOut
                || moving && proof is not ReplaceProof.RemovalProof || !CanReplace || !proof.IsFor(source, copy))
                return Error(FsKind.ProofLost);

            // Close just the old file before the classic rename. Its reservation survives the close.
            original.Dispose();
            if (!_original.Closed || !CanReplace || !proof.IsFor(source, copy)) return Error(FsKind.ProofLost);
            _moving = moving;
            _replaced = proof;
            _copy.File.TransactionPath = _original.File.Node.Path;
            _copy.File.ComparisonVersion++;
            return Acknowledge(TransferPoint.Replaced);
        }

        public FsError MarkRemoval(IHeld source, IHeld copy, ReplaceProof.RemovalProof proof)
        {
            var error = disk.Visit(TransferPoint.Mark);
            if (!error.Ok) return error;
            if (_ended || _attempted || _uncertain || _marked is not null || _source is null || _copy is null
                || !ReferenceEquals(source, _source.File) || !ReferenceEquals(copy, _copy.File)
                || !_source.Present || !_copy.Present || _source.Original == _copy.Original
                || (_requested ? !_moving || _replaced is null || ReferenceEquals(proof, _replaced) || !CanReplace
                    : _source.Id.Volume == _copy.Id.Volume)
                || !proof.IsFor(source, copy)) return Error(FsKind.ProofLost);
            _marked = proof;
            return Acknowledge(TransferPoint.Marked);
        }

        private FsError Acknowledge(TransferPoint point)
        {
            // A lost reply to either staged change leaves rollback as the only safe outcome.
            _uncertain = true;
            var error = disk.Visit(point);
            if (error.Ok) _uncertain = false;
            return error;
        }

        private bool Closed => (_source?.Closed ?? true) && (_copy?.Closed ?? true) && (_original?.Closed ?? true)
            && _replaced is not { Released: false } && _marked is not { Released: false };

        private void Release()
        {
            if (_source is not null) _source.Original.InTransfer = false;
            if (_copy is not null)
            {
                _copy.File.TransactionPath = null;
                _copy.Original.InTransfer = false;
            }
            if (_original is not null) _original.Original.InTransfer = false;
            _ended = true;
        }

        public FsError Commit()
        {
            if (_ended || _attempted) return Error(FsKind.Other);
            _attempted = true;
            var error = disk.Visit(TransferPoint.Commit);
            if (_uncertain || !Closed || _source is null || _copy is null || !_source.Present || !_copy.Present
                || (_requested ? _replaced is null || !CanReplace || _moving != (_marked is not null) : _marked is null))
                return Error(FsKind.Other);
            if (error.Ok)
            {
                // Publish both changes together, with no observer between the steps.
                if (_original is not null)
                {
                    Remove(_original.File.Node);
                    var placed = _copy.File.Node;
                    placed.Name = _original.Name;
                    placed.Changed = disk.Now();
                    placed.Attributes = placed.Attributes & ~FileAttributes.Normal | FileAttributes.Archive;
                }
                if (_marked is not null) Remove(_source.File.Node);
            }
            Release();
            // Failure here loses the answer after the on-disk change.
            if (!error.Ok) return error;
            var answer = disk.Visit(TransferPoint.Committed);
            _committed = answer.Ok;
            return answer;
        }

        public FsError Rollback()
        {
            var error = disk.Visit(TransferPoint.Rollback);
            if (_ended || _attempted || !Closed) return Error(FsKind.Other);
            Release();
            return error.Ok ? disk.Visit(TransferPoint.RolledBack) : error;
        }

        public FsError VerifyAbsent()
        {
            var error = disk.Visit(TransferPoint.VerifyAbsent);
            if (!error.Ok) return error;
            if (_disposed || !_committed || _marked is null || _source is null || !_source.Folder.Alive)
                return Error(FsKind.Other);
            return Child(_source.Folder.Node, _source.Name) is null ? default : Error(FsKind.NameTaken);
        }

        public FsError VerifyReplacement(IHeld placed)
        {
            var error = disk.Visit(TransferPoint.VerifyReplacement);
            if (!error.Ok) return error;
            if (_disposed || !_committed || _replaced is null || _original is null || _copy is not { SameFile: true }
                || placed is not Handle { Alive: true, Stream: "", KeepsWritersOut: true } seen || seen.Node != _copy.File.Node
                || seen.Node.Name != _original.Name || Child(_copy.Folder.Node, _original.Name) != seen.Node
                || !Matches(seen.Node.Body)) return Error(FsKind.ProofLost);
            return default;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_ended) Release();
            disk.Visit(TransferPoint.Dispose);
        }
    }
}

// Apply the existing call-level faults to the other filesystem and journal calls in a move.
// Transaction boundaries have separate probes, including lost replies after effects.
internal sealed partial class Faulty
{
    public FsError BeginTransfer(out ITransferTransaction? transaction) => files.BeginTransfer(out transaction);
}

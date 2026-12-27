using FastFiles.Core.Operations;

namespace FastFiles.Tests.Fakes;

public enum TransferPoint
{
    Begin, OpenSource, OpenCopy, Mark, Marked, Commit, Committed, Rollback, RolledBack, VerifyAbsent, Dispose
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
    }

    private sealed class Transfer(FakeFiles disk) : ITransferTransaction
    {
        private Reservation? _source, _copy;
        private bool _marked, _ended, _attempted, _committed, _disposed;

        public FsError OpenSource(IHeld folder, string name, out IHeld? item) =>
            Open(folder, name, false, out item);

        public FsError OpenCopy(IHeld folder, string name, out IHeld? item) =>
            Open(folder, name, true, out item);

        private FsError Open(IHeld folder, string name, bool copy, out IHeld? item)
        {
            item = null;
            var error = disk.Visit(copy ? TransferPoint.OpenCopy : TransferPoint.OpenSource);
            if (!error.Ok) return error;
            if (_ended || _attempted || _marked || _copy is not null || copy != (_source is not null)
                || _source is not null && !_source.File.Alive) return Error(FsKind.Other);
            if (folder is not Handle { Alive: true } parent || !parent.Node.IsFolder
                || Child(parent.Node, name) is not { } node) return Error(FsKind.NotFound);
            if (node.Body.InTransfer || disk.WritableViews.Contains(node.Body)
                || node.Open.Any(h => !h.Dead && (h.Access & (Right.Write | Right.Delete)) != 0))
                return new(FsKind.InUse, 6800);
            error = disk.Open(parent, name, Use.ReadForMove, out item);
            if (!error.Ok) return error;
            var reservation = new Reservation(parent, name, (Handle)item!);
            node.Body.InTransfer = true;
            if (copy) _copy = reservation;
            else _source = reservation;
            return default;
        }

        public FsError MarkRemoval(IHeld source, IHeld copy, ReplaceProof.RemovalProof proof)
        {
            var error = disk.Visit(TransferPoint.Mark);
            if (!error.Ok) return error;
            if (_ended || _attempted || _marked || _source is null || _copy is null
                || !ReferenceEquals(source, _source.File) || !ReferenceEquals(copy, _copy.File)
                || !_source.Present || !_copy.Present || _source.Original == _copy.Original
                || !proof.IsFor(source, copy)) return Error(FsKind.ProofLost);
            _marked = true;
            return disk.Visit(TransferPoint.Marked);
        }

        private bool Closed => (_source?.Closed ?? true) && (_copy?.Closed ?? true);

        private void Release()
        {
            if (_source is not null) _source.Original.InTransfer = false;
            if (_copy is not null) _copy.Original.InTransfer = false;
            _ended = true;
        }

        public FsError Commit()
        {
            var error = disk.Visit(TransferPoint.Commit);
            if (_ended || _attempted) return Error(FsKind.Other);
            _attempted = true;
            if (!_marked || !Closed || _source is null || _copy is null
                || !_source.Present || !_copy.Present) return Error(FsKind.Other);
            if (error.Ok)
            {
                // Only the original entry held throughout the transaction can be removed.
                Remove(_source.File.Node);
                _committed = true;
            }
            Release();
            // Failure here loses the answer after the on-disk change.
            return error.Ok ? disk.Visit(TransferPoint.Committed) : error;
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
            if (_disposed || !_committed || _source is null || !_source.Folder.Alive)
                return Error(FsKind.Other);
            return Child(_source.Folder.Node, _source.Name) is null ? default : Error(FsKind.NameTaken);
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

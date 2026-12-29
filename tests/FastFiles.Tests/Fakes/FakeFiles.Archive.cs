using FastFiles.Core.Operations;

namespace FastFiles.Tests.Fakes;

internal sealed partial class FakeFiles
{
    public FsError CreateFile(IHeld folder, string name, out IHeld? made)
    {
        made = null;
        if (Lost(folder)) return Error(FsKind.Other);
        var parent = Of(folder);
        if (Refuses(parent, name) || NoFiles == parent) return Error(FsKind.AccessDenied);
        if (Child(parent, name) is not null) return Error(FsKind.NameTaken);
        return Take(AddFile(parent.Path, name, ""), Right.Write | Right.Delete, Right.Read, out made, Use.Finish);
    }

    public FsError Write(IHeld file, long at, ReadOnlySpan<byte> bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(at);
        if (Lost(file)) return Error(FsKind.Other);
        var handle = (Handle)file;
        var node = handle.Node;
        if (node.Body.InTransfer) return Error(FsKind.InUse);
        if (!handle.Access.HasFlag(Right.Write)) return Error(FsKind.AccessDenied);
        if (bytes.IsEmpty) return default;
        if (at > Array.MaxLength - bytes.Length) return Error(FsKind.DiskFull);
        var length = Math.Max(node.Data.Length, at + bytes.Length);
        var growth = length - node.Data.Length;
        if (growth > node.Volume.Free) return Error(FsKind.DiskFull);
        var data = new byte[length];
        node.Data.CopyTo(data, 0);
        bytes.CopyTo(data.AsSpan((int)at));
        node.Data = data;
        node.Volume.Free -= growth;
        node.Body.ChargedBytes += growth;
        if (!handle.Written)
        {
            handle.Written = true;
            // As in WriteInPlace, the times change when the handle is closed.
            handle.OnClose += () =>
            {
                node.Changed = Now();
                if (!handle.TimeSet) node.Modified = _time;
            };
        }
        return default;
    }

    public FsError WriteStream(IHeld file, string stream, ReadOnlySpan<byte> bytes)
    {
        if (stream.Length == 0 || stream[0] != ':' || stream.AsSpan().ContainsAny('\\', '/'))
            throw new ArgumentException("Not the name of a stream.", nameof(stream));
        if (Lost(file)) return Error(FsKind.Other);
        var node = Of(file);
        if (node.Body.InTransfer) return Error(FsKind.InUse);
        if (file is not Handle { Use: Use.Finish, KeepsWritersOut: true } writer || !writer.Access.HasFlag(Right.Write))
            return Error(FsKind.AccessDenied);
        if (!node.Volume.KeepsStreams) return Error(FsKind.NameInvalid);
        return node.Streams.TryAdd(stream, bytes.ToArray()) ? default : Error(FsKind.NameTaken);
    }

    public FsError FreeSpace(IHeld folder, out long bytes)
    {
        bytes = 0;
        if (Lost(folder)) return Error(FsKind.Other);
        bytes = Of(folder).Volume.Free;
        return default;
    }
}

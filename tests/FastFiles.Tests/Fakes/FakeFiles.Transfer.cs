using FastFiles.Core.Operations;

namespace FastFiles.Tests.Fakes;

/// <summary>The two calls that take something away, before and after they did it.</summary>
public enum ChangePoint { Replace, Replaced, Delete, Deleted }

internal sealed partial class FakeFiles
{
    // A writable mapping may outlive the handle that created it.
    public HashSet<Body> WritableViews { get; } = [];
    public HashSet<Body> ReadOnlyViews { get; } = [];
    public List<ChangePoint> Changes { get; } = [];
    /// <summary>An error before the change means nothing is done; after it, only the answer is wrong.</summary>
    public Func<ChangePoint, FsError>? AtChange;

    private FsError Visit(ChangePoint point)
    {
        Changes.Add(point);
        return AtChange?.Invoke(point) ?? default;
    }

    /// <summary>Which kind of rename the last replacing one was.</summary>
    public bool? PosixRename;

    public FsError Replace(IHeld copy, string name, bool posix)
    {
        PosixRename = posix;
        var asked = Visit(ChangePoint.Replace);
        if (!asked.Ok) return asked;
        if (Lost(copy)) return Error(FsKind.Other);
        var node = Of(copy);
        var folder = node.Parent!;
        if (!((Handle)copy).Access.HasFlag(Right.Delete)) return Error(FsKind.AccessDenied);
        if (Refuses(folder, name)) return Error(FsKind.AccessDenied);
        // The posix rename is refused by exFAT, FAT32 and every share.
        if (posix && (folder.Volume.OnServer || folder.Volume.FileSystem is not ("NTFS" or "ReFS")))
            return new(FsKind.Other, unchecked((int)0xC000_000D));
        if (Child(folder, name) is { } old && old != node)
        {
            if (old.IsFolder || old.Attributes.HasFlag(FileAttributes.ReadOnly) || !posix && old.Open.Any(h => !h.Dead))
                return Error(FsKind.AccessDenied);
            // The posix rename replaces an open file only when every handle that counts for sharing shares delete.
            if (old.Open.Any(h => !h.Dead && h.Access != Right.None && (h.Share & Right.Delete) == 0))
                return new(FsKind.InUse, unchecked((int)0xC000_0043));
            Remove(old);
        }
        node.Name = name;
        node.Changed = Now();
        Tunnel(node);
        ((Handle)copy).OnClose += () => node.Attributes = node.Attributes & ~FileAttributes.Normal | FileAttributes.Archive;
        return Visit(ChangePoint.Replaced);
    }

    public FsError Delete(IHeld item)
    {
        if (Lost(item)) return Error(FsKind.Other);
        var handle = (Handle)item;
        // Taking our own temporary file away again is not one of the two changes that the tests watch.
        var watched = !Of(item).Name.StartsWith("~ff-", StringComparison.Ordinal);
        var asked = watched ? Visit(ChangePoint.Delete) : default;
        if (!asked.Ok) return asked;
        if (!handle.Access.HasFlag(Right.Delete)) return Error(FsKind.AccessDenied);
        var node = Of(item);
        if (node.IsFolder && node.Tag == 0 && node.Children.Count > 0) return Error(FsKind.NotEmpty);
        if (node.Attributes.HasFlag(FileAttributes.ReadOnly) || WritableViews.Contains(node.Body) || ReadOnlyViews.Contains(node.Body))
            return Error(FsKind.AccessDenied);
        // Another program that reads the file keeps its name until it closes it.
        if (node.Open.Any(h => !h.Dead && h != handle && h.ReaderOf != handle && h.Access != Right.None))
            (node.Body.PendingNames ??= []).Add(node);
        else Remove(node);
        return watched ? Visit(ChangePoint.Deleted) : default;
    }

    public NamePresence Presence(IHeld folder, string name, out FsError error)
    {
        error = default;
        if (Lost(folder))
        {
            error = Error(FsKind.Other);
            return NamePresence.Unknown;
        }
        if (Child(Of(folder), name) is not { } node) return NamePresence.Absent;
        return node.Pending ? NamePresence.DeletePending : NamePresence.Present;
    }

    public FsError KeepsPermissions(IHeld folder, out bool keeps)
    {
        keeps = false;
        if (Lost(folder)) return Error(FsKind.Other);
        keeps = Of(folder).Volume.KeepsPermissions;
        return default;
    }
}

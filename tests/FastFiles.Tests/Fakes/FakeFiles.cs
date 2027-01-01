using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.Tests.Fakes;

/// <summary>A watch that may have stopped the copy because the copy itself failed, and with what.</summary>
internal interface IBrokenCopy
{
    FsError? Broken { get; }
}

/// <summary>
/// Volumes with folders and files in memory, with the sharing rules of Windows as far as the operations meet them.
/// Another program is played by the methods that do not come from <see cref="IFileSystem"/>.
/// </summary>
internal sealed partial class FakeFiles : IFileSystem
{
    [Flags] internal enum Right { None, Read = 1, Write = 2, Delete = 4, All = 7 }

    internal sealed class Volume(string root, ulong serial)
    {
        public readonly string Root = root;
        public readonly ulong Serial = serial;
        public bool OnServer, GivesIds = true, KeepsStreams = true, KeepsPermissions = true;
        public long Free = long.MaxValue;
        public string FileSystem = "NTFS";
        /// <summary>Names that this server refuses with "access denied".</summary>
        public string[] Refused = [];
    }

    /// <summary>A file or folder itself, which a hard link gives a second name.</summary>
    internal sealed class Body
    {
        public required Volume Volume;
        public ulong Id;
        public FileAttributes Attributes;
        public uint Tag, Links = 1;
        public byte[] Data = [];
        // Only growth charged by Write and WriteStream, shared across all names of this file.
        public long ChargedBytes;
        public readonly Dictionary<string, byte[]> Streams = new(StringComparer.OrdinalIgnoreCase);
        // As Windows makes it: the lines come from the folder.
        public AccessList? Access =
            Everyone(AccessList.ObjectInherit | AccessList.ContainerInherit | AccessList.Inherited);
        public bool Protected;
        public long Created, Modified, Changed;
        public readonly List<Handle> Open = [];
        public HashSet<Node>? PendingNames;
    }

    /// <summary>One name of an item in one folder.</summary>
    internal sealed class Node
    {
        public required string Name;
        /// <summary>The 8.3 name, by which Windows finds the item too.</summary>
        public string? ShortName;
        public Node? Parent;
        public required Body Body;
        /// <summary>Deleted while another program has it open: it goes when the last handle closes.</summary>
        public bool Pending => Body.PendingNames?.Contains(this) == true;
        public readonly List<Node> Children = [];
        public Volume Volume => Body.Volume;
        public ulong Id { get => Body.Id; set => Body.Id = value; }
        public FileAttributes Attributes { get => Body.Attributes; set => Body.Attributes = value; }
        public uint Tag { get => Body.Tag; set => Body.Tag = value; }
        public uint Links => Body.Links;
        public byte[] Data { get => Body.Data; set => Body.Data = value; }
        /// <summary>Named streams, such as ":Zone.Identifier:$DATA".</summary>
        public Dictionary<string, byte[]> Streams => Body.Streams;
        /// <summary>Who may do what. The usual one lets everyone, and passes that on.</summary>
        public AccessList? Access { get => Body.Access; set => Body.Access = value; }
        public bool Protected { get => Body.Protected; set => Body.Protected = value; }
        public long Created { get => Body.Created; set => Body.Created = value; }
        public long Modified { get => Body.Modified; set => Body.Modified = value; }
        public long Changed { get => Body.Changed; set => Body.Changed = value; }
        public List<Handle> Open => Body.Open;
        public bool IsFolder => (Attributes & FileAttributes.Directory) != 0;
        public string Path => Parent is null ? Volume.Root : Parent.Path.TrimEnd('\\') + '\\' + Name;
    }

    internal sealed class Handle : IHeld
    {
        public Handle(Node node, Right access, Right share, Use? use = null)
        {
            (Node, Access, Share, Use) = (node, access, share, use);
            node.Open.Add(this);
        }
        public Node Node { get; }
        public Right Access { get; }
        public Right Share { get; }
        /// <summary>What it was opened for, when the operations opened it.</summary>
        public Use? Use { get; }
        public Action? OnClose;
        /// <summary>Set for the handle that asked for its file to go when it is closed; no other handle does that.</summary>
        public bool DeletesOnClose;
        /// <summary>Written through this handle, and whether a time set through it stays when it closes.</summary>
        public bool Written, TimeSet;
        /// <summary>A handle whose session a server has lost: it answers nothing any more, though names still do.</summary>
        public bool Dead;
        public bool Alive => !Dead && Node.Open.Contains(this);
        public bool CanWrite => Alive && (Access & Right.Write) != 0;
        public bool KeepsWritersOut => Alive && Stream.Length == 0 && Share == Right.Read
            && (Access & (Right.Read | Right.Write)) != 0;
        /// <summary>The named stream it reads; sharing counts for each stream on its own.</summary>
        public string Stream = "";
        public Handle? ReaderOf;
        public void Dispose()
        {
            if (!Node.Open.Remove(this)) return;
            OnClose?.Invoke();
            if (DeletesOnClose) Remove(Node);
            // The last handle may have been opened through a different hard link.
            if (Node.Body.PendingNames is { } names && !Node.Open.Any(h => !h.Dead))
            {
                Node.Body.PendingNames = null;
                foreach (var name in names) Remove(name);
            }
        }
    }

    public const string Owner = "0101000000000005EE030000", World = "010100000000000100000000";

    public static AccessList Everyone(byte flags, uint mask = 0x001F_01FF) => new(Owner, [new Ace(false, flags, mask, World)]);

    private readonly List<Node> _roots = [];
    private readonly List<Body> _bodies = [];
    private ulong _next = 100;
    private long _time = 638_000_000_000_000_000;

    public FakeFiles() => AddVolume(@"C:\", 1);

    public Node AddVolume(string root, ulong serial)
    {
        var volume = new Volume(root, serial);
        var node = new Node { Name = "", Body = new Body { Volume = volume, Id = _next++, Attributes = FileAttributes.Directory } };
        _roots.Add(node);
        _bodies.Add(node.Body);
        return node;
    }

    public void MakeServer()
    {
        foreach (var root in _roots) root.Volume.OnServer = true;
    }

    /// <summary>Puts one folder and what is in it on a server of its own.</summary>
    public void MakeServer(string folder)
    {
        var top = Find(folder)!;
        var here = top.Volume;
        var there = new Volume(here.Root, here.Serial)
        {
            OnServer = true, GivesIds = here.GivesIds, KeepsStreams = here.KeepsStreams, Free = here.Free,
            KeepsPermissions = here.KeepsPermissions,
            FileSystem = here.FileSystem, Refused = here.Refused,
        };
        void Move(Node node)
        {
            node.Body.Volume = there;
            foreach (var child in node.Children) Move(child);
        }
        Move(top);
    }

    public long Now() => _time += 10_000_000;

    // An open object can have no name or more than one. Count its handles exactly once.
    public int OpenHandles => _bodies.Sum(body => body.Open.Count);

    private static Node? Child(Node folder, string name) =>
        folder.Children.FirstOrDefault(c => c.Name == name)
        ?? folder.Children.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? folder.Children.FirstOrDefault(c => name.Equals(c.ShortName, StringComparison.OrdinalIgnoreCase));

    public Node? Find(string path) => Find(path, false);

    private Node? Find(string path, bool follow)
    {
        var root = _roots.FirstOrDefault(r => (path.TrimEnd('\\') + '\\').StartsWith(r.Volume.Root, StringComparison.OrdinalIgnoreCase));
        var node = root;
        foreach (var part in root is null ? [] : path[Math.Min(path.Length, root.Volume.Root.Length)..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            node = node is null ? null : Child(node, part);
            if (follow && node is { Tag: not 0, IsFolder: true } && Target(node) is { } target) node = target;
        }
        return node;
    }

    public Node Add(string folder, string name, bool isFolder, string content = "")
    {
        var parent = Find(folder) ?? throw new InvalidOperationException("No folder " + folder);
        var node = new Node
        {
            Name = name, Parent = parent,
            Body = new Body
            {
                Volume = parent.Volume, Id = _next++, Data = Encoding.UTF8.GetBytes(content),
                Attributes = isFolder ? FileAttributes.Directory : FileAttributes.Archive,
                Modified = Now(), Changed = _time, Created = _time,
            },
        };
        parent.Children.Add(node);
        _bodies.Add(node.Body);
        (parent.Modified, parent.Changed) = (_time, _time);
        Added?.Invoke(node);
        return node;
    }

    /// <summary>Told of every item that comes to be, by whoever makes it.</summary>
    public Action<Node>? Added;

    public Node AddFolder(string folder, string name) => Add(folder, name, true);
    public Node AddFile(string folder, string name, string content = "content") => Add(folder, name, false, content);

    public static void Remove(Node node)
    {
        if (!node.Parent!.Children.Remove(node) || --node.Body.Links != 0) return;
        node.Volume.Free += node.Body.ChargedBytes;
        node.Body.ChargedBytes = 0;
    }

    /// <summary>A second name for a file.</summary>
    public Node HardLink(string folder, string name, Node file)
    {
        var parent = Find(folder)!;
        var link = new Node { Name = name, Parent = parent, Body = file.Body };
        parent.Children.Add(link);
        file.Body.Links++;
        return link;
    }

    /// <summary>What another program can do to the item: not while it is held without sharing that.</summary>
    public static bool Allows(Node node, Right access) => node.Open.All(h => h.Dead || (access & ~h.Share) == 0);

    /// <summary>A listing as the reader of folders would give it.</summary>
    public Listing List(string folder) => Listing.Create(
        [.. Find(folder)!.Children.Select(c => new FileEntry(c.Name, c.IsFolder ? 0 : c.Data.Length, c.Modified, c.Attributes) { Created = c.Created })],
        new SortOrder(SortColumn.Name, false), true, folder: folder);

    public Selection Choose(string folder, params string[] names)
    {
        var listing = List(folder);
        var indexes = names.Select(n => Enumerable.Range(0, listing.Count).First(i => listing[i].Name == n));
        return Selection.From(listing, indexes, out _)!;
    }

    /// <summary>
    /// Every item with its path and all that an operation must leave alone: content, streams, attributes and, for a
    /// file, the time of the last write. A folder's time changes with what is in it.
    /// </summary>
    public SortedDictionary<string, string> Snapshot()
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var root in _roots) Walk(root);
        return all;
        void Walk(Node node)
        {
            var streams = string.Concat(node.Streams.OrderBy(s => s.Key, StringComparer.Ordinal)
                .Select(s => $"|{s.Key}={Convert.ToHexString(s.Value)}"));
            all[node.Path] = node.IsFolder ? $"<folder>|{node.Attributes}|{node.Tag}{streams}"
                : $"{Text(node)}|{node.Attributes}|{node.Tag}|{node.Modified}{streams}";
            foreach (var child in node.Children) Walk(child);
        }
    }

    public string Text(Node node) => Encoding.UTF8.GetString(node.Data);

    private static FsError Error(FsKind kind) => new(kind, (int)kind);

    private FsError Take(Node node, Right access, Right share, out IHeld? held, Use? use = null, string stream = "")
    {
        held = null;
        // Windows answers "delete pending", which reads as not found.
        if (node.Pending) return Error(FsKind.NotFound);
        // F56 and F78: a writable view of the main stream can outlive the handle that created it.
        if (stream.Length == 0 && access != Right.None && (share & Right.Write) == 0 && WritableViews.Contains(node.Body))
            return Error(FsKind.InUse);
        // Opens that ask for neither data nor delete are not checked by Windows.
        if (access != Right.None && node.Open.Any(h => !h.Dead && h.Stream == stream && h.Access != Right.None
            && ((access & ~h.Share) != 0 || (h.Access & ~share) != 0)))
            return Error(FsKind.InUse);
        held = new Handle(node, access, share, use) { Stream = stream };
        return default;
    }

    private static bool Lost(IHeld held) => !((Handle)held).Alive;

    private static Node Of(IHeld held) => ((Handle)held).Node;

    private static bool Refuses(Node folder, string name) =>
        folder.Volume.Refused.Contains(name, StringComparer.OrdinalIgnoreCase);

    public FsError HoldFolder(string path, out IHeld? folder)
    {
        folder = null;
        // Links in and at the end of the path are followed, as the user did.
        var node = Find(path, true);
        if (node is null) return Error(FsKind.NotFound);
        return Take(node, Right.Read, Right.Read | Right.Write, out folder);
    }

    public readonly Dictionary<Node, Node> Junctions = [];
    private Node? Target(Node node) => Junctions.GetValueOrDefault(node);

    public void MakeJunction(Node folder, Node target)
    {
        folder.Tag = 0xA000_0003;
        folder.Attributes |= FileAttributes.ReparsePoint;
        Junctions[folder] = target;
    }

    public FsError Open(IHeld folder, string name, Use use, out IHeld? item)
    {
        item = null;
        if (Lost(folder)) return Error(FsKind.Other);
        var parent = Of(folder);
        if (Refuses(parent, name)) return Error(FsKind.AccessDenied);
        if (Child(parent, name) is not { } node) return Error(FsKind.NotFound);
        return OpenNode(node, use, out item);
    }

    public FsError Reopen(IHeld original, Use use, out IHeld? item)
    {
        item = null;
        if (use == Use.ReadForMove || Lost(original)) return Error(FsKind.Other);
        var node = Of(original);
        if (node.Parent is null || !node.Parent.Children.Contains(node)) return Error(FsKind.NotFound);
        return OpenNode(node, use, out item);
    }

    private FsError OpenNode(Node node, Use use, out IHeld? item)
    {
        item = null;
        var (access, share) = Rights(use);
        // A read-only file cannot be opened to be written.
        if (use == Use.Finish && !node.IsFolder && node.Attributes.HasFlag(FileAttributes.ReadOnly))
            return Error(FsKind.AccessDenied);
        return Take(node, access, share, out item, use);
    }

    private static (Right, Right) Rights(Use use) => use switch
    {
        Use.ChangeFile => (Right.Delete, Right.Read),
        Use.ChangeFolder => (Right.Delete, Right.Read | Right.Write),
        Use.Read or Use.TempAttributes => (Right.Read, Right.Read),
        Use.ReadForMove => (Right.Read | Right.Delete, Right.Read),
        Use.ReadShared or Use.ListFolder => (Right.Read, Right.All),
        Use.Finish => (Right.Write | Right.Delete, Right.Read),
        _ => (Right.None, Right.All),
    };

    public FsError CheckEmpty(IHeld folder)
    {
        if (Lost(folder) || !Of(folder).IsFolder || !((Handle)folder).Access.HasFlag(Right.Read)) return Error(FsKind.AccessDenied);
        return Of(folder).Children.Count == 0 ? default : Error(FsKind.NotEmpty);
    }

    public FsError CheckNames(IHeld folder, HashSet<string> remaining, CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return new(FsKind.Cancelled);
        if (Lost(folder)) return Error(FsKind.Other);
        if (!Of(folder).IsFolder || ((Handle)folder).Use != Use.ListFolder) return Error(FsKind.AccessDenied);
        foreach (var child in Of(folder).Children)
        {
            if (stop.IsCancellationRequested) return new(FsKind.Cancelled);
            if (!remaining.Remove(child.Name)) return new(FsKind.ProofLost);
        }
        return remaining.Count == 0 ? default : new(FsKind.ProofLost);
    }

    public FsError CreateFolder(IHeld folder, string name, out IHeld? made)
    {
        made = null;
        if (Lost(folder)) return Error(FsKind.Other);
        var parent = Of(folder);
        if (Refuses(parent, name)) return Error(FsKind.AccessDenied);
        if (Child(parent, name) is not null) return Error(FsKind.NameTaken);
        return Take(AddFolder(parent.Path, name), Right.Delete, Right.Read | Right.Write, out made);
    }

    /// <summary>Whether another program could open this stream of a file to write to it now.</summary>
    public bool MayWrite(string path, string stream = "")
    {
        var node = Find(path)!;
        return !node.Open.Any(h => !h.Dead && h.Stream == stream && h.Access != Right.None && !h.Share.HasFlag(Right.Write));
    }

    public FsError FileSystem(IHeld item, out string name)
    {
        name = "";
        if (Lost(item)) return Error(FsKind.Other);
        name = Of(item).Volume.FileSystem;
        return default;
    }

    public FsError Stamp(IHeld item, out ItemStamp? stamp)
    {
        stamp = null;
        if (Lost(item)) return Error(FsKind.Other);
        var node = Of(item);
        var id = node.Volume.GivesIds ? new FileIdentity(node.Volume.Serial, node.Id) : new FileIdentity(node.Volume.Serial, 0);
        stamp = new ItemStamp(id with { OnServer = node.Volume.OnServer }, node.IsFolder ? 0 : node.Data.Length, node.Modified,
            node.Changed, node.Attributes, node.Tag, node.Links) { Created = node.Created };
        return default;
    }

    public string? NormalizedName;
    public FsError NormalizedPath(IHeld item, out string path)
    {
        var error = FinalPath(item, out path);
        if (error.Ok && !Of(item).IsFolder && NormalizedName is { } name) path = name;
        return error;
    }

    public FsError FinalPath(IHeld item, out string path)
    {
        path = "";
        if (Lost(item)) return Error(FsKind.Other);
        path = Of(item).Path;
        return default;
    }

    public FsError CreateAnchor(IHeld folder, string name, out IHeld? anchor)
    {
        anchor = null;
        if (Lost(folder)) return Error(FsKind.Other);
        var parent = Of(folder);
        if (NoFiles == parent) return Error(FsKind.AccessDenied);
        if (Child(parent, name) is not null) return Error(FsKind.NameTaken);
        var node = AddFile(parent.Path, name, "");
        var taken = Take(node, Right.Delete, Right.Read | Right.Write, out anchor);
        ((Handle)anchor!).DeletesOnClose = true;
        return taken;
    }

    /// <summary>
    /// A write in place as Windows does it: the content and size are there at once, the times only when the handle is
    /// closed.
    /// </summary>
    public void WriteInPlace(Handle writer, byte[] data)
    {
        if (!writer.Alive) throw new InvalidOperationException("The writer is no longer open.");
        writer.Node.Data = data;
        writer.OnClose = () => (writer.Node.Modified, writer.Node.Changed) = (Now(), _time);
    }

    /// <summary>Runs in the middle of a copy, as another program would.</summary>
    public Action? WhileCopying;

    /// <summary>The folder that the path of the target leads to by now, when that is not the held one.</summary>
    public Node? Diverted;
    /// <summary>A folder that lets folders be made in it and no files.</summary>
    public Node? NoFiles;
    /// <summary>True for a copy that succeeds without ever calling back.</summary>
    public bool Silent;
    /// <summary>True when the handles of named streams let nothing be read.</summary>
    public bool NamedStreamsUnreadable;

    public FsError Copy(IHeld sourceFolder, string sourceName, IHeld targetFolder, string targetName, ICopyWatch watch)
    {
        if (Lost(sourceFolder) || Lost(targetFolder)) return Error(FsKind.Other);
        var (from, into) = (Of(sourceFolder), Diverted ?? Of(targetFolder));
        if (Child(from, sourceName) is not { } source) return Error(FsKind.NotFound);
        if (!Allows(source, Right.Read)) return Error(FsKind.InUse);
        if (Refuses(into, targetName)) return Error(FsKind.AccessDenied);
        if (Child(into, targetName) is not null) return Error(FsKind.NameTaken);
        var copy = AddFile(into.Path, targetName, "");
        using var writing = new Handle(copy, Right.Write, Right.All);
        using var reading = new Handle(source, Right.Read, Right.All);
        Stamp(reading, out var was);
        Stamp(writing, out var made);
        // STOP from the watch keeps the partial copy. Windows may still clean up on a native
        // failure, which is distinct from a requested stop or a lost connection.
        FsError Stopped(FsKind kind)
        {
            var broken = (watch as IBrokenCopy)?.Broken;
            if ((broken?.Kind ?? kind) is not (FsKind.Cancelled or FsKind.ConnectionLost)) Remove(copy);
            return broken ?? Error(kind);
        }
        if (!Silent && !watch.Started(was!, made!, copy.Path, Of(targetFolder).Path, writing)) return Stopped(FsKind.Cancelled);
        // Windows reports each stream, with handles of the stream, whose size is its own.
        if (into.Volume.KeepsStreams)
            foreach (var bytes in source.Streams.Values)
                if (!watch.StreamStarted(NamedStreamsUnreadable ? null : was! with { Size = bytes.Length }))
                    return Stopped(FsKind.Cancelled);
        var data = source.Data;
        if (data.Length > into.Volume.Free) return Stopped(FsKind.DiskFull);
        copy.Data = data[..(data.Length / 2)];
        if (!watch.Progress(copy.Data.Length)) return Stopped(FsKind.Cancelled);
        WhileCopying?.Invoke();
        // What was already read stays as it was then; the rest is read as it is now.
        copy.Data = [.. data.Take(copy.Data.Length), .. source.Data.Skip(copy.Data.Length)];
        if (into.Volume.KeepsStreams)
            foreach (var (name, bytes) in source.Streams) copy.Streams[name] = [.. bytes];
        (copy.Attributes, copy.Modified) = (source.Attributes, source.Modified);
        return watch.Progress(copy.Data.Length) ? default : Stopped(FsKind.Cancelled);
    }

    /// <summary>The most that one read gives, to be read in parts.</summary>
    public int ReadsAtMost = int.MaxValue;
    /// <summary>What a read through the cache gives instead of what the file holds by now.</summary>
    public readonly Dictionary<Node, byte[]> Cached = [];

    // The content is asked for at each call, so that an open reader sees what was written in place.
    private sealed class Content(FakeFiles disk, Handle handle, Func<byte[]> data, bool pastCache) : IContent
    {
        public FsError CheckHandle(out long size)
        {
            size = data().LongLength;
            return handle.Alive && !handle.DeletesOnClose ? default : Error(FsKind.Other);
        }

        public FsError Read(long at, Span<byte> into, out int read)
        {
            read = 0;
            if (!handle.Alive) return Error(FsKind.Other);
            // What Windows asks of a read past the cache.
            if (pastCache && (into.Length % 4096 != 0 || Address(into) % 4096 != 0 || at % 4096 != 0))
                return Error(FsKind.Other);
            var now = data();
            var from = (int)Math.Min(at, now.Length);
            read = Math.Min(Math.Min(into.Length, disk.ReadsAtMost), now.Length - from);
            now.AsSpan(from, read).CopyTo(into);
            return default;
        }

        private static unsafe nint Address(Span<byte> of)
        {
            fixed (byte* start = of) return (nint)start;
        }

        public void Dispose() => handle.Dispose();
    }

    public FsError OpenContent(IHeld file, string stream, bool pastCache, bool noWriters, out IContent? content)
    {
        content = null;
        if (Lost(file)) return Error(FsKind.Other);
        var node = Of(file);
        var opened = stream.Length == 0 ? node.Data : node.Streams.GetValueOrDefault(stream);
        if (opened is null) return Error(FsKind.NotFound);
        byte[] Current() => stream.Length != 0 ? node.Streams.GetValueOrDefault(stream, opened)
            : !pastCache && Cached.TryGetValue(node, out var old) ? old : node.Data;
        var taken = Take(node, Right.Read, noWriters ? Right.Read | Right.Delete : Right.All, out var held, stream: stream);
        if (taken.Ok)
        {
            var reader = (Handle)held!;
            reader.ReaderOf = (Handle)file;
            content = new Content(this, reader, Current, pastCache);
        }
        return taken;
    }

    public FsError Streams(IHeld item, out IReadOnlyList<NamedStream> streams)
    {
        streams = [];
        if (Lost(item)) return Error(FsKind.Other);
        streams = [.. Of(item).Streams.Select(s => new NamedStream(s.Key, s.Value.Length))];
        return default;
    }

    public FsError KeepsStreams(IHeld folder, out bool keeps)
    {
        keeps = false;
        if (Lost(folder)) return Error(FsKind.Other);
        keeps = Of(folder).Volume.KeepsStreams;
        return default;
    }

    public Action<Node>? AfterSettingAttributes;

    public FsError SetBasic(IHeld item, FileAttributes attributes, long modified, long created = 0)
    {
        if (Lost(item)) return Error(FsKind.Other);
        // Only these ask for the right to write attributes.
        if (((Handle)item).Use is not (Use.Attributes or Use.TempAttributes or Use.Finish)) return Error(FsKind.AccessDenied);
        var node = Of(item);
        node.Attributes = attributes;
        AfterSettingAttributes?.Invoke(node);
        if (modified != 0) node.Modified = modified;
        ((Handle)item).TimeSet |= modified != 0;
        if (created != 0) node.Created = created;
        node.Changed = Now();
        return default;
    }

    public FsError Flush(IHeld item) =>
        !Lost(item) && ((Handle)item).Access.HasFlag(Right.Write) ? default : Error(FsKind.AccessDenied);

    private static bool Busy(Node node) => node.Children.Any(c => c.Open.Any(h => !h.Dead && h.Access != Right.None) || Busy(c));

    public FsError Rename(IHeld item, IHeld? targetFolder, string name)
    {
        if (Lost(item) || targetFolder is not null && Lost(targetFolder)) return Error(FsKind.Other);
        if (!((Handle)item).Access.HasFlag(Right.Delete)) return Error(FsKind.AccessDenied);
        var node = Of(item);
        var into = targetFolder is null ? node.Parent! : Of(targetFolder);
        if (Refuses(into, name)) return Error(FsKind.AccessDenied);
        if (into.Volume != node.Volume) return Error(FsKind.OtherVolume);
        for (var at = into; at is not null; at = at.Parent)
            if (at == node) return Error(FsKind.Other);
        if (Child(into, name) is { } other && other != node)
        {
            if (other.Body != node.Body) return Error(FsKind.NameTaken);
            // As Windows does it for another name of the same file: success, and one name is gone.
            Remove(node);
            return default;
        }
        if (node.IsFolder && Busy(node)) return Error(FsKind.InUse);
        node.Parent!.Children.Remove(node);
        (node.Parent, node.Name, node.Changed) = (into, name, Now());
        Tunnel(node);
        into.Children.Add(node);
        // As observed on NTFS: a renamed file is marked for backup, which shows once the handle is closed.
        if (!node.IsFolder)
        {
            var handle = (Handle)item;
            handle.OnClose += () => node.Attributes = node.Attributes & ~FileAttributes.Normal | FileAttributes.Archive;
        }
        return default;
    }

    /// <summary>The creation time that Windows gives a file renamed to a name just freed (tunnelling).</summary>
    public long Tunnelled;

    private void Tunnel(Node node)
    {
        if (Tunnelled != 0 && !node.IsFolder) node.Created = Tunnelled;
    }

    public FsError LookAt(string path, out ItemStamp? stamp)
    {
        stamp = null;
        if (Find(path) is not { } node) return Error(FsKind.NotFound);
        using var held = new Handle(node, Right.None, Right.All);
        return Stamp(held, out stamp);
    }

    public AccessList? ReadAccess(IHeld item) => Lost(item) || !Of(item).Volume.KeepsPermissions ? null : Of(item).Access;

    public static readonly string OwnerRights = Convert.ToHexString([1, 1, 0, 0, 0, 0, 0, 3, 4, 0, 0, 0]);
    public FsError? PrivateFails;
    /// <summary>A server that keeps a line for OWNER RIGHTS and does not honour it; the list is put back.</summary>
    public bool IgnoresOwnerRights;

    public FsError MakePrivate(IHeld copy)
    {
        if (Lost(copy)) return Error(FsKind.Other);
        var node = Of(copy);
        if (PrivateFails is { } failed) return failed;
        if (RefusePermissionChange) return new(FsKind.AccessDenied, 5);
        if (IgnoresOwnerRights) return Error(FsKind.AccessDenied);
        if (!node.Volume.KeepsPermissions || node.Access is not { } before) return Error(FsKind.Other);
        node.Access = new AccessList(before.Owner, [new Ace(false, 0, 0x001F_01FF, OwnerRights)]);
        node.Protected = true;
        return default;
    }

    // The list as bytes, in the form that Windows keeps it.
    public FsError ReadExactAccess(IHeld item, out FileDacl? list)
    {
        list = null;
        if (ReadAccess(item) is not { } access) return Error(FsKind.Other);
        var length = 8;
        foreach (var ace in access.Aces)
        {
            var size = 8 + ace.Sid.Length / 2;
            if (size > ushort.MaxValue - length) return Error(FsKind.Other);
            length += size;
        }
        var bytes = new byte[length];
        bytes[0] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), (ushort)length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), (ushort)access.Aces.Count);
        var at = 8;
        foreach (var ace in access.Aces)
        {
            var entry = bytes.AsSpan(at, 8 + ace.Sid.Length / 2);
            entry[0] = (byte)(ace.Deny ? 1 : 0);
            entry[1] = ace.Flags;
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], (ushort)entry.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], ace.Mask);
            if (Convert.FromHexString(ace.Sid, entry[8..], out _, out _) != OperationStatus.Done) return Error(FsKind.Other);
            at += entry.Length;
        }
        list = FileDacl.Read(bytes, (ushort)(Of(item).Protected ? 0x1004 : 0x0004));
        return list is null ? Error(FsKind.Other) : default;
    }

    /// <summary>A share with Change but not Full Control refuses a request to change a DACL.</summary>
    public bool RefusePermissionChange;
    public Action? AfterPermissionChange;

    public FsError MatchPermissions(IHeld original, IHeld copy, bool apply)
    {
        if (original is not Handle { Use: Use.ReadForMove, KeepsWritersOut: true } guard
            || copy is not Handle { Use: Use.Finish, KeepsWritersOut: true } temp
            || !Stamp(guard, out var old).Ok || !Stamp(temp, out var made).Ok || !PermissionPair.CanMatch(old, made)
            || guard.Node.Access is not { } wanted || temp.Node.Access is not { } before) return Error(FsKind.Other);
        var protect = guard.Node.Protected;
        var entries = wanted.Aces.ToArray();
        bool Matches(Node node) => node.Protected == protect && node.Access is { } list && entries.SequenceEqual(list.Aces);
        if (Matches(temp.Node)) return default;
        if (!apply) return Error(FsKind.Other);
        if (RefusePermissionChange) return new(FsKind.AccessDenied, 5);
        temp.Node.Access = new AccessList(before.Owner, [.. entries]);
        temp.Node.Protected = protect;
        temp.Node.Changed = Now();
        AfterPermissionChange?.Invoke();
        return guard.KeepsWritersOut && temp.KeepsWritersOut && Matches(guard.Node) && Matches(temp.Node)
            && Stamp(guard, out var current).Ok && Stamp(temp, out var actual).Ok && PermissionPair.CanMatch(current, actual)
            && current == old && actual!.Id.IsSameAs(made!.Id) && actual.Id.OnServer == made.Id.OnServer
            ? default : Error(FsKind.Other);
    }

    public string? User = Owner;
    /// <summary>The owner of what is made, when that is not the user, as for an elevated program.</summary>
    public string? MadeFor;
    public Account? CurrentUser() => User is null ? null : new Account(User, MadeFor ?? User);
}

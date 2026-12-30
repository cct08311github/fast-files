namespace FastFiles.Core.Archives;

internal sealed class ZipNode
{
    private static readonly IReadOnlyList<ZipNode> None = [];

    public required string Name { get; init; }
    public ZipNode? Parent { get; init; }
    public required bool IsFolder { get; init; }
    /// <summary>Of a folder: the first of its own entries, null if it has none.</summary>
    public ZipEntry? Entry { get; internal set; }
    /// <summary>A folder may carry a refusal of its own entry and still be entered; see <see cref="CanExtract"/>.</summary>
    public ZipRefusal Refusal { get; internal set; }
    public IReadOnlyList<ZipNode> Children => ChildList ?? None;
    public long Size { get; internal set; }
    public long ModifiedUtc { get; internal set; }
    public bool CanExtract { get; internal set; }

    internal List<ZipNode>? ChildList;
}

/// <summary>An entry that will not be unpacked. The name is as decoded, to be drawn like any other name.</summary>
internal sealed record ZipLeftOut(ZipEntry Entry, string Name, ZipRefusal Why);

/// <summary>The entries as a tree, with the names that cannot stand side by side marked.</summary>
internal sealed class ZipContents
{
    internal const int MostDepth = 64, MostNodes = 400_000;

    public ZipNode Root { get; }
    public IReadOnlyList<ZipLeftOut> LeftOut { get; }
    public int Files { get; }
    public bool HasUnflaggedNonAscii { get; }

    private ZipContents(ZipNode root, List<ZipLeftOut> leftOut, int files, bool hasUnflaggedNonAscii)
    {
        Root = root;
        LeftOut = leftOut;
        Files = files;
        HasUnflaggedNonAscii = hasUnflaggedNonAscii;
    }

    public static ZipContents Build(ZipReader reader, ZipNames names, CancellationToken stop) =>
        Build(reader.Entries, names, stop);

    internal static ZipContents Build(IReadOnlyList<ZipEntry> entries, ZipNames names, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        return new Builder(entries, names, stop).Build();
    }

    private sealed class Builder(IReadOnlyList<ZipEntry> entries, ZipNames names, CancellationToken stop)
    {
        private readonly ZipNode root = new() { Name = "", IsFolder = true, CanExtract = true };
        // By exact spelling; spellings that differ only in case are judged when the tree is complete.
        private readonly Dictionary<(ZipNode Parent, string Name), ZipNode> folders = [];
        private readonly Dictionary<ZipNode, List<ZipEntry>> own = [];
        private readonly ZipRefusal[] reasons = new ZipRefusal[entries.Count];
        private int nodes, files;

        public ZipContents Build()
        {
            var hasUnflaggedNonAscii = false;
            foreach (var entry in entries)
            {
                stop.ThrowIfCancellationRequested();
                // A different coding can help even when this reading has to leave the name out.
                if (!hasUnflaggedNonAscii && !entry.Utf8Flag && entry.RawName.Span.ContainsAnyExceptInRange((byte)0, (byte)127))
                    hasUnflaggedNonAscii = true;
                Place(entry);
            }
            Settle(root, ZipRefusal.None);
            var leftOut = new List<ZipLeftOut>();
            foreach (var entry in entries)
            {
                stop.ThrowIfCancellationRequested();
                if (reasons[entry.Index] != ZipRefusal.None)
                    leftOut.Add(new(entry, names.Decode(entry) ?? Readable(entry.RawName.Span), reasons[entry.Index]));
            }
            stop.ThrowIfCancellationRequested();
            return new ZipContents(root, leftOut, files, hasUnflaggedNonAscii);
        }

        private void Place(ZipEntry entry)
        {
            var name = names.Decode(entry);
            string[] parts = [];
            var isFolder = false;
            if (name is null || !ZipNames.TrySplit(name, out parts, out isFolder))
            {
                reasons[entry.Index] = entry.Refusal != ZipRefusal.None ? entry.Refusal
                    : name is null ? ZipRefusal.Undecodable : ZipRefusal.Name;
                return;
            }
            // A few bytes can name many levels, so both limits are checked before anything is made.
            if (parts.Length > MostDepth) throw new ZipException(ZipProblem.TooDeep);
            var depth = isFolder ? parts.Length : parts.Length - 1;
            var node = root;
            var at = 0;
            for (; at < depth && folders.TryGetValue((node, parts[at]), out var found); at++) node = found;
            if (parts.Length - at > MostNodes - nodes) throw new ZipException(ZipProblem.TooMany);
            for (; at < depth; at++)
            {
                var child = Add(node, parts[at], isFolder: true);
                folders.Add((node, parts[at]), child);
                node = child;
            }

            reasons[entry.Index] = entry.Refusal != ZipRefusal.None ? entry.Refusal
                : Contradicts(entry, isFolder) ? ZipRefusal.Inconsistent : ZipRefusal.None;
            if (!isFolder) Add(node, parts[^1], isFolder: false).Entry = entry;
            else if (own.TryGetValue(node, out var list)) list.Add(entry);
            else own.Add(node, [entry]);
        }

        private ZipNode Add(ZipNode parent, string name, bool isFolder)
        {
            var child = new ZipNode { Name = name, Parent = parent, IsFolder = isFolder };
            (parent.ChildList ??= []).Add(child);
            nodes++;
            return child;
        }

        private static bool Contradicts(ZipEntry entry, bool isFolder)
        {
            var type = entry.ExternalAttributes >> 16 & 0xF000;
            return isFolder
                ? entry.Size != 0 || entry.Crc != 0 || type == 0x8000
                : type == 0x4000 || (entry.ExternalAttributes & 0x10) != 0;
        }

        // At most MostDepth deep.
        private void Settle(ZipNode folder, ZipRefusal inherited)
        {
            var groups = inherited == ZipRefusal.None ? Groups(folder.Children) : null;
            foreach (var child in folder.Children)
            {
                stop.ThrowIfCancellationRequested();
                var conflict = groups is null ? inherited : groups[child.Name].Why;
                if (!child.IsFolder)
                {
                    var index = child.Entry!.Index;
                    if (reasons[index] == ZipRefusal.None) reasons[index] = conflict;
                    child.Refusal = reasons[index];
                    child.CanExtract = child.Refusal == ZipRefusal.None;
                    if (child.CanExtract) files++;
                    child.Size = child.Entry.Size;
                    child.ModifiedUtc = child.Entry.ModifiedUtc;
                }
                else
                {
                    Settle(child, conflict);
                    child.CanExtract = conflict == ZipRefusal.None;
                    child.Refusal = conflict;
                    if (own.TryGetValue(child, out var list))
                    {
                        foreach (var entry in list)
                        {
                            stop.ThrowIfCancellationRequested();
                            if (reasons[entry.Index] == ZipRefusal.None)
                                reasons[entry.Index] = conflict != ZipRefusal.None ? conflict
                                    : list.Count > 1 ? ZipRefusal.SameName : ZipRefusal.None;
                        }
                        child.Entry = list[0];
                        child.Refusal = reasons[list[0].Index];
                        if (child.Refusal == ZipRefusal.None) child.ModifiedUtc = list[0].ModifiedUtc;
                        // A refused entry cannot create an empty folder on its own. Its children may
                        // still need a plain parent, just as if the archive had omitted that entry.
                        else child.CanExtract = conflict == ZipRefusal.None && child.Children.Any(n => n.CanExtract);
                    }
                }
                if (child.CanExtract) folder.Size += Math.Min(child.Size, long.MaxValue - folder.Size);
            }
        }

        /// <summary>The children that share one name when case is ignored.</summary>
        private readonly record struct Group(string Spelling, bool Differs, bool Folder, bool File, bool Several)
        {
            // Another spelling decides first. Folders of one spelling are one node, so what is left is two files.
            public ZipRefusal Why => Differs ? ZipRefusal.SameName
                : Folder && File ? ZipRefusal.FileAndFolder
                : Several ? ZipRefusal.SameName
                : ZipRefusal.None;
        }

        private Dictionary<string, Group> Groups(IReadOnlyList<ZipNode> children)
        {
            stop.ThrowIfCancellationRequested();
            var groups = new Dictionary<string, Group>(children.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var child in children)
            {
                stop.ThrowIfCancellationRequested();
                groups[child.Name] = groups.TryGetValue(child.Name, out var group)
                    ? new(group.Spelling, group.Differs || group.Spelling != child.Name,
                        group.Folder || child.IsFolder, group.File || !child.IsFolder, Several: true)
                    : new(child.Name, false, child.IsFolder, !child.IsFolder, false);
            }
            return groups;
        }

        private static string Readable(ReadOnlySpan<byte> raw) =>
            string.Create(raw.Length, raw, static (text, bytes) =>
            {
                for (var i = 0; i < text.Length; i++) text[i] = bytes[i] < 0x80 ? (char)bytes[i] : '?';
            });
    }
}

using FastFiles.Core;
using FastFiles.Core.Archives;

namespace FastFiles.App;

internal enum ZipSort { Name, Size, Time }
/// <summary>Covered: a folder above is checked. Partial: something below is checked.</summary>
internal enum ZipMark { None, Checked, Covered, Partial, Refused }
internal enum ZipChecking { Done, AncestorChecked, NotAllowed }

/// <summary>
/// Where the window of an archive stands and what is checked in it. For display and choice only; it outlives the window,
/// so that the same place is shown again.
/// </summary>
internal sealed class ZipView
{
    private readonly HashSet<ZipNode> _checked = [];
    private (long Files, long Bytes)? _selectedTotals;
    // How many checked nodes lie below a folder.
    private readonly Dictionary<ZipNode, int> _below = [];
    private readonly Dictionary<ZipNode, (ZipNode[] Rows, int Folders)> _byName = [];
    // The folder shown, in the order shown, before the filter.
    private ZipNode[]? _sorted;
    private ZipNode[]? _rows;
    private string _filter = "";

    internal ZipView(ZipContents contents, ZipNameCoding wanted = ZipNameCoding.Automatic, ZipNameCoding used = ZipNameCoding.Utf8)
    {
        Contents = contents;
        (Wanted, Used) = (wanted, used);
        Folder = contents.Root;
    }

    // Read from the same open archive each time. A new decoding has a new tree, never the old checks.
    internal static (ZipView? View, string? Error) Read(ZipReader reader, ZipNameCoding coding, bool toOther, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var names = ZipNames.For(reader.Entries, coding, ZipNames.OemPage(), stop);
        try
        {
            var contents = ZipContents.Build(reader, names, stop);
            var offerCoding = coding != ZipNameCoding.Automatic || contents.HasUnflaggedNonAscii;
            stop.ThrowIfCancellationRequested();
            return (new ZipView(contents, coding, names.Used) { ToOther = toOther, OfferCoding = offerCoding }, null);
        }
        catch (ZipException error) { return (null, ZipText.Problem(error.Problem)); }
    }

    // A rejected coding has no tree of its own. Keep the place and the checks on the last valid one.
    internal (ZipView View, string? Warning) ChangeCoding(ZipReader reader, ZipNameCoding coding, CancellationToken stop)
    {
        var (next, problem) = Read(reader, coding, ToOther, stop);
        return next is null ? (this, ZipText.CodingFailed(coding, problem)) : (next, null);
    }

    internal ZipContents Contents { get; }
    /// <summary>The coding that was asked for, and the one that the names without the flag were read with.</summary>
    internal ZipNameCoding Wanted { get; }
    internal ZipNameCoding Used { get; }
    internal bool OfferCoding { get; private init; }

    internal ZipNode Folder { get; private set; }
    internal ZipSort Order { get; private set; }
    internal bool Descending { get; private set; }
    /// <summary>The row that the window was on.</summary>
    internal ZipNode? Cursor { get; set; }
    internal bool ToOther { get; set; } = true;

    /// <summary>The files that can be unpacked, in the whole archive.</summary>
    internal long Files => Contents.Files;
    internal long Bytes => Contents.Root.Size;
    internal int LeftOut => Contents.LeftOut.Count;
    internal bool CanUnpack => Contents.Root.Children.Any(node => node.CanExtract);

    /// <summary>The names from the top to the folder shown; "" at the top. Not yet fit to be drawn.</summary>
    internal string Path
    {
        get
        {
            var parts = new List<string>();
            for (var at = Folder; at.Parent is not null; at = at.Parent) parts.Add(at.Name);
            parts.Reverse();
            return string.Join('\\', parts);
        }
    }

    internal IReadOnlyList<ZipNode> Rows
    {
        get
        {
            if (_rows is not null) return _rows;
            _sorted ??= Sorted();
            var filter = new NameFilter(_filter);
            if (filter.IsEmpty) return _rows = _sorted;
            var shown = new List<ZipNode>();
            foreach (var node in _sorted)
                if (filter.Matches(node.Name)) shown.Add(node);
            return _rows = [.. shown];
        }
    }

    internal string Filter
    {
        get => _filter;
        set
        {
            if (_filter == value) return;
            _filter = value;
            _rows = null;
        }
    }

    internal bool Enter(ZipNode node)
    {
        if (!node.IsFolder || node.Parent != Folder) return false;
        Show(node);
        Cursor = null;
        return true;
    }

    /// <summary>To the folder above, with the cursor on the one that was left.</summary>
    internal bool Up()
    {
        if (Folder.Parent is not { } parent) return false;
        Cursor = Folder;
        Show(parent);
        return true;
    }

    private void Show(ZipNode folder)
    {
        Folder = folder;
        _filter = "";
        (_sorted, _rows) = (null, null);
    }

    internal void Sort(ZipSort order, bool descending)
    {
        if (!Enum.IsDefined(order)) throw new ArgumentOutOfRangeException(nameof(order));
        (Order, Descending) = (order, descending);
        (_sorted, _rows) = (null, null);
    }

    // Cache only the order of names, not the sort keys. The tree never changes within a view.
    private ZipNode[] Sorted()
    {
        if (Folder.Children.Count < 2) return Folder.Children.ToArray();
        if (!_byName.TryGetValue(Folder, out var names))
            _byName[Folder] = names = ByName(Folder.Children);
        if (Order == ZipSort.Name && !Descending) return names.Rows;

        // An earlier array can still be in the window. Always rearrange a copy, folders first.
        var rows = (ZipNode[])names.Rows.Clone();
        Arrange(rows.AsSpan(0, names.Folders));
        Arrange(rows.AsSpan(names.Folders));
        return rows;
    }

    private static (ZipNode[] Rows, int Folders) ByName(IReadOnlyList<ZipNode> nodes)
    {
        var keys = new byte[nodes.Count][];
        if (nodes.Count > 2000)
            Parallel.For(0, nodes.Count, i => keys[i] = NameOrder.KeyOf(nodes[i].Name));
        else
            for (var i = 0; i < nodes.Count; i++) keys[i] = NameOrder.KeyOf(nodes[i].Name);
        var places = new int[nodes.Count];
        var folders = 0;
        for (var i = 0; i < places.Length; i++)
        {
            places[i] = i;
            if (nodes[i].IsFolder) folders++;
        }
        Array.Sort(places, (a, b) =>
        {
            var result = NameOrder.Compare(keys[a], keys[b]);
            if (result == 0) result = string.CompareOrdinal(nodes[a].Name, nodes[b].Name);
            return result != 0 ? result : a.CompareTo(b);
        });
        var rows = new ZipNode[nodes.Count];
        int folder = 0, file = folders;
        foreach (var place in places)
        {
            var node = nodes[place];
            rows[node.IsFolder ? folder++ : file++] = node;
        }
        return (rows, folders);
    }

    private void Arrange(Span<ZipNode> rows)
    {
        if (rows.Length < 2) return;
        if (Descending)
        {
            rows.Reverse();
            // Even in reverse order, entries with exactly the same name keep their original positions relative to one another.
            for (var i = 0; i < rows.Length;)
            {
                var next = i + 1;
                while (next < rows.Length && rows[next].Name == rows[i].Name) next++;
                if (next > i + 1) rows[i..next].Reverse();
                i = next;
            }
        }
        if (Order == ZipSort.Name) return;
        // Sort numeric values, breaking ties by the position already established above.
        var keys = new (long Value, int Position)[rows.Length];
        var ordered = true;
        for (var i = 0; i < rows.Length; i++)
        {
            var value = Order == ZipSort.Size ? rows[i].Size : rows[i].ModifiedUtc;
            keys[i] = (Descending ? ~value : value, i);
            if (i > 0 && keys[i - 1].Value > keys[i].Value) ordered = false;
        }
        if (!ordered) keys.AsSpan().Sort(rows);
    }

    private bool Covered(ZipNode node)
    {
        for (var at = node.Parent; at is not null; at = at.Parent)
            if (_checked.Contains(at)) return true;
        return false;
    }

    internal ZipMark MarkOf(ZipNode node) =>
        !node.CanExtract ? ZipMark.Refused
        : _checked.Contains(node) ? ZipMark.Checked
        : Covered(node) ? ZipMark.Covered
        : _below.ContainsKey(node) ? ZipMark.Partial
        : ZipMark.None;

    internal int CheckedCount => _checked.Count;
    internal bool HasChecks => CheckedCount > 0;
    internal bool ChildrenCovered => _checked.Contains(Folder) || Covered(Folder);

    // The command takes the checks across folders and filters. Count a checked folder as one visible choice.
    internal bool HasHiddenChecks => HasChecks && !_checked.IsSubsetOf(Rows);

    internal ZipChecking Toggle(ZipNode node)
    {
        if (!node.CanExtract || node.Parent is null) return ZipChecking.NotAllowed;
        if (Covered(node)) return ZipChecking.AncestorChecked;
        if (_checked.Contains(node)) Remove(node);
        else
        {
            if (_below.ContainsKey(node))
                foreach (var under in _checked.Where(other => Under(other, node)).ToArray()) Remove(under);
            Add(node);
        }
        return ZipChecking.Done;
    }

    private static bool Under(ZipNode node, ZipNode folder)
    {
        for (var at = node.Parent; at is not null; at = at.Parent)
            if (at == folder) return true;
        return false;
    }

    private void Add(ZipNode node)
    {
        if (!_checked.Add(node)) return;
        _selectedTotals = null;
        for (var at = node.Parent; at is not null; at = at.Parent) _below[at] = _below.GetValueOrDefault(at) + 1;
    }

    private void Remove(ZipNode node)
    {
        if (!_checked.Remove(node)) return;
        _selectedTotals = null;
        for (var at = node.Parent; at is not null; at = at.Parent)
            if (_below[at] == 1) _below.Remove(at);
            else _below[at]--;
    }

    /// <summary>Checks the rows shown, after the filter, that can be unpacked.</summary>
    internal ZipChecking CheckAllShown()
    {
        if (ChildrenCovered) return ZipChecking.AncestorChecked;
        var taken = Rows.Where(node => node.CanExtract).ToHashSet();
        if (taken.Count == 0) return ZipChecking.NotAllowed;
        // One pass over what is checked, however many folders are among the rows.
        foreach (var under in _checked.Where(node => UnderOneOf(node, taken)).ToArray()) Remove(under);
        foreach (var node in taken) Add(node);
        return ZipChecking.Done;

        static bool UnderOneOf(ZipNode node, HashSet<ZipNode> folders)
        {
            for (var at = node.Parent; at is not null; at = at.Parent)
                if (folders.Contains(at)) return true;
            return false;
        }
    }

    internal void ClearChecks()
    {
        _checked.Clear();
        _below.Clear();
        _selectedTotals = (0, 0);
    }

    /// <summary>The checked nodes; none of them lies below another.</summary>
    internal IReadOnlyList<ZipNode> Selected => [.. _checked];

    /// <summary>The files and their size that the checked nodes stand for.</summary>
    internal (long Files, long Bytes) SelectedTotals
    {
        get
        {
            if (_selectedTotals is { } totals) return totals;
            long files = 0, bytes = 0;
            foreach (var node in _checked) Sum(node);
            _selectedTotals = (files, bytes);
            return (files, bytes);

            void Sum(ZipNode node)
            {
                if (!node.CanExtract) return;
                if (node.IsFolder)
                {
                    foreach (var child in node.Children) Sum(child);
                    return;
                }
                files++;
                bytes += Math.Min(node.Size, long.MaxValue - bytes);
            }
        }
    }
}

using System.IO.Enumeration;

namespace FastFiles.Core;

/// <summary>Patterns like "*.pdf;*.doc*". A word without * or ? finds names that contain it.</summary>
public sealed class Pattern
{
    private readonly string[] _parts;

    public Pattern(string text) =>
        _parts = [.. text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p == "*.*" ? "*" : p.IndexOfAny(['*', '?']) >= 0 ? p : $"*{p}*")];

    public bool IsEmpty => _parts.Length == 0;

    public bool Matches(string name)
    {
        foreach (var part in _parts)
            if (FileSystemName.MatchesSimpleExpression(part, name)) return true;
        return false;
    }
}

/// <summary>What a command is about. Hidden counts marks that are not among the shown entries.</summary>
public readonly record struct Choice(FileEntry[] Items, int Hidden)
{
    /// <summary>What to say about marked files that are not part of this, or null: nothing is left out unsaid.</summary>
    public string? SaysLeftOut => Hidden == 0 ? null
        : $"另有 {Hidden:N0} 個已選取但沒有顯示，{(Items.Length == 0 ? "畫面上沒有已選取的項目。" : "這次沒有包含。")}";
}

/// <summary>
/// The marked names of one list. Choosing by pattern, ending or inversion takes files only, as Total Commander does;
/// "all" takes folders too. Nothing that cannot be seen is ever chosen for a command.
/// </summary>
public sealed class MarkSet
{
    // Name, and whether it was a folder when it was marked.
    private Dictionary<string, bool> _marked = New(), _previous = New(), _remembered = New();

    private static Dictionary<string, bool> New() => new(StringComparer.Ordinal);

    // Marks that AsItIs handed out: copied before the next change, so that the other side keeps what it got.
    private Dictionary<string, bool>? _lent;

    /// <summary>The marks of this moment, which later changes do not reach. Nothing is copied until one comes.</summary>
    public MarkSet AsItIs() => new() { _marked = _marked, _lent = _lent = _marked };

    private void Own()
    {
        if (_lent is null) return;
        if (ReferenceEquals(_marked, _lent)) _marked = new(_marked, StringComparer.Ordinal);
        if (ReferenceEquals(_previous, _lent)) _previous = new(_previous, StringComparer.Ordinal);
        if (ReferenceEquals(_remembered, _lent)) _remembered = new(_remembered, StringComparer.Ordinal);
        _lent = null;
    }

    /// <summary>Grows with every change, so that totals are only counted again when needed.</summary>
    public int Version { get; private set; }

    public int Count => _marked.Count;
    public bool CanRestore => _previous.Count > 0;
    public bool CanRecall => _remembered.Count > 0;

    public bool Contains(string name) => _marked.ContainsKey(name);

    public void Add(FileEntry entry)
    {
        Own();
        if (_marked.TryAdd(entry.Name, entry.IsFolder)) Version++;
    }

    public void Toggle(FileEntry entry)
    {
        Own();
        if (!_marked.Remove(entry.Name)) _marked[entry.Name] = entry.IsFolder;
        Version++;
    }

    /// <summary>
    /// The marked entries that are shown, or else the one under the cursor. With marks that are all hidden the result
    /// is empty: the cursor never stands in for them.
    /// </summary>
    public Choice Choose(IEnumerable<FileEntry> shown, FileEntry? cursor)
    {
        if (_marked.Count == 0) return new Choice(cursor is { } entry ? [entry] : [], 0);
        FileEntry[] items = [.. shown.Where(e => _marked.ContainsKey(e.Name))];
        return new Choice(items, _marked.Count - items.Length);
    }

    /// <summary>For a menu or a drag that starts on a row: an unmarked row is meant alone.</summary>
    public Choice ChooseAt(IEnumerable<FileEntry> shown, FileEntry row) =>
        Contains(row.Name) ? Choose(shown, row) : new Choice([row], 0);

    /// <summary>Every way of clearing keeps what was there for <see cref="Restore"/>.</summary>
    public void Clear()
    {
        Own();
        if (_marked.Count == 0) return;
        Keep();
        _marked.Clear();
        Version++;
    }

    /// <summary>Entries of another folder: nothing is marked and nothing is kept.</summary>
    public void Forget()
    {
        Own();
        _marked.Clear();
        _previous.Clear();
        _remembered.Clear();
        Version++;
    }

    /// <summary>
    /// After a folder has been read to its end: drops what is gone, or has turned from a file into a folder or back.
    /// Content that is only part of the folder drops nothing.
    /// </summary>
    public void Reconcile(Listing listing)
    {
        Own();
        if (!listing.Complete || listing.Problem is not null || _marked.Count + _previous.Count + _remembered.Count == 0) return;
        var now = New();
        foreach (ref readonly var entry in listing.Entries) now[entry.Name] = entry.IsFolder;
        foreach (var marks in (Dictionary<string, bool>[])[_marked, _previous, _remembered])
            foreach (var (name, folder) in marks)
                if (!now.TryGetValue(name, out var still) || still != folder) marks.Remove(name);
        Version++;
    }

    public void All(IEnumerable<FileEntry> shown)
    {
        Own();
        Keep();
        foreach (var entry in shown) _marked[entry.Name] = entry.IsFolder;
        Version++;
    }

    public void Match(IEnumerable<FileEntry> shown, Pattern pattern, bool mark)
    {
        Own();
        Keep();
        foreach (var entry in shown)
        {
            if (entry.IsFolder || !pattern.Matches(entry.Name)) continue;
            if (mark) _marked[entry.Name] = false;
            else _marked.Remove(entry.Name);
        }
        Version++;
    }

    public void Invert(IEnumerable<FileEntry> shown)
    {
        Own();
        Keep();
        foreach (var entry in shown)
            if (!entry.IsFolder && !_marked.Remove(entry.Name)) _marked[entry.Name] = false;
        Version++;
    }

    public void SameEnding(IEnumerable<FileEntry> shown, FileEntry like)
    {
        Own();
        if (like.IsFolder) return;
        Keep();
        var ending = like.Extension.ToString();
        foreach (var entry in shown)
            if (!entry.IsFolder && entry.Extension.Equals(ending, StringComparison.OrdinalIgnoreCase)) _marked[entry.Name] = false;
        Version++;
    }

    private void Keep()
    {
        if (_marked.Count > 0) _previous = new(_marked, StringComparer.Ordinal);
    }

    /// <summary>The marks before the last change of many. Again brings back what was there before this.</summary>
    public void Restore()
    {
        Own();
        if (_previous.Count == 0) return;
        (_marked, _previous) = (_previous, _marked);
        Version++;
    }

    /// <summary>The user's own slot, which no other change touches.</summary>
    public void Remember()
    {
        if (_marked.Count > 0) _remembered = new(_marked, StringComparer.Ordinal);
    }

    public void Recall()
    {
        Own();
        if (_remembered.Count == 0) return;
        Keep();
        _marked = new(_remembered, StringComparer.Ordinal);
        Version++;
    }
}

public static class CopyText
{
    /// <summary>
    /// False for a name that must not go to the clipboard: a control character or a line break could act as a command
    /// where it is pasted, and a mark that turns the text could make it read as another.
    /// </summary>
    public static bool IsSafe(string name)
    {
        foreach (var c in name)
            if (char.IsControl(c) || SafeNames.TurnsText(c) || c is '\u2028' or '\u2029') return false;
        return true;
    }
}

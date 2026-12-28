using System.IO.Enumeration;

namespace FastFiles.Core;

/// <summary>Patterns like "*.pdf;*.doc*". A word without * or ? finds names that contain it.</summary>
public sealed class Pattern
{
    private readonly string[] _parts;

    public Pattern(string text) =>
        _parts = [.. text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(Expression)];

    private static string Expression(string word)
    {
        if (word == "*.*") return "*";
        // Only ASCII * and ? are operators. A backslash cannot erase a character or escape a wildcard.
        var contains = word.AsSpan().IndexOfAny('*', '?') < 0;
        var expression = string.Create(word.Length, word, static (target, source) =>
        {
            for (var i = 0; i < target.Length; i++)
                target[i] = source[i] is '*' or '?' ? source[i] : Literal(source[i]);
        });
        return contains ? $"*{expression}*" : expression;
    }

    // Use the full-width spelling on both sides for literal characters with a meaning in the matcher.
    private static char Literal(char c) => FindFolding.Of(c) switch
    {
        '*' => '＊',
        '?' => '？',
        '\\' => '＼',
        var folded => folded,
    };

    public bool IsEmpty => _parts.Length == 0;

    public bool Matches(string name)
    {
        Span<char> text = name.Length <= 256 ? stackalloc char[name.Length] : new char[name.Length];
        for (var i = 0; i < text.Length; i++) text[i] = Literal(name[i]);
        foreach (var part in _parts)
            if (FileSystemName.MatchesSimpleExpression(part, text, ignoreCase: false)) return true;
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
    // A directory can change during enumeration. Two rows with one path cannot be acted on separately.
    private HashSet<string>? _ambiguous;

    private static Dictionary<string, bool> New() => new(StringComparer.Ordinal);

    // Marks that AsItIs handed out: copied before the next change, so that the other side keeps what it got.
    private Dictionary<string, bool>? _lent;

    /// <summary>The marks of this moment, which later changes do not reach. Nothing is copied until one comes.</summary>
    public MarkSet AsItIs() => new() { _marked = _marked, _lent = _lent = _marked, _ambiguous = _ambiguous };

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
    private bool _kept;
    public bool CanRestore => _kept;
    public bool CanRecall => _remembered.Count > 0;

    public bool Contains(string name) => _marked.ContainsKey(name);
    public bool HasAmbiguousNames => _ambiguous is not null;
    internal IReadOnlySet<string>? AmbiguousNames => _ambiguous;
    public bool Ambiguous(string name) => _ambiguous?.Contains(name) == true;
    public bool Contains(FileEntry entry) =>
        !Ambiguous(entry.Name) && _marked.TryGetValue(entry.Name, out var folder) && folder == entry.IsFolder;

    public void Add(FileEntry entry)
    {
        if (Ambiguous(entry.Name) || Contains(entry)) return;
        Own();
        _marked[entry.Name] = entry.IsFolder;
        Version++;
    }

    public void Toggle(FileEntry entry)
    {
        if (Ambiguous(entry.Name)) return;
        Own();
        if (Contains(entry)) _marked.Remove(entry.Name);
        else _marked[entry.Name] = entry.IsFolder;
        Version++;
    }

    /// <summary>
    /// The marked entries that are shown, or else the one under the cursor. With marks that are all hidden the result
    /// is empty: the cursor never stands in for them.
    /// </summary>
    public Choice Choose(IEnumerable<FileEntry> shown, FileEntry? cursor)
    {
        if (_marked.Count == 0) return new Choice(cursor is { } entry && !Ambiguous(entry.Name) ? [entry] : [], 0);
        FileEntry[] items = [.. shown.Where(Contains)];
        return new Choice(items, _marked.Count - items.Length);
    }

    /// <summary>For a menu or a drag that starts on a row: an unmarked row is meant alone.</summary>
    public Choice ChooseAt(IEnumerable<FileEntry> shown, FileEntry row) =>
        Ambiguous(row.Name) ? new Choice([], 0) : Contains(row) ? Choose(shown, row) : new Choice([row], 0);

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
        _ambiguous = null;
        _marked.Clear();
        _previous.Clear();
        _kept = false;
        _remembered.Clear();
        Version++;
    }

    /// <summary>
    /// After a folder has been read to its end: drops what is gone, or has turned from a file into a folder or back.
    /// Content that is only part of the folder drops nothing.
    /// </summary>
    public void Reconcile(Listing listing) => Reconcile(new RowIndex(listing));

    internal void Reconcile(RowIndex index)
    {
        _ambiguous = index.Ambiguous;
        var listing = index.Listing;
        if (!listing.Complete || listing.Problem is not null || _marked.Count + _previous.Count + _remembered.Count == 0) return;
        Own();
        foreach (var marks in (Dictionary<string, bool>[])[_marked, _previous, _remembered])
            foreach (var (name, folder) in marks)
                if (index[name] is not (var at and >= 0) || listing[at].IsFolder != folder) marks.Remove(name);
        Version++;
    }

    // A choice of many keeps what was there only when it changes something, so that one which finds nothing does not
    // take the place of what can be restored.
    private void Set(string name, bool folder, ref bool changed)
    {
        if (_marked.TryGetValue(name, out var was) && was == folder) return;
        Change(ref changed);
        _marked[name] = folder;
    }

    private void Unset(string name, ref bool changed)
    {
        if (!_marked.ContainsKey(name)) return;
        Change(ref changed);
        _marked.Remove(name);
    }

    // Before the first change of a choice of many.
    private void Change(ref bool changed)
    {
        if (changed) return;
        changed = true;
        Keep();
        Version++;
    }

    public void All(IEnumerable<FileEntry> shown)
    {
        Own();
        var changed = false;
        foreach (var entry in shown)
            if (!Ambiguous(entry.Name)) Set(entry.Name, entry.IsFolder, ref changed);
    }

    public void Match(IEnumerable<FileEntry> shown, Pattern pattern, bool mark)
    {
        Own();
        var changed = false;
        foreach (var entry in shown)
        {
            if (entry.IsFolder || Ambiguous(entry.Name) || !pattern.Matches(entry.Name)) continue;
            if (mark) Set(entry.Name, false, ref changed);
            else Unset(entry.Name, ref changed);
        }
    }

    public void Invert(IEnumerable<FileEntry> shown)
    {
        Own();
        var changed = false;
        foreach (var entry in shown)
        {
            if (entry.IsFolder || Ambiguous(entry.Name)) continue;
            if (Contains(entry)) Unset(entry.Name, ref changed);
            else Set(entry.Name, false, ref changed);
        }
    }

    public void SameEnding(IEnumerable<FileEntry> shown, FileEntry like)
    {
        Own();
        if (like.IsFolder) return;
        var changed = false;
        var ending = like.Extension.ToString();
        foreach (var entry in shown)
            if (!entry.IsFolder && !Ambiguous(entry.Name) && entry.Extension.Equals(ending, StringComparison.OrdinalIgnoreCase))
                Set(entry.Name, false, ref changed);
    }

    // Having nothing marked is a state to return to as well.
    private void Keep()
    {
        _previous = new(_marked, StringComparer.Ordinal);
        _kept = true;
    }

    /// <summary>The marks before the last change of many. Again brings back what was there before this.</summary>
    public void Restore()
    {
        Own();
        if (!_kept) return;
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
        if (_remembered.Count == 0 || _remembered.Count == _marked.Count
            && _remembered.All(mark => _marked.TryGetValue(mark.Key, out var folder) && folder == mark.Value)) return;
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
        return SafeNames.IsWellFormedUtf16(name);
    }
}

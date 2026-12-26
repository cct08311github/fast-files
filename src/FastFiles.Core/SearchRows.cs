namespace FastFiles.Core;

/// <summary>
/// The rows of the list of results. Rows that are shown for what is typed never move: what is found later goes behind
/// them, so that a click or Enter cannot hit another item than the one that was seen.
/// </summary>
public sealed class SearchRows<T>(Func<T, string> key, Func<T, bool> isFile) where T : class
{
    private readonly List<T> _rows = [];
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    public IReadOnlyList<T> Rows => _rows;
    /// <summary>What was typed when these rows were found.</summary>
    public string? Text { get; private set; }
    /// <summary>The chosen row, or -1.</summary>
    public int Selected { get; private set; } = -1;
    /// <summary>The user chose it, with the arrows or the mouse.</summary>
    public bool Picked { get; private set; }

    public void Pick(int row)
    {
        if (_rows.Count == 0) return;
        (Selected, Picked) = (Math.Clamp(row, 0, _rows.Count - 1), true);
    }

    /// <summary>A tap must start and end on the same row of this list, even if a later list has the same text.</summary>
    public bool TryPick(T? pressed, T? tapped)
    {
        if (pressed is null || !ReferenceEquals(pressed, tapped)) return false;
        var index = _rows.FindIndex(row => ReferenceEquals(row, tapped));
        if (index < 0) return false;
        Pick(index);
        return true;
    }

    /// <summary>
    /// Takes what was found. For another text the rows are replaced; for the same one, what is new is added behind, and
    /// those rows are returned. A file is chosen beforehand, so that Enter goes to it, when it can be seen among the
    /// first <paramref name="visible"/> rows: nothing that is out of sight is ever chosen by the program.
    /// </summary>
    public (bool Replaced, IReadOnlyList<T> Added) Offer(string text, IEnumerable<T> found, int visible)
    {
        var replaced = text != Text;
        if (replaced)
        {
            _rows.Clear();
            _keys.Clear();
            (Text, Selected, Picked) = (text, -1, false);
        }
        var before = _rows.Count;
        foreach (var row in found)
            if (_keys.Add(key(row))) _rows.Add(row);
        if (Selected < 0 && text.Length > 0)
        {
            var first = _rows.FindIndex(r => isFile(r));
            if (first >= 0 && first < visible) Selected = first;
        }
        return (replaced, _rows.GetRange(before, _rows.Count - before));
    }

    /// <summary>
    /// What Enter or a tap acts on, or null. While the list is closed no row is seen, so only a command whose whole
    /// name was typed counts, as <paramref name="named"/> says. In the open list it is the chosen row, if it was found
    /// for what is typed now; a command there runs only when it was picked or named.
    /// </summary>
    public T? Choose(bool open, string typed, Func<IEnumerable<T>> commands, Func<T, bool> named)
    {
        if (!open) return commands().FirstOrDefault(c => !isFile(c) && named(c));
        if (typed != Text) return null;
        if (Selected < 0) return _rows.Find(r => !isFile(r) && named(r));
        var row = _rows[Selected];
        return isFile(row) || Picked || named(row) ? row : null;
    }

    /// <summary>For every way the list is closed: what was chosen there must not be chosen again unseen.</summary>
    public void Clear()
    {
        _rows.Clear();
        _keys.Clear();
        (Text, Selected, Picked) = (null, -1, false);
    }
}

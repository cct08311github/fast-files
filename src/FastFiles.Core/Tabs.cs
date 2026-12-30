namespace FastFiles.Core;

/// <summary>Where a tab has been, so that it can go back and forward. Only in memory.</summary>
public sealed class History
{
    private const int Most = 100;
    private readonly List<string> _back = [], _forward = [];

    public History Copy()
    {
        var copy = new History();
        copy._back.AddRange(_back);
        copy._forward.AddRange(_forward);
        return copy;
    }

    /// <summary>The folders that Back would go to, the next one first.</summary>
    public IEnumerable<string> Earlier => Enumerable.Reverse(_back);

    public bool CanGoBack => _back.Count > 0;
    public bool CanGoForward => _forward.Count > 0;

    public void Visit(string from)
    {
        Push(_back, from);
        _forward.Clear();
    }

    public string? Back(string from) => Step(_back, _forward, from);

    public string? Forward(string from) => Step(_forward, _back, from);

    private static string? Step(List<string> take, List<string> keep, string from)
    {
        if (take.Count == 0) return null;
        var folder = take[^1];
        take.RemoveAt(take.Count - 1);
        Push(keep, from);
        return folder;
    }

    private static void Push(List<string> list, string folder)
    {
        list.Add(folder);
        if (list.Count > Most) list.RemoveAt(0);
    }
}

public sealed class PaneTab(string folder, SortOrder order, bool locked = false, History? history = null)
{
    public string Folder { get; set; } = folder;
    public SortOrder Order { get; set; } = order;
    public bool Locked { get; set; } = locked;
    /// <summary>The name the cursor was on, and how far the list was scrolled.</summary>
    public string? Current { get; set; }
    public bool? CurrentIsFolder { get; set; }
    public double Offset { get; set; }
    public History History { get; } = history ?? new();

    /// <summary>The last part of the folder, or the whole of a drive or share.</summary>
    public static string Title(string folder)
    {
        var trimmed = folder.TrimEnd('\\', '/');
        var at = trimmed.LastIndexOfAny(['\\', '/']);
        if (trimmed.Length == 0) return folder;
        return at < 0 || folder.StartsWith(@"\\", StringComparison.Ordinal) && trimmed.Count(c => c == '\\') <= 3 ? trimmed : trimmed[(at + 1)..];
    }
}

/// <summary>The tabs of one pane. There is always one.</summary>
public sealed class TabSet
{
    public const int Most = 50;
    private readonly List<PaneTab> _tabs;

    public TabSet(IEnumerable<PaneTab> tabs, int active = 0)
    {
        _tabs = [.. tabs.Take(Most)];
        if (_tabs.Count == 0) throw new ArgumentException("A pane needs a tab.", nameof(tabs));
        Active = Math.Clamp(active, 0, _tabs.Count - 1);
    }

    public IReadOnlyList<PaneTab> Tabs => _tabs;
    public int Active { get; private set; }
    public PaneTab Current => _tabs[Active];
    public bool CanLeave => !Current.Locked || _tabs.Count < Most;

    public void Select(int index) => Active = Math.Clamp(index, 0, _tabs.Count - 1);

    /// <summary>The place of the tab that many steps away, around the end.</summary>
    public int Around(int by) => ((Active + by) % _tabs.Count + _tabs.Count) % _tabs.Count;

    /// <summary>A copy of the current tab behind it, not locked, which becomes the current one. False when there are too many.</summary>
    public bool Duplicate()
    {
        if (_tabs.Count >= Most) return false;
        var copy = new PaneTab(Current.Folder, Current.Order, history: Current.History.Copy())
        {
            Current = Current.Current, CurrentIsFolder = Current.CurrentIsFolder, Offset = Current.Offset,
        };
        _tabs.Insert(++Active, copy);
        return true;
    }

    /// <summary>
    /// One step back or forward in the history of the current tab. A locked tab keeps its folder: a copy of it, with
    /// its history, takes the step. Null when there is nowhere to go.
    /// </summary>
    public string? Travel(bool back, string from)
    {
        if (!(back ? Current.History.CanGoBack : Current.History.CanGoForward)) return null;
        if (Current.Locked && !Duplicate()) return null;
        return back ? Current.History.Back(from) : Current.History.Forward(from);
    }

    /// <summary>
    /// Where a tab that is dragged belongs when the pointer is at x. It only moves when
    /// the pointer will be on it afterwards, so that tabs of different widths do not swap back and forth.
    /// </summary>
    public static int DragTarget(IReadOnlyList<double> widths, int dragged, double x)
    {
        if (dragged < 0 || dragged >= widths.Count) return dragged;
        var left = 0.0;
        for (var i = 0; i < widths.Count; i++)
        {
            var right = left + widths[i];
            if (x >= left && x < right)
                return i > dragged && x >= right - widths[dragged] || i < dragged && x < left + widths[dragged] ? i : dragged;
            left = right;
        }
        return dragged;
    }

    /// <summary>False for a locked tab and for the last one.</summary>
    public bool Close(int index)
    {
        if (_tabs.Count == 1 || index < 0 || index >= _tabs.Count || _tabs[index].Locked) return false;
        _tabs.RemoveAt(index);
        if (Active > index || Active == _tabs.Count) Active--;
        return true;
    }

    public void Move(int from, int to)
    {
        if (from < 0 || from >= _tabs.Count) return;
        to = Math.Clamp(to, 0, _tabs.Count - 1);
        var (tab, current) = (_tabs[from], Current);
        _tabs.RemoveAt(from);
        _tabs.Insert(to, tab);
        Active = _tabs.IndexOf(current);
    }
}

namespace FastFiles.Core;

/// <summary>A temporary lookup made off the window thread for one reading. Only a unique name identifies a row.</summary>
public sealed class RowIndex
{
    private readonly Dictionary<string, int> _at;
    public Listing Listing { get; }
    internal HashSet<string>? Ambiguous { get; }
    internal int this[string name] => _at.GetValueOrDefault(name, -1);

    public RowIndex(Listing listing)
    {
        Listing = listing;
        _at = new(listing.Count, StringComparer.Ordinal);
        for (var i = 0; i < listing.Count; i++)
        {
            var name = listing[i].Name;
            if (_at.TryAdd(name, i)) continue;
            _at[name] = -1;
            Ambiguous ??= new(StringComparer.Ordinal);
            Ambiguous.Add(name);
        }
    }
}

/// <summary>
/// What a list holds apart from how it looks: the rows, the cursor, the marks and the stacks. The control that draws
/// it keeps only where it is scrolled to.
/// </summary>
public sealed class ListRows
{
    private static readonly VersionGroups NoGroups = new([], []);
    private readonly CursorGuard _guard = new();
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    // The stacks closed by hand in this folder, see StackView.Key.
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);
    // The entries that pass the filter; _shown is these, or the rows once stacks are folded.
    private int[]? _filtered, _shown;
    private int[]? _matches;
    private bool _selectedOnly;
    private bool _hasParent;
    private StackView? _stacks;
    private (Listing? Of, VersionGroups Groups) _groups = (null, NoGroups);
    private (int Version, StackView? Stacks, HashSet<int> Numbers) _hiding = (-1, null, []);
    private (int Version, Listing? Listing, int[]? Shown, Totals Sums, int MarkedIndex) _totals;
    private (string Name, bool Folder)? _clicked;
    // For each file the first suggestion that it is part of, made once for the groups.
    private (VersionGroups? Of, Dictionary<int, IReadOnlyList<int>> By) _suggested = (null, []);

    /// <summary>Marked in what can be seen, and all that passes the filter.</summary>
    public readonly record struct Totals(int Files, int Folders, long Size, int AllFiles, int AllFolders, long AllSize);

    public MarkSet Marks { get; } = new();
    public Listing Listing { get; private set; } = Listing.Empty;
    /// <summary>The entries that are shown, without "..".</summary>
    public int Count => _shown?.Length ?? Listing.Count;
    public int Parents => _hasParent ? 1 : 0;
    public int Rows => Count + Parents;
    public int Current { get; private set; }
    /// <summary>Names in several columns, which have no stacks.</summary>
    public bool Brief { get; private set; }
    /// <summary>Grows when the user moves the cursor or the list, so that a late reading leaves both where they are.</summary>
    public int Moves { get; private set; }

    public ref readonly FileEntry this[int index] => ref Listing[_shown is null ? index : _shown[index]];

    public bool OnParent => _hasParent && Current == 0;

    public FileEntry? CurrentEntry => Current - Parents is var i && i >= 0 && i < Count ? this[i] : null;

    public IEnumerable<FileEntry> Shown
    {
        get
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }
    }

    /// <summary>The place in the listing of the entry in a row, or -1.</summary>
    private int IndexAt(int row) => row - Parents is var i && i >= 0 && i < Count ? _shown is null ? i : _shown[i] : -1;

    // Within one listing a position is unambiguous, even if a name occurred twice during enumeration.
    private int RowFor(int index)
    {
        if (index < 0) return -1;
        var at = _shown is null ? index : Array.IndexOf(_shown, index);
        return at < 0 ? -1 : at + Parents;
    }

    public int RowOf(string name)
    {
        if (Marks.Ambiguous(name)) return -1;
        for (var i = 0; i < Count; i++)
            if (this[i].Name == name) return i + Parents;
        return -1;
    }

    /// <summary>The row at a point of the control, or -1. In the brief view the columns run from the top.</summary>
    public static int RowAt(double x, double y, double width, double head, double rowHeight, double offset, bool brief,
        int visibleRows, double columnWidth, int rows)
    {
        if (y < head || x < 0 || x >= width) return -1;
        if (brief && y >= head + visibleRows * rowHeight) return -1;
        var row = brief ? (int)((x + offset) / columnWidth) * visibleRows + (int)((y - head) / rowHeight)
            : (int)Math.Floor((y - head + offset) / rowHeight);
        return row < 0 || row >= rows ? -1 : row;
    }

    // Showing a listing.

    /// <summary>
    /// Shows a listing. The line with the given name becomes the current one, or else the same name as before; when
    /// that one is gone, the cursor stays in the same row. A new filter starts at the first name it found. True when
    /// the cursor is to be brought into sight.
    /// </summary>
    public bool Show(Listing listing, int[]? shown, string? current, bool newFolder, bool hasParent, bool filtering, bool fromTop, bool cursorSeen,
        bool requireCurrent = false, bool selectedOnly = false, RowIndex? index = null, bool? expectedFolder = null)
    {
        var was = CurrentEntry;
        var keep = current ?? (newFolder || fromTop || requireCurrent ? null : was?.Name);
        var (row, marks) = (Current, Marks.Count);
        var reordered = listing.Order != Listing.Order;
        var other = !ReferenceEquals(listing, Listing);
        var before = Listing;
        // What was seen and marked must not be folded away by the change, or a command would take less than was chosen.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (!newFolder && Marks.Count > 0)
            for (var i = 0; i < Count; i++)
                if (Marks.Contains(this[i])) seen.Add(this[i].Name);
        // A caller may refill the same filter buffer. A position counted before Show is no longer evidence.
        if (shown is not null && ReferenceEquals(_matches, shown)) _totals = default;
        (Listing, _matches, _hasParent, _selectedOnly) = (listing, shown, hasParent, selectedOnly);
        if (newFolder)
        {
            Marks.Forget();
            _open.Clear();
            _closed.Clear();
            _groups = (null, NoGroups);
            _clicked = null;
        }
        if (newFolder || other)
        {
            if (index is null || !ReferenceEquals(index.Listing, listing)) index = new RowIndex(listing);
            Marks.Reconcile(index);
            if (ReferenceEquals(_groups.Of, before)) _groups = (listing, StackView.Carry(_groups.Groups, before, index));
        }
        _filtered = Matching();
        Fold();
        Unfold(seen);
        Current = CursorGuard.Row(row, Rows, Parents, newFolder || fromTop, filtering, _filtered is not null);
        var found = -1;
        if (keep is not null)
        {
            // The cursor never leaves a file because a stack would fold it away.
            Unfold(new HashSet<string>(StringComparer.Ordinal) { keep });
            found = index is not null && ReferenceEquals(index.Listing, listing) ? RowFor(index[keep]) : RowOf(keep);
            if (found >= 0 && current is not null && expectedFolder is { } folder && this[found - Parents].IsFolder != folder) found = -1;
            if (found >= 0) Current = found;
        }
        // A requested name may still be on its way. A neighbour cannot stand in for it, even after a refresh or a sort.
        if ((requireCurrent || current is not null) && found < 0 || row < 0 && !newFolder && !filtering && !fromTop && keep is null) Current = -1;
        // Only a new reading can take something away unasked; a folder or a filter of the user's choice is not that,
        // and a file that was folded into its stack is still there.
        if (newFolder || filtering || requireCurrent) _guard.Chosen();
        else
        {
            // A tab's requested name may still turn up in the next part of the reading.
            var missing = found < 0 && (current is not null ? listing.Complete : !fromTop && was is { } prior && !Folded(prior.Name));
            var replaced = found >= 0 && was is { } previous && previous.Name == keep && CurrentEntry?.IsFolder != previous.IsFolder;
            _guard.Reread(missing || replaced, marks, Marks.Count);
        }
        // A reading that ends must not pull the list back to a cursor that the user has scrolled away from.
        return newFolder || current is not null || filtering || reordered || cursorSeen;
    }

    private bool Folded(string name)
    {
        if (_stacks is null) return false;
        for (var i = 0; i < Listing.Count; i++)
            if (Listing[i].Name == name) return _stacks.StackOf(i) is not null;
        return false;
    }

    // "Only selected" is applied last: a new reading may have invalidated marks.
    private int[]? Matching() => !_selectedOnly ? _matches :
        [.. (_matches ?? Enumerable.Range(0, Listing.Count)).Where(i => Marks.Contains(Listing[i]))];

    /// <summary>After a deliberate change to the marks, keep the same file or its neighbour in the selected view.</summary>
    public bool UpdateSelection()
    {
        if (!_selectedOnly) return false;
        var index = IndexAt(Current);
        _shown = _filtered = Matching();
        Current = RowFor(index) is var found and >= 0 ? found : Math.Min(Current, Math.Max(0, Rows - 1));
        Moved();
        return true;
    }

    /// <summary>
    /// Stacks for a listing that is shown already; those for another listing are not taken. Gives where to scroll so
    /// that the row under the pointer stays at its place on the screen, or else the cursor where it is seen, or else
    /// the top row. That place can lie before the first row or after the last: moving the row would be worse.
    /// </summary>
    public double? Arrive(Listing of, VersionGroups groups, double offset = 0, double height = 1, int pointed = -1, bool cursorSeen = true)
    {
        if (!ReferenceEquals(of, Listing)) return null;
        var row = pointed >= 0 && pointed < Rows ? pointed : cursorSeen ? Current : (int)(offset / height);
        var index = IndexAt(row);
        var atCursor = row == Current;
        // The row that is pointed at stays in sight too: a right click must find the same file there.
        Refold(() =>
        {
            _groups = (of, groups);
            // A stack that changed is another one, which nobody has closed.
            _closed.IntersectWith(groups.Stacks.Select(s => StackView.KeyOf(of, s.Files.Select(f => f.Index))));
        }, pointed >= 0 && index >= 0 ? Listing[index].Name : null);
        var now = RowFor(index) is var found and >= 0 ? found : atCursor ? Current : row;
        return offset + (now - row) * height;
    }

    public void SetBrief(bool brief) => Refold(() => Brief = brief);

    /// <summary>
    /// Makes the rows anew under a list that is in use: the cursor stays on its file, and nothing that was marked in
    /// sight is folded away.
    /// </summary>
    private void Refold(Action change, string? also = null)
    {
        var (name, index, row) = (CurrentEntry?.Name, IndexAt(Current), Current);
        var keep = new HashSet<string>(StringComparer.Ordinal);
        if (name is not null) keep.Add(name);
        if (also is not null) keep.Add(also);
        if (Marks.Count > 0)
            for (var i = 0; i < Count; i++)
                if (Marks.Contains(this[i])) keep.Add(this[i].Name);
        change();
        Fold();
        Unfold(keep);
        Current = RowFor(index) is var found and >= 0 ? found : Math.Min(row, Math.Max(0, Rows - 1));
    }

    /// <summary>Makes the rows from what passes the filter: stacks only where nothing is filtered away.</summary>
    private void Fold()
    {
        _stacks = !Brief && _filtered is null && ReferenceEquals(_groups.Of, Listing) && _groups.Groups.Stacks.Count > 0
            ? StackView.Arrange(Listing, _groups.Groups, _open, _closed, Marks.AmbiguousNames) : null;
        _shown = _stacks?.Rows ?? _filtered;
    }

    /// <summary>Opens the stacks that would hide one of these names.</summary>
    private void Unfold(HashSet<string> names)
    {
        if (_stacks is null || names.Count == 0) return;
        var opened = false;
        for (var i = 0; i < Listing.Count; i++)
        {
            if (!names.Contains(Listing[i].Name) || _stacks.Of(i) is not null || _stacks.StackOf(i) is not { } stack) continue;
            KeepOpen(stack);
            opened = true;
        }
        if (opened) Fold();
    }

    // The cursor and the marks.

    /// <summary>The user has said where to be, by the keyboard, the mouse or typing a filter.</summary>
    public void Moved()
    {
        Moves++;
        _guard.Chosen();
    }

    /// <summary>The list was scrolled.</summary>
    public void Scrolled() => Moves++;

    /// <summary>Whether the next command only shows the cursor, and whether what it stood on is gone.</summary>
    public bool ShowFirst(bool seen, out bool lost) => _guard.ShowFirst(seen, out lost);

    public bool MoveTo(int row, bool mark = false)
    {
        if (Rows == 0) return false;
        row = Math.Clamp(row, 0, Rows - 1);
        if (mark)
        {
            // Without a cursor there is no range: only the row gone to.
            var from = Current < 0 ? row : Current;
            for (var i = Math.Max(Parents, Math.Min(row, from)); i <= Math.Max(row, from) && i < Rows; i++) Marks.Add(this[i - Parents]);
        }
        if (mark) _clicked = null;
        Moved();
        Current = row;
        return true;
    }

    public void ToggleCurrent()
    {
        if (CurrentEntry is not { } entry) return;
        _clicked = null;
        Marks.Toggle(entry);
        Moved();
    }

    /// <summary>
    /// Whether a click opens: only the second of two on the same name. What is under the pointer can be another file
    /// by then, when the folder was read again or the first click changed it.
    /// </summary>
    public bool OpensByClick(int row, int clicks, bool marking = false)
    {
        if (marking) { _clicked = null; return false; }
        (string Name, bool Folder)? target = _hasParent && row == 0 ? ("..", true)
            : IndexAt(row) is var index and >= 0 && !Marks.Ambiguous(Listing[index].Name)
                ? (Listing[index].Name, Listing[index].IsFolder) : null;
        if (clicks == 2) return target is not null && target == _clicked;
        _clicked = target;
        return false;
    }

    /// <summary>What a command is about: the marked entries that are shown, or else the current one. Never "..".</summary>
    public Choice Choose() => Marks.Choose(Shown, CurrentEntry);

    /// <summary>A passive view never acknowledges a missing cursor, or substitutes it for a hidden mark.</summary>
    public PreviewTarget Preview(bool cursorSeen, bool comparing = false)
    {
        PreviewTarget None(string reason) => new(Listing, null, reason);
        if (!Listing.Complete || Listing.Problem is not null || Listing.Folder is null) return None(PreviewFile.Changed);
        if (_guard.Lost) return None("原來的項目已經不在了，請重新選擇。");
        if (Marks.Count > 1) return None("已選取多個項目，請只選一個檔案。");
        FileEntry? chosen;
        if (Marks.Count == 1)
        {
            // The visible marks were already counted for the status line. Do not walk the list on every arrow key.
            var totals = Sum();
            if (totals.Files + totals.Folders != 1 || _totals.MarkedIndex < 0) return None("已選取的項目未顯示，請先展開或清除篩選。");
            chosen = this[_totals.MarkedIndex];
            if (!Marks.Contains(chosen.Value)) return None(PreviewFile.Changed);
        }
        else chosen = cursorSeen ? CurrentEntry : null;
        if (chosen is not { } file) return None("請選取一個檔案。");
        if (Marks.Ambiguous(file.Name)) return None(PreviewFile.Changed);
        return PreviewFile.Refusal(file, comparing) is { } reason ? None(reason) : new PreviewTarget(Listing, file, null);
    }

    /// <summary>The same for a menu or a drag at a row: an unmarked row is meant alone.</summary>
    public Choice ChooseAt(int row) => ChooseLater(row).Value;

    /// <summary>
    /// The choice at a row as things are now, worked out only when it is wanted: a press is mostly only a click, and
    /// listing thousands of marks for each would be waste.
    /// </summary>
    public Lazy<Choice> ChooseLater(int row)
    {
        var index = IndexAt(row);
        if (index < 0) return new Lazy<Choice>(new Choice([], 0));
        var (listing, shown, marks) = (Listing, _shown, Marks.AsItIs());
        return new Lazy<Choice>(() => marks.ChooseAt(
            shown is null ? Enumerable.Range(0, listing.Count).Select(i => listing[i]) : shown.Select(i => listing[i]), listing[index]));
    }

    // Stacks.

    /// <summary>What a row is in a stack, or null.</summary>
    public StackRow? StackAt(int row) => IndexAt(row) is var index and >= 0 ? _stacks?.Of(index) : null;

    public StackRow? CurrentStack => StackAt(Current);

    public bool HasStacks => _stacks is not null;

    private void KeepOpen(int stack)
    {
        _closed.Remove(_stacks!.Key(stack));
        foreach (var member in _stacks.Members(stack)) _open.Add(Listing[member].Name);
    }

    private int HeadRow(int stack)
    {
        for (var row = Parents; row < Rows; row++)
            if (StackAt(row) is { Head: true } head && head.Stack == stack) return row;
        return -1;
    }

    /// <summary>Opens or closes the stack under the cursor. False when there is nothing to do.</summary>
    public bool SetStack(bool open)
    {
        if (CurrentStack is not { } stack || stack.Open == open) return false;
        var index = IndexAt(Current);
        if (open) KeepOpen(stack.Stack);
        else
        {
            _closed.Add(_stacks!.Key(stack.Stack));
            foreach (var member in _stacks.Members(stack.Stack)) _open.Remove(Listing[member].Name);
        }
        Fold();
        Current = RowFor(index) is var same and >= 0 ? same : Math.Max(0, HeadRow(stack.Stack));
        // A choice of the user like a step up or down: a reading that ends must not undo it.
        Moved();
        return true;
    }

    /// <summary>Opens the stack under the cursor, so that every name can be seen, and marks all of them.</summary>
    public int MarkStack()
    {
        if (CurrentStack is not { } stack) return 0;
        SetStack(true);
        var members = _stacks!.Members(stack.Stack);
        foreach (var member in members) Marks.Add(Listing[member]);
        return members.Count;
    }

    /// <summary>Files that closed stacks do not show, and so no command reaches.</summary>
    public int FoldedAway
    {
        get
        {
            var count = 0;
            if (_stacks is null) return 0;
            for (var row = Parents; row < Rows; row++)
                if (StackAt(row) is { Head: true, Open: false } head) count += head.Files - 1;
            return count;
        }
    }

    /// <summary>Whether a stack folds a marked file away. Worked out once for all rows until something changes.</summary>
    public bool HidesMarks(int stack)
    {
        if (_stacks is null || Marks.Count == 0) return false;
        if (_hiding.Version != Marks.Version || !ReferenceEquals(_hiding.Stacks, _stacks))
        {
            var numbers = new HashSet<int>();
            for (var number = 0; number < _stacks.Count; number++)
                foreach (var i in _stacks.Members(number))
                    if (_stacks.Of(i) is null && Marks.Contains(Listing[i]))
                    {
                        numbers.Add(number);
                        break;
                    }
            _hiding = (Marks.Version, _stacks, numbers);
        }
        return _hiding.Numbers.Contains(stack);
    }

    /// <summary>What is uncertain about the stack under the cursor, in words.</summary>
    public string? Doubt => CurrentStack switch
    {
        null => null,
        { UnclearOrder: true, Unlike.Count: > 0 } => "版本先後不確定，名稱用字也不完全相同",
        { UnclearOrder: true } => "版本先後不確定，請看日期再決定",
        { Unlike.Count: > 0 } => "這一疊的名稱用字不完全相同",
        _ => null,
    };

    /// <summary>Another name that may belong to the file under the cursor, and how many there are.</summary>
    public (string Name, int Count)? Suggested
    {
        get
        {
            if (!ReferenceEquals(_groups.Of, Listing) || IndexAt(Current) is not (var index and >= 0)) return null;
            if (!ReferenceEquals(_suggested.Of, _groups.Groups)) _suggested = (_groups.Groups, Lookup(_groups.Groups));
            if (!_suggested.By.TryGetValue(index, out var group)) return null;
            var own = _stacks?.StackOf(index);
            var (first, count) = (-1, 0);
            foreach (var i in group)
                if (i != index && i >= 0 && i < Listing.Count && (own is null || _stacks!.StackOf(i) != own))
                    (first, count) = (count == 0 ? i : first, count + 1);
            return count > 0 ? (Listing[first].Name, count) : null;
        }
    }

    private static Dictionary<int, IReadOnlyList<int>> Lookup(VersionGroups groups)
    {
        var by = new Dictionary<int, IReadOnlyList<int>>();
        foreach (var group in groups.Suggestions)
            foreach (var i in group) by.TryAdd(i, group);
        return by;
    }

    // Sums.

    /// <summary>A filter or a view leaves part of the folder out.</summary>
    public bool ShowsFiltered => _filtered is not null && _filtered.Length != Listing.Count;

    /// <summary>Counted again only when something changed.</summary>
    public Totals Sum()
    {
        if (_totals.Version != Marks.Version + 1 || !ReferenceEquals(_totals.Listing, Listing) || !ReferenceEquals(_totals.Shown, _shown))
        {
            var (files, folders, size, allFiles, allFolders, allSize) = (0, 0, 0L, 0, 0, 0L);
            var markedIndex = -1;
            var all = _filtered?.Length ?? Listing.Count;
            for (var i = 0; i < all; i++)
            {
                ref readonly var entry = ref Listing[_filtered is null ? i : _filtered[i]];
                if (entry.IsFolder) allFolders++;
                else (allFiles, allSize) = (allFiles + 1, allSize + entry.Size);
            }
            for (var i = 0; Marks.Count > 0 && i < Count; i++)
            {
                ref readonly var entry = ref this[i];
                if (!Marks.Contains(entry)) continue;
                markedIndex = i;
                if (entry.IsFolder) folders++;
                else (files, size) = (files + 1, size + entry.Size);
            }
            _totals = (Marks.Version + 1, Listing, _shown, new Totals(files, folders, size, allFiles, allFolders, allSize), markedIndex);
        }
        return _totals.Sums;
    }
}

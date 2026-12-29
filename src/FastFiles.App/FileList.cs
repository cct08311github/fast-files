using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>What both lists share: the widths of the columns and the height of a row.</summary>
internal sealed class ListStyle
{
    /// <summary>Ending, size, date, attributes. The name takes the rest.</summary>
    public double[] Widths { get; } = [.. Session.DefaultWidths];
    public bool Comfortable { get; private set; }
    /// <summary>The column of attributes, which few people need.</summary>
    public bool Attributes { get; private set; }
    /// <summary>Pixels of the screen per unit.</summary>
    public double DeviceScale { get; private set; } = 1;
    public double RowHeight => DevicePixels.Snap(Comfortable ? Tokens.RoomyRow : Tokens.Row, DeviceScale);
    public event Action? Changed;
    public event Action? RowsChanged;

    public void SetRows(bool comfortable)
    {
        Comfortable = comfortable;
        RowsChanged?.Invoke();
        Changed?.Invoke();
    }

    public void SetAttributes(bool shown)
    {
        Attributes = shown;
        Changed?.Invoke();
    }

    public void SetDeviceScale(double scale)
    {
        if (scale <= 0 || scale == DeviceScale) return;
        DeviceScale = scale;
        RowsChanged?.Invoke();
    }

    public void ResetWidths()
    {
        for (var i = 0; i < Widths.Length; i++) Widths[i] = Session.DefaultWidths[i];
        Changed?.Invoke();
    }

    public void SetWidth(int column, double width)
    {
        Widths[column] = Math.Clamp(width, Tokens.LeastColumn, Tokens.MostColumn);
        Changed?.Invoke();
    }
}

/// <summary>
/// Draws the lines of a folder itself, and only those that can be seen, so that the number of files does not matter.
/// Rows count the line "[..]" that leads to the parent; entries (the indexer and Count) do not.
/// </summary>
internal sealed class FileList : Control
{
    public const double HeadHeight = Tokens.HeadRow;
    private static readonly string[] Titles = ["副檔名", "大小", "日期", "屬性"];
    private static readonly SortColumn[] Sorts = [SortColumn.Extension, SortColumn.Size, SortColumn.Modified];
    private static readonly FontFeatureCollection Figures = [FontFeature.Parse("tnum")];
    // Numbers of the colors of text.
    private const double Unbounded = double.MaxValue;
    // The brush of a text is a Role, as a number.
    private const int Ink = (int)Role.Ink, Quiet = (int)Role.Quiet;
    private static int Of(RowPart part, bool marked) => (int)RowColors.Of(part, marked);

    /// <summary>A text as it is drawn: what of it is heavy, and from where on it is in full ink though the rest is quiet.</summary>
    private readonly record struct Key(string Text, double Width, int Brush, bool Whole, int Heavy, int HeavyLength, int FullFrom, bool Figure);

    private readonly ScrollBar _bar;
    private readonly ListStyle _style;
    private readonly RecentCache<Key, TextLayout> _texts = new(1200);
    private readonly ListRows _rows = new();
    private double _offset;
    private Look _look = Look.For(null);
    private double _scale = 1;
    private Listing? _asked;
    private readonly Grouping _grouping = new();
    // Where the pointer is over the list, or null.
    private Point? _pointer;
    private readonly List<(int Row, Rect Area)> _counts = [];
    private int _hover = -1;
    private bool _overHead;
    private static Cursor? _sideways;
    private int _resizing = -1;
    private double _resizeFrom;

    public FileList(ScrollBar bar, ListStyle style)
    {
        (_bar, _style) = (bar, style);
        
        bar.Scroll += (_, _) =>
        {
            var before = _offset;
            Offset = bar.Value;
            if (_offset != before) _rows.Scrolled();
        };
        ClipToBounds = true;
        // A new width of a column moves nothing up or down, so the list stays where it is while one is dragged.
        style.Changed += () =>
        {
            _texts.Clear();
            Resize();
            InvalidateVisual();
        };
        style.RowsChanged += () =>
        {
            _texts.Clear();
            Resize();
            Reveal();
            InvalidateVisual();
            ViewportChanged?.Invoke();
        };
        Avalonia.Automation.AutomationProperties.SetName(this, "檔案清單");
        Avalonia.Automation.AutomationProperties.SetLiveSetting(this, Avalonia.Automation.AutomationLiveSetting.Polite);
    }

    /// <summary>Grows when the user moves the cursor or the list, so that a late reading leaves both where they are.</summary>
    public int Moves => _rows.Moves;

    public event Action<SortColumn>? HeadPressed;
    public event Action? Opened;
    public event Action? CurrentChanged;
    public event Action? ViewportChanged;

    public PreviewTarget Preview(bool comparing = false) =>
        _rows.Preview(ViewHeight > 0 && Bounds.Width > 0 && CursorSeen, comparing);

    public MarkSet Marks => _rows.Marks;
    public Listing Listing => _rows.Listing;
    /// <summary>The entries that are shown, without "..".</summary>
    public int Count => _rows.Count;
    private int Parents => _rows.Parents;
    public int Rows => _rows.Rows;
    public int Current => _rows.Current;
    public bool Active { get; set { field = value; InvalidateVisual(); } }
    public double RowHeight => _style.RowHeight;

    /// <summary>Names in several columns, filled from the top, without the other columns.</summary>
    public bool Brief
    {
        get => _rows.Brief;
        set
        {
            if (_rows.Brief == value) return;
            _offset = 0;
            _texts.Clear();
            _rows.SetBrief(value);
            Resize();
            Reveal();
            InvalidateVisual();
            Told();
        }
    }

    public ref readonly FileEntry this[int index] => ref _rows[index];

    public bool OnParent => _rows.OnParent;

    public FileEntry? CurrentEntry => _rows.CurrentEntry;

    public IEnumerable<FileEntry> Shown => _rows.Shown;

    public double Offset
    {
        get => _offset;
        set
        {
            var limited = Math.Clamp(value, 0, MaxOffset);
            // Whole columns in the brief view.
            if (Brief && ColumnWidth > 0) limited = Math.Round(limited / ColumnWidth) * ColumnWidth;
            if (limited == _offset)
            {
                // The scroll bar may stand between two columns.
                _bar.Value = limited;
                return;
            }
            _offset = limited;
            _bar.Value = limited;
            InvalidateVisual();
            ViewportChanged?.Invoke();
        }
    }

    private double ViewHeight => Math.Max(0, Bounds.Height - HeadHeight);
    /// <summary>Whole rows that fit.</summary>
    public int VisibleRows => Math.Max(1, (int)(ViewHeight / RowHeight));
    private int Columns => Brief ? Math.Max(1, (int)(Bounds.Width / Tokens.BriefColumn)) : 1;
    private double ColumnWidth => Bounds.Width / Columns;

    public double MaxOffset => Brief
        ? Math.Max(0, (Rows + VisibleRows - 1) / VisibleRows - Columns) * ColumnWidth
        : Math.Max(0, Rows * RowHeight - ViewHeight);

    /// <summary>Says which names are versions of one document. It runs off the window's thread.</summary>
    public Func<Listing, CancellationToken, VersionGroups> Find { get; set; } = Versions.Find;

    /// <summary>Ends when the names of the shown listing have been looked at.</summary>
    public Task Stacking => _grouping.Done;

    /// <summary>The names could not be grouped, so the list is the plain one.</summary>
    public bool StackingFailed => _grouping.Failed;

    /// <summary>Looks at the names of the listing, and gives up what was looked at for another.</summary>
    private void LookAtNames()
    {
        var listing = _asked = Listing;
        // A refresh may have carried old stacks forward. A failed grouping must give back every row.
        _grouping.Start(listing, Find, () => Listing, groups => Stacked(listing, groups),
            () => Stacked(listing, new VersionGroups([], [])));
    }

    /// <summary>The stacks come after the list is already in use: what is pointed at or seen stays at its place.</summary>
    private void Stacked(Listing listing, VersionGroups groups)
    {
        var pointed = _pointer is { } point ? RowAt(point) : -1;
        if (_rows.Arrive(listing, groups, _offset, RowHeight, pointed, CursorSeen) is not { } offset) return;
        Resize();
        if (!Brief) (_offset, _bar.Value) = (offset, offset);
        if (_pointer is { } still) _hover = RowAt(still);
        InvalidateVisual();
        Told();
    }

    /// <summary>Shows a listing, see <see cref="ListRows.Show"/>.</summary>
    public void Show(Listing listing, int[]? shown, string? current, bool newFolder, bool hasParent, bool filtering = false, bool fromTop = false,
        bool requireCurrent = false, bool selectedOnly = false, RowIndex? index = null, bool? expectedFolder = null)
    {
        if (newFolder) (_offset, _asked) = (0, null);
        var reveal = _rows.Show(listing, shown, current, newFolder, hasParent, filtering, fromTop, CursorSeen,
            requireCurrent, selectedOnly, index, expectedFolder);
        Resize();
        if (reveal) Reveal();
        InvalidateVisual();
        if (!ReferenceEquals(_asked, Listing)) LookAtNames();
        Told();
    }

    /// <summary>What the row under the cursor is in a stack, or null.</summary>
    public StackRow? CurrentStack => _rows.CurrentStack;

    /// <summary>Opens or closes the stack under the cursor. False when there is nothing to do.</summary>
    public bool SetStack(bool open)
    {
        if (!_rows.SetStack(open)) return false;
        Settle();
        return true;
    }

    /// <summary>Opens the stack under the cursor, so that every name can be seen, and marks all of them.</summary>
    public int MarkStack()
    {
        var count = _rows.MarkStack();
        if (count > 0) Settle();
        return count;
    }

    /// <summary>The rows or the cursor moved by the user's choice: into sight, drawn and said.</summary>
    private void Settle()
    {
        Resize();
        Reveal();
        InvalidateVisual();
        Told();
    }

    public int FoldedAway => _rows.FoldedAway;
    public bool ShowsFiltered => _rows.ShowsFiltered;
    public bool HasStacks => _rows.HasStacks;
    public string? Doubt => _rows.Doubt;
    public (string Name, int Count)? Suggested => _rows.Suggested;

    /// <summary>The user has said where to be, by the keyboard, the mouse or typing a filter.</summary>
    public void Moved() => _rows.Moved();

    /// <summary>
    /// Whether a command may act on the cursor now. When not, the cursor is brought into sight; lost says that what it
    /// or the marks stood on is gone.
    /// </summary>
    public bool MayAct(out bool lost)
    {
        if (!_rows.ShowFirst(CursorSeen, out lost)) return true;
        Reveal();
        return false;
    }

    public void MoveTo(int row, bool mark = false)
    {
        if (!_rows.MoveTo(row, mark)) return;
        Reveal();
        InvalidateVisual();
        Told();
    }

    private void Told()
    {
        Avalonia.Automation.AutomationProperties.SetName(this, OnParent ? "檔案清單，上一層"
            : CurrentEntry is { } entry ? $"檔案清單，{SafeNames.Shown(entry.Name)}{(!entry.IsFolder && SafeNames.IsDisguised(entry.Name) ? SafeNames.DisguisedNote : "")}{(entry.IsFolder ? "，資料夾" : "")}{(CurrentStack is { Head: true } s ? $"，版本疊 {s.Files} 個檔案，{(s.Open ? "已展開" : "收合")}{(Doubt is { } doubt ? "，" + doubt : "")}" : "")}{(Marks.Contains(entry) ? "，已選取" : "")}，第 {Current - Parents + 1} 項，共 {Count} 項"
            : Current < 0 ? "檔案清單，尚未選擇項目"
            : "檔案清單，沒有項目");
        CurrentChanged?.Invoke();
    }

    public void PageBy(int pages, bool mark) => MoveTo(Current + pages * Math.Max(1, VisibleRows * Columns - 1), mark);

    /// <summary>One column to the side, in the brief view.</summary>
    public void Sideways(int by, bool mark) => MoveTo(Current + by * VisibleRows, mark);

    public void ToggleCurrent()
    {
        _rows.ToggleCurrent();
        Changed();
    }

    /// <summary>After the marks were changed from outside.</summary>
    public void Changed()
    {
        if (_rows.UpdateSelection()) { Settle(); return; }
        InvalidateVisual();
        Told();
    }

    public ListRows.Totals Totals() => _rows.Sum();

    public Choice Choose() => _rows.Choose();

    public Choice ChooseAt(int row) => _rows.ChooseAt(row);

    public Lazy<Choice> ChooseLater(int row) => _rows.ChooseLater(row);

    public int RowAt(Point point) => ListRows.RowAt(point.X, point.Y, Bounds.Width, HeadHeight, RowHeight, _offset, Brief, VisibleRows, ColumnWidth, Rows);

    internal bool IsEntryRow(int row) => row >= Parents && row < Rows;

    private Point PlaceOf(int row) => Brief
        ? new Point(row / VisibleRows * ColumnWidth - _offset, HeadHeight + row % VisibleRows * RowHeight)
        : new Point(0, HeadHeight + row * RowHeight - _offset);

    /// <summary>Where the current line is, for a menu opened with the keyboard.</summary>
    public Point CurrentPoint => PlaceOf(Current) + new Point(Tokens.MarkColumn, RowHeight);

    /// <summary>Whether the whole current row can be seen.</summary>
    public bool CursorSeen
    {
        get
        {
            if (ViewHeight <= 0 || Rows == 0 || Current < 0) return true;
            var place = PlaceOf(Current);
            return Brief ? place.X >= -0.5 && place.X + ColumnWidth <= Bounds.Width + 0.5
                : place.Y >= HeadHeight - 0.5 && place.Y + RowHeight <= Bounds.Height + 0.5;
        }
    }

    public void Reveal()
    {
        if (ViewHeight <= 0 || Current < 0) return;
        if (Brief)
        {
            var left = Current / VisibleRows * ColumnWidth;
            if (left < _offset) Offset = left;
            else if (left + ColumnWidth > _offset + Bounds.Width + 0.5) Offset = left + ColumnWidth - Bounds.Width;
            return;
        }
        var top = Current * RowHeight;
        if (top < _offset) Offset = top;
        else if (top + RowHeight > _offset + ViewHeight) Offset = top + RowHeight - ViewHeight;
    }

    private void Resize()
    {
        _bar.Orientation = Brief ? Avalonia.Layout.Orientation.Horizontal : Avalonia.Layout.Orientation.Vertical;
        _bar.Maximum = MaxOffset;
        _bar.ViewportSize = Brief ? Bounds.Width : ViewHeight;
        _bar.SmallChange = Brief ? ColumnWidth : RowHeight;
        _bar.LargeChange = Brief ? Bounds.Width : ViewHeight;
        _bar.IsVisible = MaxOffset > 0;
        // Another width moves the columns: again whole ones.
        if (Brief && ColumnWidth > 0) _offset = Math.Round(_offset / ColumnWidth) * ColumnWidth;
        _offset = Math.Clamp(_offset, 0, MaxOffset);
        _bar.Value = _offset;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _texts.Clear();
        Resize();
        Reveal();
        ViewportChanged?.Invoke();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        var before = _offset;
        Offset -= Brief ? Math.Sign(e.Delta.Y + e.Delta.X) * ColumnWidth : e.Delta.Y * RowHeight * 3;
        if (_offset != before) _rows.Scrolled();
        e.Handled = true;
    }

    /// <summary>
    /// The left edges of the four columns after the name. A narrow pane gives up the attributes, then the date, then
    /// the size, so that names stay readable. A column that is not there has no width.
    /// </summary>
    private void Layout(Span<double> left, Span<double> width)
    {
        for (var i = 0; i < 4; i++) width[i] = i == 3 && !_style.Attributes ? 0 : Math.Round(_style.Widths[i]);
        var room = Bounds.Width - Tokens.MarkColumn;
        for (var drop = 3; drop >= 1 && room - width[0] - width[1] - width[2] - width[3] < Tokens.LeastName; drop--) width[drop] = 0;
        width[0] = Math.Min(width[0], Math.Max(0, room - Tokens.LeastName));
        if (width[0] < Tokens.LeastColumn) width[0] = 0;
        var x = Bounds.Width;
        for (var i = 3; i >= 0; i--) left[i] = x -= width[i];
    }

    private int SeparatorAt(Point point)
    {
        if (Brief || point.Y >= HeadHeight) return -1;
        Span<double> left = stackalloc double[4], width = stackalloc double[4];
        Layout(left, width);
        for (var i = 0; i < 4; i++) if (width[i] > 0 && Math.Abs(point.X - left[i]) <= Tokens.GripReach) return i;
        return -1;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetPosition(this);
        var button = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
        if (point.Y < HeadHeight)
        {
            if (!button) return;
            if (SeparatorAt(point) is var separator and >= 0)
            {
                (_resizing, _resizeFrom) = (separator, point.X + _style.Widths[separator]);
                e.Pointer.Capture(this);
                return;
            }
            if (Brief) { HeadPressed?.Invoke(SortColumn.Name); return; }
            Span<double> left = stackalloc double[4], width = stackalloc double[4];
            Layout(left, width);
            // Nothing is sorted by the attributes.
            if (width[3] > 0 && point.X >= left[3]) return;
            var column = SortColumn.Name;
            for (var i = 0; i < 3; i++) if (width[i] > 0 && point.X >= left[i] && point.X < left[i] + width[i]) column = Sorts[i];
            HeadPressed?.Invoke(column);
            return;
        }
        if (button && _counts.Find(c => c.Area.Contains(point)) is { Area.Width: > 0 } count && count.Row < Rows)
        {
            MoveTo(count.Row);
            SetStack(CurrentStack?.Open != true);
            return;
        }
        if (RowAt(point) is var row and >= 0)
        {
            var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            // Asked before the cursor moves and the list can change.
            var opens = button && _rows.OpensByClick(row, e.ClickCount, marking: control || shift);
            // A click only moves the cursor: marks made with care are not lost by a stray one.
            MoveTo(row, shift);
            if (button && control) ToggleCurrent();
            if (opens) Opened?.Invoke();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        _pointer = point;
        if (_resizing >= 0)
        {
            Widen(_resizing, _resizeFrom - point.X);
            return;
        }
        Over(RowAt(point), point.Y < HeadHeight);
        var wanted = SeparatorAt(point) >= 0;
        if (wanted != (Cursor is not null)) Cursor = wanted ? _sideways ??= new Cursor(StandardCursorType.SizeWestEast) : null;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointer = null;
        Over(-1, false);
    }

    /// <summary>The name under the pointer is written in full, and dividers show while it is on the heading.</summary>
    private void Over(int row, bool head)
    {
        if (row == _hover && head == _overHead) return;
        (_hover, _overHead) = (row, head);
        InvalidateVisual();
    }

    /// <summary>A column only grows as far as no other column would have to give way to the name.</summary>
    public void Widen(int column, double width)
    {
        Span<double> left = stackalloc double[4], widths = stackalloc double[4];
        Layout(left, widths);
        var others = 0.0;
        for (var i = 0; i < 4; i++) if (i != column) others += widths[i];
        var most = Bounds.Width - Tokens.MarkColumn - Tokens.LeastName - others - Tokens.Hairline;
        _style.SetWidth(column, Math.Min(width, most));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _resizing = -1;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _resizing = -1;
    }

    public void UseLook(Look look)
    {
        _look = look;
        _texts.Clear();
        InvalidateVisual();
    }

    /// <summary>How long the last picture took to put together, without the time until the screen shows it.</summary>
    public TimeSpan LastDrawing { get; private set; }

    public override void Render(DrawingContext context)
    {
        var start = Stopwatch.GetTimestamp();
        var width = Bounds.Width;
        context.FillRectangle(_look.Sheet, new Rect(Bounds.Size));
        Span<double> left = stackalloc double[4], widths = stackalloc double[4];
        Layout(left, widths);
        var scale = _scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        _counts.Clear();

        using (context.PushClip(new Rect(0, HeadHeight, width, ViewHeight)))
        {
            var height = RowHeight;
            int first, last;
            if (Brief)
            {
                first = (int)Math.Round(_offset / Math.Max(1, ColumnWidth)) * VisibleRows;
                last = Math.Min(Rows, first + VisibleRows * Columns);
            }
            else
            {
                // The offset is before the first row for a moment when stacks arrived under the pointer.
                first = Math.Max(0, (int)(_offset / height));
                last = Math.Min(Rows, (int)Math.Ceiling((_offset + ViewHeight) / height));
            }
            var now = DateTime.Now;
            var above = "";
            for (var row = first; row < last; row++) above = DrawRow(context, row, left, widths, now, above);
        }
        DrawHead(context, left, widths, scale);
        // Only here: what this picture draws must not be disposed while it is put together.
        _texts.Trim();
        LastDrawing = Stopwatch.GetElapsedTime(start);
    }

    /// <summary>One line. Returns the day it shows, which the next line writes quietly when it is the same.</summary>
    private string DrawRow(DrawingContext context, int row, ReadOnlySpan<double> left, ReadOnlySpan<double> widths, DateTime now, string above)
    {
        var height = RowHeight;
        var place = PlaceOf(row);
        // Whole pixels of the screen keep the text sharp while scrolling.
        var top = DevicePixels.Snap(place.Y, _scale);
        var (x, wide) = (DevicePixels.Snap(place.X, _scale), DevicePixels.Snap(Brief ? ColumnWidth : Bounds.Width, _scale));
        var parent = row < Parents;
        var entry = parent ? default : this[row - Parents];
        var stack = _rows.StackAt(row);
        var marked = !parent && Marks.Contains(entry);
        var area = new Rect(x, top, wide, height);
        var line = DevicePixels.Line(_scale);
        if (marked)
        {
            context.FillRectangle(_look.SelectedRow, area);
            // Selected is also a mark at the edge: nothing depends on seeing colour.
            context.FillRectangle(_look.Selected, new Rect(x, top, DevicePixels.Snap(Tokens.EdgeMark, _scale), height));
        }
        if (row == Current)
        {
            if (!marked) context.FillRectangle(_look.Ground, area);
            if (Active) context.DrawRectangle(new Pen(_look.Of(RowColors.Of(RowPart.CursorFrame, marked)), line), area.Deflate(line / 2));
        }
        // Full ink wherever somebody may act: under the pointer, on the cursor and on what is selected.
        var full = marked || row == Current || row == _hover;
        var ink = Of(!parent && SafeNames.IsDisguised(entry.Name) ? RowPart.Disguised : RowPart.Text, marked);
        // What is quiet elsewhere must still be read on a marked row.
        var soft = Of(RowPart.Soft, marked);
        var plain = Of(RowPart.Text, marked);
        var indent = stack is { Head: false } ? Tokens.Indent : 0;
        var markAt = new Point(DevicePixels.Snap(x + Tokens.Narrow + Tokens.Tight + indent, _scale), DevicePixels.Centre(top, height, Tokens.Mark, _scale));
        KindMarks.Draw(context, _look, marked, entry, parent, stack is { Head: true, Open: false }, markAt, line);
        var nameAt = x + Tokens.MarkColumn + indent;
        if (parent)
        {
            Place(context, Text("..", Tokens.LeastName, Ink), nameAt, top);
            return above;
        }
        var name = entry.Name;
        var whole = Look.FaceOf(name) != Look.Face;
        var (heavy, heavyLength) = stack is null ? (0, 0) : (stack.PartStart, stack.PartLength);
        var quiet = stack is not null && !full && ink == Ink;
        if (Brief)
        {
            DrawName(context, new Key(name, wide - Tokens.MarkColumn - Tokens.Gap, ink, whole, 0, 0, -1, false), nameAt, top);
            return above;
        }
        var extension = entry.Extension;
        // The ending has its own column only when it fits there whole; otherwise the name keeps it, where it cannot be cut off.
        var fullFrom = entry.IsFolder ? -1 : name.Length - extension.Length;
        if (widths[0] > 0 && !entry.IsFolder && SafeNames.CanSeparateEnding(name))
        {
            var ending = Text(name[^(extension.Length - 1)..], widths[0] - Tokens.Narrow, ink);
            if (!ending.TextLines[0].HasCollapsed)
            {
                Place(context, ending, left[0] + Tokens.Tight, top);
                name = name[..^extension.Length];
                fullFrom = -1;
            }
        }
        // A folder has no ending, so its name may use that column.
        var room = Math.Max(Tokens.Page, left[entry.IsFolder ? 1 : 0] - nameAt - Tokens.Gap);
        if (stack is not null)
        {
            // Small marks for what is uncertain, said in words in the line below; then the number of files.
            var doubt = (stack is { Head: true, UnclearOrder: true } ? "?" : "") + (stack.Unlike.Count > 0 ? "≈" : "");
            var count = stack.Head ? $"⟨{stack.Files}⟩" : "";
            if (doubt.Length + count.Length > 0)
            {
                room = Math.Max(Tokens.Page, room - Tokens.CountColumn);
                var hides = stack is { Head: true, Open: false } && _rows.HidesMarks(stack.Stack);
                // In high contrast Highlight is a background: Windows only says that its own text reads on it.
                var boxed = hides && !marked && Look.HighContrast;
                var number = Text(count, Tokens.CountColumn, boxed ? (int)Role.Selected : hides ? Of(RowPart.HiddenCount, marked) : full ? ink : Quiet);
                var at = nameAt + room + Tokens.CountColumn - number.Width;
                if (boxed) context.FillRectangle(_look.Of(Role.SelectedRow), new Rect(at - Tokens.Tight, top, number.Width + 2 * Tokens.Tight, height));
                Place(context, number, at, top);
                if (stack.Head) _counts.Add((row, new Rect(at - Tokens.Narrow, top, number.Width + Tokens.Gap, height)));
                if (doubt.Length > 0)
                {
                    var mark = Text(doubt, Tokens.CountColumn, soft);
                    Place(context, mark, at - mark.Width - Tokens.Tight, top);
                }
            }
        }
        heavy = Math.Min(heavy, name.Length);
        heavyLength = Math.Min(heavyLength, name.Length - heavy);
        // A style change in the middle of a text element can split the glyph into unrelated pieces.
        if (heavyLength > 0 && (SafeNames.TextBoundary(name, heavy) != heavy
            || SafeNames.TextBoundary(name, heavy + heavyLength) != heavy + heavyLength)) heavyLength = 0;
        if (quiet && fullFrom > 0) fullFrom = SafeNames.TextBoundary(name, fullFrom);
        DrawName(context, new Key(name, room, quiet ? Quiet : ink, whole, heavy, heavyLength,
            quiet ? fullFrom : -1, false), nameAt, top);
        if (widths[1] > 0) DrawRight(context, entry.IsFolder ? "<DIR>" : ShowSize(entry.Size), widths[1], entry.IsFolder ? Of(RowPart.Folder, marked) : plain, left[1] + widths[1] - Tokens.Narrow, top);
        var day = "";
        if (widths[2] > 0 && entry.Modified > 0)
        {
            (day, var time) = Words.Date(new DateTime(entry.Modified, DateTimeKind.Utc).ToLocalTime(), now);
            var right = left[2] + widths[2] - Tokens.Narrow;
            var clock = Text(time, widths[2], plain, figure: true);
            Place(context, clock, right - clock.Width, top);
            // A day that repeats the row above is quiet: the times show clearly, the day once.
            var repeats = day == above && !full;
            DrawRight(context, day, widths[2] - clock.Width, repeats ? Quiet : plain, right - clock.Width - Tokens.Narrow, top);
        }
        // Nothing to say is nothing drawn: a column of dashes would only be noise.
        if (widths[3] > 0 && ShowAttributes(entry.Attributes) is var flags && flags != "----")
            Place(context, Text(flags, widths[3], soft), left[3] + Tokens.Narrow, top);
        return day;
    }

    /// <summary>The head comes last, over a line that is cut off by it.</summary>
    private void DrawHead(DrawingContext context, ReadOnlySpan<double> left, ReadOnlySpan<double> widths, double scale)
    {
        context.FillRectangle(_look.Sheet, new Rect(0, 0, Bounds.Width, HeadHeight));
        var line = DevicePixels.Line(scale);
        context.FillRectangle(_look.Ground, new Rect(0, HeadHeight - line, Bounds.Width, line));
        var order = Listing.Order;
        var arrow = order.Descending ? " ↓" : " ↑";
        string Title(string text, SortColumn column) => order.Column != column ? text : text + arrow;
        PlaceIn(context, Text(Title("名稱", SortColumn.Name), Tokens.TabMost, Quiet), Tokens.MarkColumn, 0);
        if (Brief) return;
        for (var i = 0; i < 4; i++)
        {
            if (widths[i] <= 0) continue;
            if (_overHead) context.FillRectangle(_look.Quiet, new Rect(DevicePixels.Snap(left[i], scale), Tokens.Narrow, line, HeadHeight - Tokens.Gap));
            var text = Text(i < 3 ? Title(Titles[i], Sorts[i]) : Titles[i], Math.Max(Tokens.Wide, widths[i] - Tokens.Narrow), Quiet);
            // Numbers stand on the right, and so do their titles.
            PlaceIn(context, text, i is 1 or 2 ? left[i] + widths[i] - Tokens.Narrow - text.Width : left[i] + Tokens.Tight, 0);
        }
    }

    private void PlaceIn(DrawingContext context, TextLayout text, double x, double top) =>
        text.Draw(context, new Point(DevicePixels.Snap(x, _scale), DevicePixels.Centre(top, HeadHeight, text.Height, _scale)));

    /// <summary>
    /// A name that is too long is cut before its last letters, so that "report.pdf          .exe" shows the ".exe" and
    /// numbers at the end still tell files apart. A very narrow pane can cut the ending too.
    /// </summary>
    private void DrawName(DrawingContext context, in Key key, double x, double top)
    {
        var (name, width) = (key.Text, key.Width);
        if (key.HeavyLength > 0 && DrawInPieces(context, key, x, top)) return;
        var whole = Text(key);
        if (!whole.TextLines[0].HasCollapsed || !SafeNames.KeepsEnding(SafeNames.EndingOf(name)) && name.Length < 8)
        {
            Place(context, whole, x, top);
            return;
        }
        const int kept = 4;
        var ending = SafeNames.EndingOf(name);
        var stem = name.Length - (SafeNames.KeepsEnding(ending) ? ending.Length : 0);
        var cut = SafeNames.TextBoundary(name, Math.Max(0, stem - kept));
        var end = Text(Part(key, cut, name.Length, width));
        // If the last element itself is too wide, keep the actual ending in view first.
        if (stem < name.Length && (end.TextLines[0].HasCollapsed || end.Width + Tokens.Page > width))
        {
            cut = SafeNames.TextBoundary(name, stem);
            end = Text(Part(key, cut, name.Length, width));
        }
        if (cut == 0) { Place(context, whole, x, top); return; }
        var start = Text(Part(key, 0, cut, Math.Max(Tokens.Page, width - end.Width)));
        Place(context, start, x, top);
        Place(context, end, x + start.Width, top);
    }

    /// <summary>
    /// The heavy part of a name is laid out by itself: within one layout a Chinese part takes over the fallback font,
    /// and so the weight, of the Chinese text before it, and what differs would not stand out. False when the name does
    /// not fit, or is shown with other characters than it has.
    /// </summary>
    private bool DrawInPieces(DrawingContext context, in Key key, double x, double top)
    {
        if (SafeNames.Shown(key.Text) != key.Text) return false;
        var (heavy, end) = (key.Heavy, key.Heavy + key.HeavyLength);
        var before = heavy > 0 ? Text(Part(key, 0, heavy, Unbounded)) : null;
        var differs = Text(Part(key, heavy, end, Unbounded));
        var after = end < key.Text.Length ? Text(Part(key, end, key.Text.Length, Unbounded)) : null;
        var (first, second) = (before?.WidthIncludingTrailingWhitespace ?? 0, differs.WidthIncludingTrailingWhitespace);
        if (first + second + (after?.Width ?? 0) > key.Width) return false;
        // On the baseline of the name as one layout, so that the pieces and the rows without them stay level.
        var whole = Text(key with { HeavyLength = 0 });
        var baseline = DevicePixels.Centre(top, RowHeight, whole.Height, _scale) + whole.TextLines[0].Baseline;
        void Put(TextLayout piece, double at) =>
            piece.Draw(context, new Point(DevicePixels.Snap(at, _scale), DevicePixels.Snap(baseline - piece.TextLines[0].Baseline, _scale)));
        if (before is not null) Put(before, x);
        Put(differs, x + first);
        if (after is not null) Put(after, x + first + second);
        return true;
    }

    /// <summary>A piece of a name, with its heavy and full parts where they fall in it.</summary>
    private static Key Part(in Key key, int from, int to, double width)
    {
        var heavy = Math.Clamp(key.Heavy, from, to);
        var heavyEnd = Math.Clamp(key.Heavy + key.HeavyLength, from, to);
        return key with
        {
            Text = key.Text[from..to], Width = width, Heavy = heavy - from, HeavyLength = heavyEnd - heavy,
            FullFrom = key.FullFrom < 0 ? -1 : Math.Clamp(key.FullFrom - from, 0, to - from),
        };
    }

    private void DrawRight(DrawingContext context, string text, double width, int brush, double right, double top)
    {
        var layout = Text(text, width - Tokens.Narrow, brush, figure: true);
        Place(context, layout, right - layout.Width, top);
    }

    private void Place(DrawingContext context, TextLayout text, double x, double top) =>
        text.Draw(context, new Point(DevicePixels.Snap(x, _scale), DevicePixels.Centre(top, RowHeight, text.Height, _scale)));

    private TextLayout Text(string text, double width, int brush, bool figure = false) =>
        Text(new Key(text, width, brush, false, 0, 0, -1, figure));

    private TextLayout Text(in Key key)
    {
        if (_texts.TryGet(key, out var made)) return made;
        IBrush Color(int brush) => _look.Of((Role)brush);
        // Decided for the whole name, also when a piece of it is laid out.
        var face = key.Whole ? Look.WholeName : Look.Face;
        var brush = key.Brush;
        // Names are sized one step above figures and titles.
        var size = key.Figure ? Tokens.Small : Tokens.Text;
        List<ValueSpan<TextRunProperties>>? spans = null;
        void Span(int from, int length, FontWeight weight)
        {
            if (length > 0)
                (spans ??= []).Add(new ValueSpan<TextRunProperties>(from, length,
                    new GenericTextRunProperties(new Typeface(face.FontFamily, FontStyle.Normal, weight), size,
                        foregroundBrush: Color(brush == Quiet ? Ink : brush))));
        }
        var fullFrom = key.FullFrom < 0 ? key.Text.Length : Math.Max(key.FullFrom, key.Heavy + key.HeavyLength);
        Span(key.Heavy, key.HeavyLength, FontWeight.SemiBold);
        // The real ending is never quiet.
        Span(fullFrom, key.Text.Length - fullFrom, FontWeight.Normal);
        var layout = new TextLayout(SafeNames.Shown(key.Text), face, size, Color(key.Brush), textTrimming: TextTrimming.CharacterEllipsis,
            maxWidth: Math.Max(1, key.Width), maxLines: 1, fontFeatures: key.Figure ? Figures : null, textStyleOverrides: spans);
        _texts.Add(key, layout);
        return layout;
    }

    public static string ShowSize(long bytes)
    {
        if (bytes < 1000) return $"{bytes} B";
        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        var value = bytes / 1024.0;
        var unit = 0;
        while (value >= 999.5 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value.ToString(value < 9.95 ? "0.0" : "0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    public static string ShowTime(long ticks) =>
        ticks <= 0 ? "" : new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);

    private static readonly string[] AttributeTexts = [.. Enumerable.Range(0, 16).Select(i => string.Concat(
        (i & 1) != 0 ? 'r' : '-', (i & 2) != 0 ? 'a' : '-', (i & 4) != 0 ? 'h' : '-', (i & 8) != 0 ? 's' : '-'))];

    /// <summary>Read only, archive, hidden, system.</summary>
    public static string ShowAttributes(FileAttributes a) => AttributeTexts[
        ((a & FileAttributes.ReadOnly) != 0 ? 1 : 0) | ((a & FileAttributes.Archive) != 0 ? 2 : 0)
        | ((a & FileAttributes.Hidden) != 0 ? 4 : 0) | ((a & FileAttributes.System) != 0 ? 8 : 0)];
}

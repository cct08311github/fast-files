using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// Draws the lines of a folder itself, and only those that can be seen, so that the number of files does not matter.
/// </summary>
internal sealed class FileList : Control
{
    public const double RowHeight = 30, HeadHeight = 28;
    private const double SizeWidth = 92, TimeWidth = 140, Margins = 14, IconWidth = 28, FontSize = 14;
    private static readonly Typeface Face = new(Look.Font);

    private readonly ScrollBar _bar;
    private readonly HashSet<string> _marked = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Text, double Width, int Brush), TextLayout> _texts = [];
    private Listing _listing = Listing.Empty;
    private int[]? _shown;
    private double _offset;
    private Look _look = Look.For(null);
    private Geometry? _folderShape, _fileShape;

    public FileList(ScrollBar bar)
    {
        _bar = bar;
        bar.Scroll += (_, _) => Offset = bar.Value;
        ClipToBounds = true;
    }

    public event Action<SortColumn>? HeadPressed;
    public event Action? Opened;
    public event Action? CurrentChanged;

    public Listing Listing => _listing;
    public int Count => _shown?.Length ?? _listing.Count;
    public int Current { get; private set; }
    public bool Active { get; set { field = value; InvalidateVisual(); } }
    public int MarkedCount => _marked.Count;

    public ref readonly FileEntry this[int row] => ref _listing[_shown is null ? row : _shown[row]];

    public FileEntry? CurrentEntry => Current < Count ? this[Current] : null;

    public double Offset
    {
        get => _offset;
        set
        {
            var limited = Math.Clamp(value, 0, MaxOffset);
            if (limited == _offset) return;
            _offset = limited;
            _bar.Value = limited;
            InvalidateVisual();
        }
    }

    public double MaxOffset => Math.Max(0, Count * RowHeight - ViewHeight);

    private double ViewHeight => Math.Max(0, Bounds.Height - HeadHeight);
    private int RowsPerPage => Math.Max(1, (int)(ViewHeight / RowHeight) - 1);

    /// <summary>Shows a listing. The line with the given name becomes the current one, or else the same name as before.</summary>
    public void Show(Listing listing, int[]? shown, string? current, bool newFolder)
    {
        var keep = current ?? (newFolder ? null : CurrentEntry?.Name);
        (_listing, _shown) = (listing, shown);
        if (newFolder)
        {
            _marked.Clear();
            _offset = 0;
        }
        Current = 0;
        if (keep is not null)
            for (var i = 0; i < Count; i++)
                if (this[i].Name == keep) { Current = i; break; }
        Resize();
        if (newFolder || current is not null) Reveal();
        InvalidateVisual();
        CurrentChanged?.Invoke();
    }

    public void MoveTo(int row, bool mark = false)
    {
        if (Count == 0) return;
        row = Math.Clamp(row, 0, Count - 1);
        if (mark)
            for (var i = Math.Min(row, Current); i <= Math.Max(row, Current); i++) _marked.Add(this[i].Name);
        Current = row;
        Reveal();
        InvalidateVisual();
        CurrentChanged?.Invoke();
    }

    public void ToggleMark(int row)
    {
        if (row >= Count) return;
        var name = this[row].Name;
        if (!_marked.Remove(name)) _marked.Add(name);
        InvalidateVisual();
        CurrentChanged?.Invoke();
    }

    public void MarkAll()
    {
        for (var i = 0; i < Count; i++) _marked.Add(this[i].Name);
        InvalidateVisual();
        CurrentChanged?.Invoke();
    }

    public void ClearMarks()
    {
        _marked.Clear();
        InvalidateVisual();
        CurrentChanged?.Invoke();
    }

    public (int Files, long Size) MarkedTotal()
    {
        if (_marked.Count == 0) return default;
        long size = 0;
        foreach (ref readonly var entry in _listing.Entries) if (_marked.Contains(entry.Name)) size += entry.Size;
        return (_marked.Count, size);
    }

    /// <summary>The marked names, or else the current one.</summary>
    public string[] Chosen() => _marked.Count > 0
        ? [.. _listing.Entries.ToArray().Where(e => _marked.Contains(e.Name)).Select(e => e.Name)]
        : CurrentEntry is { } entry ? [entry.Name] : [];

    public bool IsMarked(int row) => row < Count && _marked.Contains(this[row].Name);

    public int RowAt(Point point)
    {
        var row = (int)Math.Floor((point.Y - HeadHeight + _offset) / RowHeight);
        return point.Y < HeadHeight || row < 0 || row >= Count ? -1 : row;
    }

    /// <summary>Where the current line is, for a menu opened with the keyboard.</summary>
    public Point CurrentPoint => new(Margins + IconWidth, HeadHeight + (Current + 1) * RowHeight - _offset);

    public void PageBy(int pages, bool mark) => MoveTo(Current + pages * RowsPerPage, mark);

    private void Reveal()
    {
        if (ViewHeight <= 0) return;
        var top = Current * RowHeight;
        if (top < _offset) Offset = top;
        else if (top + RowHeight > _offset + ViewHeight) Offset = top + RowHeight - ViewHeight;
    }

    private void Resize()
    {
        _bar.Maximum = MaxOffset;
        _bar.ViewportSize = ViewHeight;
        _bar.SmallChange = RowHeight;
        _bar.LargeChange = ViewHeight;
        _bar.IsVisible = MaxOffset > 0;
        _offset = Math.Clamp(_offset, 0, MaxOffset);
        _bar.Value = _offset;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ForgetTexts();
        Resize();
        Reveal();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        Offset -= e.Delta.Y * RowHeight * 3;
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetPosition(this);
        if (point.Y < HeadHeight)
        {
            HeadPressed?.Invoke(point.X > Bounds.Width - TimeWidth - Margins ? SortColumn.Modified
                : point.X > Bounds.Width - TimeWidth - SizeWidth - Margins ? SortColumn.Size : SortColumn.Name);
            return;
        }
        if (RowAt(point) is var row and >= 0)
        {
            var left = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
            var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            if (left && !control && e.KeyModifiers == KeyModifiers.None && !IsMarked(row)) _marked.Clear();
            MoveTo(row, e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            if (left && control) ToggleMark(row);
            if (left && e.ClickCount == 2) Opened?.Invoke();
        }
    }

    public void UseLook(Look look)
    {
        _look = look;
        ForgetTexts();
        InvalidateVisual();
    }

    /// <summary>How long the last picture took to put together, without the time until the screen shows it.</summary>
    public TimeSpan LastDrawing { get; private set; }

    public override void Render(DrawingContext context)
    {
        var start = Stopwatch.GetTimestamp();
        var width = Bounds.Width;
        context.FillRectangle(_look.Pane, new Rect(Bounds.Size));
        var nameWidth = Math.Max(40, width - Margins * 2 - IconWidth - SizeWidth - TimeWidth);
        var sizeRight = width - Margins - TimeWidth;
        var timeRight = width - Margins;

        using (context.PushClip(new Rect(0, HeadHeight, width, Math.Max(0, ViewHeight))))
        {
            var first = (int)(_offset / RowHeight);
            var last = Math.Min(Count, (int)Math.Ceiling((_offset + ViewHeight) / RowHeight));
            for (var row = first; row < last; row++)
            {
                ref readonly var entry = ref this[row];
                // Whole pixels keep the text sharp while scrolling.
                var top = Math.Round(HeadHeight + row * RowHeight - _offset);
                if (_marked.Contains(entry.Name)) context.FillRectangle(_look.Selected, new Rect(0, top, width, RowHeight));
                if (row == Current && Active) context.DrawRectangle(new Pen(_look.Accent, 1.5), new Rect(1, top + 1, width - 2, RowHeight - 2), 3);
                DrawIcon(context, entry, Margins, top + (RowHeight - 18) / 2);
                DrawName(context, entry.Name, nameWidth, Margins + IconWidth, top);
                if (!entry.IsFolder) Draw(context, ShowSize(entry.Size), SizeWidth, 1, sizeRight, top, true);
                Draw(context, ShowTime(entry.Modified), TimeWidth, 1, timeRight, top, true);
            }
        }
        // The head comes last, over a line that is cut off by it.
        context.FillRectangle(_look.Line, new Rect(0, HeadHeight - 1, width, 1));
        var order = _listing.Order;
        string Title(string text, SortColumn column) => order.Column != column ? text : text + (order.Descending ? " ↓" : " ↑");
        const double lift = (HeadHeight - RowHeight) / 2;
        Draw(context, Title("名稱", SortColumn.Name), nameWidth, 1, Margins, lift, false);
        Draw(context, Title("大小", SortColumn.Size), SizeWidth, 1, sizeRight, lift, true);
        Draw(context, Title("修改時間", SortColumn.Modified), TimeWidth, 1, timeRight, lift, true);
        if (_texts.Count > 4000) ForgetTexts();
        LastDrawing = Stopwatch.GetElapsedTime(start);
    }

    /// <summary>
    /// A name that is too long is cut before its last letters, never in its ending: "report.pdf          .exe" must show
    /// the ".exe", and numbers at the end tell files apart.
    /// </summary>
    private void DrawName(DrawingContext context, string name, double width, double x, double top)
    {
        var ending = SafeNames.EndingOf(name);
        var whole = Text(name, width, 0);
        if (ending.Length is 0 or > 16 || !whole.TextLines.Any(line => line.HasCollapsed))
        {
            Place(context, whole, x, top);
            return;
        }
        const int kept = 4;
        var cut = Math.Max(0, name.Length - ending.Length - kept);
        if (cut > 0 && char.IsLowSurrogate(name[cut])) cut--;
        var end = Text(name[cut..], width, 0);
        var start = Text(name[..cut], Math.Max(20, width - end.Width), 0);
        Place(context, start, x, top);
        Place(context, end, x + start.Width, top);
    }

    private void Draw(DrawingContext context, string text, double width, int brush, double x, double top, bool right)
    {
        var layout = Text(text, width, brush);
        Place(context, layout, right ? x - layout.Width : x, top);
    }

    private static void Place(DrawingContext context, TextLayout text, double x, double top) =>
        text.Draw(context, new Point(x, Math.Round(top + (RowHeight - text.Height) / 2)));

    private TextLayout Text(string text, double width, int brush)
    {
        if (!_texts.TryGetValue((text, width, brush), out var layout))
            _texts[(text, width, brush)] = layout = new TextLayout(SafeName(text), Face, FontSize, brush == 0 ? _look.Ink : _look.Muted,
                textTrimming: TextTrimming.CharacterEllipsis, maxWidth: width, maxLines: 1);
        return layout;
    }

    /// <summary>
    /// Marks that turn the direction of text can make a program look like a document ("exe.pdf"). They are shown as a box.
    /// </summary>
    private static string SafeName(string text)
    {
        foreach (var c in text)
            if (IsHidden(c)) return string.Concat(text.Select(x => IsHidden(x) ? '\u25A1' : x));
        return text;
        static bool IsHidden(char c) => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069' or '\u200E' or '\u200F' or '\u061C';
    }

    private void ForgetTexts()
    {
        foreach (var text in _texts.Values) text.Dispose();
        _texts.Clear();
    }

    private void DrawIcon(DrawingContext context, FileEntry entry, double x, double y)
    {
        _folderShape ??= Geometry.Parse("M1 4.500A1.500 1.500 0 0 1 2.500 3H7l1.800 2H15.500A1.500 1.500 0 0 1 17 6.500v7a1.500 1.500 0 0 1-1.500 1.500h-13A1.500 1.500 0 0 1 1 13.500z");
        _fileShape ??= Geometry.Parse("M4 1H11l4 4v11a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V2a1 1 0 0 1 1-1z");
        using (context.PushTransform(Matrix.CreateTranslation(x, y)))
        using (context.PushOpacity((entry.Attributes & FileAttributes.Hidden) != 0 ? 0.5 : 1))
            context.DrawGeometry(entry.IsFolder ? _look.Folder : Look.KindBrush(entry.Extension), null, entry.IsFolder ? _folderShape! : _fileShape!);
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

    private static string ShowTime(long ticks) =>
        ticks <= 0 ? "" : new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);
}

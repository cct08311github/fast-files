using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>The tabs of a pane, drawn here. The wheel and two arrows move them when they do not all fit.</summary>
internal sealed class TabStrip : Control
{
    private const double Most = Tokens.TabMost, Arrow = Tokens.TabArrow;

    private readonly List<(TextLayout Text, double X, double Width)> _tabs = [];
    private TabSet? _set;
    private Look _look = Look.For(null);
    private double _offset, _total;
    private int _dragged = -1, _laidActive = -1;
    private DragStart _drag;

    public TabStrip()
    {
        Height = Tokens.TabHeight;
        Avalonia.Automation.AutomationProperties.SetName(this, "頁籤");
        ClipToBounds = true;
    }

    public event Action<int>? Chosen;
    public event Action<int>? CloseAsked;
    public event Action<int>? MenuAsked;
    public event Action? NewAsked;
    public event Action? Moved;

    private bool Overflows => _total > Bounds.Width + 0.5;
    private double View => Math.Max(0, Bounds.Width - (Overflows ? Arrow * 2 : 0));

    public void Show(TabSet set)
    {
        _dragged = -1;
        _drag.Cancel();
        // A replacement workspace can have the same active index and entirely different tab widths.
        if (!ReferenceEquals(_set, set)) _laidActive = -1;
        _set = set;
        Rebuild();
    }

    public void UseLook(Look look)
    {
        _look = look;
        Rebuild();
    }

    private void Rebuild()
    {
        foreach (var (text, _, _) in _tabs) text.Dispose();
        _tabs.Clear();
        _total = 0;
        if (_set is null) return;
        foreach (var (tab, i) in _set.Tabs.Select((t, i) => (t, i)))
        {
            var label = Shorten(SafeNames.Shown(PaneTab.Title(tab.Folder)));
            if (tab.Locked) label = "*" + label;
            var text = new TextLayout(label, Look.FaceOf(label), Tokens.Small, i == _set.Active ? _look.Ink : _look.Quiet, maxLines: 1,
                textTrimming: TextTrimming.CharacterEllipsis, maxWidth: Most);
            var width = Math.Max(Tokens.TabLeast, Math.Ceiling(text.Width) + Tokens.Wide);
            _tabs.Add((text, _total, width));
            _total += width;
        }
        // After tabs were closed there may be less to scroll.
        Limit();
        // The current tab is brought into sight when it changes; the wheel may move away from it.
        if (_laidActive != _set.Active || !Overflows) Reveal();
        _laidActive = _set.Active;
        Avalonia.Automation.AutomationProperties.SetName(this, $"頁籤，目前 {SafeNames.Shown(PaneTab.Title(_set.Current.Folder))}，第 {_set.Active + 1} 個，共 {_set.Tabs.Count} 個");
        InvalidateVisual();
    }

    /// <summary>A long name keeps its beginning and its end, where numbers and versions usually are.</summary>
    private static string Shorten(string name) => name.Length <= 22 ? name : SafeNames.Shortened(name, 13, 7);

    private void Reveal()
    {
        if (_set is null || _set.Active >= _tabs.Count || Bounds.Width <= 0) return;
        var (_, x, width) = _tabs[_set.Active];
        if (x < _offset) _offset = x;
        else if (x + width > _offset + View) _offset = x + width - View;
        Limit();
    }

    private void Limit() => _offset = Math.Clamp(_offset, 0, Math.Max(0, _total - View));

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        // The wheel may have moved away from the current tab; only one that was in sight is kept there.
        var was = e.PreviousSize.Width;
        var seen = was <= 0;
        if (!seen && _set is not null && _set.Active < _tabs.Count)
        {
            var (_, x, width) = _tabs[_set.Active];
            var view = Math.Max(0, was - (_total > was + 0.5 ? Arrow * 2 : 0));
            seen = x >= _offset - 0.5 && x + width <= _offset + view + 0.5;
        }
        Limit();
        if (seen) Reveal();
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(_look.Sheet, new Rect(Bounds.Size));
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        if (_set is null) return;
        using (context.PushClip(new Rect(0, 0, View, Bounds.Height)))
        {
            for (var i = 0; i < _tabs.Count; i++)
            {
                var (text, x, width) = _tabs[i];
                var area = new Rect(x - _offset, 0, width, Bounds.Height);
                if (area.Right < 0 || area.X > View) continue;
                // The current tab is underlined in ink: no boxes and no fills.
                if (i == _set.Active)
                    context.FillRectangle(_look.Ink, new Rect(area.X + Tokens.Gap, Bounds.Height - Tokens.Tight, width - Tokens.Wide, Tokens.Tight));
                text.Draw(context, new Point(DevicePixels.Snap(area.X + Tokens.Gap, scale), DevicePixels.Centre(0, Bounds.Height, text.Height, scale)));
            }
        }
        if (!Overflows) return;
        for (var side = 0; side < 2; side++)
        {
            var x = View + side * Arrow;
            var middle = Bounds.Height / 2;
            var (near, far) = (x + Arrow / 3, x + Arrow * 2 / 3);
            var (tip, back) = side == 0 ? (near, far) : (far, near);
            var pen = new Pen((side == 0 ? _offset > 0 : _offset < _total - View - 0.5) ? _look.Ink : _look.Ground, Tokens.Tight);
            context.DrawLine(pen, new Point(back, middle - Tokens.Narrow), new Point(tip, middle));
            context.DrawLine(pen, new Point(tip, middle), new Point(back, middle + Tokens.Narrow));
        }
    }

    private int At(double x)
    {
        if (x >= View) return -1;
        x += _offset;
        for (var i = 0; i < _tabs.Count; i++)
            if (x >= _tabs[i].X && x < _tabs[i].X + _tabs[i].Width) return i;
        return -1;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        Scroll(-(e.Delta.Y + e.Delta.X) * 60);
        e.Handled = true;
    }

    private void Scroll(double by)
    {
        _offset += by;
        Limit();
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetPosition(this);
        var properties = e.GetCurrentPoint(this).Properties;
        // The buttons at the side of a mouse mean something else.
        if (!(properties.IsLeftButtonPressed || properties.IsRightButtonPressed || properties.IsMiddleButtonPressed)) return;
        e.Handled = true;
        if (Overflows && point.X >= View)
        {
            Scroll(point.X < View + Arrow ? -120 : 120);
            return;
        }
        var at = At(point.X);
        if (at < 0)
        {
            if (e.ClickCount == 2 && properties.IsLeftButtonPressed) NewAsked?.Invoke();
        }
        else if (properties.IsMiddleButtonPressed) CloseAsked?.Invoke(at);
        else
        {
            Chosen?.Invoke(at);
            if (properties.IsRightButtonPressed) MenuAsked?.Invoke(at);
            else
            {
                _dragged = at;
                _drag.Down(point.X, point.Y);
            }
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragged < 0 || _set is null) return;
        var (x, y) = e.GetPosition(this);
        // Pressing a half-hidden tab scrolls the row; only the pointer itself moving away is a drag.
        if (!_drag.Move(x, y, e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)) return;
        if (x < 0 || x >= View) return;
        var to = TabSet.DragTarget([.. _tabs.Select(t => t.Width)], _dragged, x + _offset);
        if (to == _dragged) return;
        _set.Move(_dragged, to);
        _dragged = to;
        Rebuild();
        Moved?.Invoke();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragged = -1;
        _drag.Cancel();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragged = -1;
        _drag.Cancel();
    }
}

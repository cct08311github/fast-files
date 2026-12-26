using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// A row of words that can be pressed. They never take the keyboard. Each is a small control of its own, so that it is
/// drawn, pressed and read out in the one place that <see cref="BarLayout"/> gives it.
/// </summary>
internal sealed class ButtonBar : Panel
{
    public ButtonBar(params (string Key, string Text, Action Run)[] items)
    {
        foreach (var (key, text, run) in items) Children.Add(new BarItem(key, text, run));
    }

    /// <summary>What a screen reader calls a button whose word is only a sign.</summary>
    public void Call(int item, string name) => Avalonia.Automation.AutomationProperties.SetName(Children[item], name);

    public void UseLook(Look look)
    {
        foreach (var item in Children) ((BarItem)item).UseLook(look);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size available)
    {
        var (width, height) = (0.0, 0.0);
        foreach (var item in Children)
        {
            item.Measure(Size.Infinity);
            width += item.DesiredSize.Width;
            height = Math.Max(height, item.DesiredSize.Height);
        }
        return new Size(Math.Min(available.Width, width), height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var places = BarLayout.Fit([.. Children.Select(c => c.DesiredSize.Width)], size.Width + Tokens.Gap);
        for (var i = 0; i < places.Length; i++)
            Children[i].Arrange(new Rect(places[i].Left, 0, places[i].Width, places[i].Width > 0 ? size.Height : 0));
        return size;
    }
}

/// <summary>One word of a <see cref="ButtonBar"/>; its key stands in full ink before it.</summary>
internal sealed class BarItem : Control
{
    private readonly string _key, _word;
    private readonly Action _run;
    private TextLayout? _text;
    private Look _look = Look.For(null);
    private bool _over;

    public BarItem(string key, string word, Action run)
    {
        (_key, _word, _run) = (key.Length == 0 ? "" : key + " ", word, run);
        ClipToBounds = true;
        Avalonia.Automation.AutomationProperties.SetName(this, $"{key} {word}".Trim());
    }

    public void UseLook(Look look)
    {
        _look = look;
        _text?.Dispose();
        _text = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private TextLayout Text() => _text ??= new TextLayout(_key + _word, Look.Face, Tokens.Small, _look.Quiet, maxLines: 1,
        textStyleOverrides: _key.Length == 0 ? null : [new Avalonia.Utilities.ValueSpan<TextRunProperties>(0, _key.Length,
            new GenericTextRunProperties(new Typeface(Look.Font, FontStyle.Normal, FontWeight.SemiBold), Tokens.Small, foregroundBrush: _look.Ink))]);

    protected override Size MeasureOverride(Size available) => new(Math.Ceiling(Text().Width) + Tokens.Wide, Math.Ceiling(Text().Height));

    public override void Render(DrawingContext context)
    {
        var area = new Rect(Bounds.Size);
        // The whole place can be pressed, also between the letters.
        context.FillRectangle(Brushes.Transparent, area);
        if (_over) context.DrawRectangle(_look.Sheet, null, area, Tokens.Radius, Tokens.Radius);
        var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        Text().Draw(context, new Point(DevicePixels.Snap(Tokens.Gap, scale), DevicePixels.Centre(0, Bounds.Height, Text().Height, scale)));
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _over = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _over = false;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton == MouseButton.Left && new Rect(Bounds.Size).Contains(e.GetPosition(this))) _run();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(BarItem item) : ControlAutomationPeer(item), IInvokeProvider
    {
        public void Invoke() => item._run();
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        // One that has no room is not there for a screen reader either.
        protected override bool IsControlElementCore() => item.Bounds.Width > 0;
    }
}

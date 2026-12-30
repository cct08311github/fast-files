using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

internal readonly record struct PreviewSource(PaneView Pane, int Visit, PreviewTarget Target);

/// <summary>The same read-only surface in the other pane or an F3 dialog. Only the visible page is kept.</summary>
internal sealed class PreviewPane : Border
{
    public bool Quick { get; }
    private readonly PreviewRequests _requests;
    private readonly Func<PreviewSource> _choose;
    private PreviewSource? _source;
    private PreviewPage? _page;
    private ItemStamp? _first;
    private long _last;
    private bool _ended;
    private readonly TextBlock _title = Label("PreviewTitle"), _name = Label("PreviewFile");
    private readonly TextBlock _status = Label("PreviewStatus"), _hint = Label("PreviewHint");
    private readonly TextBlock _offsets = Column("PreviewPositions"), _hex = Column("PreviewHex"), _ascii = Column("PreviewAscii");
    private readonly TextBlock _positionLabel = Label("PreviewOffsetTitle", "位置"), _hexLabel = Label("PreviewHexTitle", "十六進位"),
        _asciiLabel = Label("PreviewAsciiTitle", "ASCII");
    private readonly Button _start, _previous, _next, _end, _jump, _close;
    private readonly ScrollViewer _body;
    private readonly StackPanel _navigation;
    private readonly Border _sheet;
    private int _width = 16;
    private Look _look = Look.For(null);
    private bool _problem;

    private static TextBlock Label(string id, string text = "")
    {
        var label = new TextBlock { Text = text, FontSize = Tokens.Text, FontFamily = Look.Font };
        AutomationProperties.SetAutomationId(label, id);
        return label;
    }

    private static TextBlock Column(string id)
    {
        var column = Label(id);
        column.FontFamily = new FontFamily(Tokens.ByteFonts);
        column.LineHeight = Tokens.Row;
        return column;
    }

    private static Button Press(string id, string label, Action act)
    {
        var button = new Button
        {
            Content = label, Focusable = false, Height = Tokens.PaneBar, MinWidth = 0,
            FontSize = Tokens.Small, Padding = new Thickness(Tokens.Gap, 0),
        };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => act();
        return button;
    }

    public PreviewPane(PreviewRequests requests, bool quick, Func<PreviewSource> choose, Action close)
    {
        (_requests, Quick, _choose) = (requests, quick, choose);
        Focusable = !quick;
        ClipToBounds = true;
        AutomationProperties.SetAutomationId(this, quick ? "QuickPreview" : "FilePreview");
        _title.Text = quick ? "快速預覽　原始位元組" : "原始位元組";
        _title.FontWeight = _name.FontWeight = FontWeight.SemiBold;
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _name.TextWrapping = _status.TextWrapping = _hint.TextWrapping = TextWrapping.Wrap;
        _name.MaxLines = 2;
        _name.TextTrimming = TextTrimming.CharacterEllipsis;
        _hint.FontSize = Tokens.Small;
        _hint.Text = quick ? "停留 0.3 秒讀取。按 F3 檢視，Ctrl+Q 關閉。" : "方向鍵捲動，PgUp、PgDn 翻頁，Home、End 到首尾，Ctrl+G 跳頁。";
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);

        _close = Press("ClosePreview", quick ? "關閉" : "關閉 Esc", close);
        var heading = new DockPanel();
        DockPanel.SetDock(_close, Dock.Right);
        heading.Children.AddRange([_close, _title]);
        var top = new StackPanel
        {
            Margin = new Thickness(Tokens.Gap, Tokens.Narrow), Spacing = Tokens.Narrow, Children = { heading, _name },
        };
        _start = Press("FirstPage", "首頁", () => PageKey(Key.Home));
        _previous = Press("PreviousPage", "上一頁", () => PageKey(Key.PageUp));
        _next = Press("NextPage", "下一頁", () => PageKey(Key.PageDown));
        _end = Press("LastPage", "末頁", () => PageKey(Key.End));
        _jump = Press("JumpPage", "跳頁", Jump);
        _navigation = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = Tokens.Narrow, IsVisible = false,
            Children = { _start, _previous, _next, _end, _jump },
        };
        var bottom = new StackPanel
        {
            Margin = new Thickness(Tokens.Gap), Spacing = Tokens.Narrow, Children = { _status, _navigation, _hint },
        };
        static StackPanel Lines(TextBlock label, TextBlock content) =>
            new() { Spacing = Tokens.Narrow, Children = { label, content } };
        var columns = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = Tokens.Wide,
            Children = { Lines(_positionLabel, _offsets), Lines(_hexLabel, _hex), Lines(_asciiLabel, _ascii) },
        };
        _body = new ScrollViewer
        {
            Content = columns, Focusable = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, IsVisible = false,
        };
        AutomationProperties.SetAutomationId(_body, "PreviewScroll");
        _sheet = new Border { Padding = new Thickness(Tokens.Gap), Child = _body };
        var all = new DockPanel();
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        all.Children.AddRange([top, bottom, _sheet]);
        Child = all;
        SizeChanged += (_, _) =>
        {
            // The stacked layout can leave less than half a window for a preview.
            var shortPane = Bounds.Height < Tokens.PreviewShort;
            _hint.IsVisible = _positionLabel.IsVisible = _hexLabel.IsVisible = _asciiLabel.IsVisible = !shortPane;
            _name.MaxLines = shortPane ? 1 : 2;
            var margin = shortPane ? Tokens.Tight : Tokens.Gap;
            bottom.Margin = new Thickness(Tokens.Gap, margin);
            _sheet.Padding = new Thickness(Tokens.Gap, margin);
            var width = Bounds.Width >= Tokens.PreviewWide ? 16 : 8;
            if (width == _width) return;
            _width = width;
            if (_page is { } page) Draw(page);
        };
    }

    public void UseLook(Look look)
    {
        _look = look;
        Background = look.Ground;
        _sheet.Background = look.Sheet;
        _name.Foreground = _hex.Foreground = _ascii.Foreground = look.Ink;
        _title.Foreground = _hint.Foreground = _offsets.Foreground = look.Quiet;
        _positionLabel.Foreground = _hexLabel.Foreground = _asciiLabel.Foreground = look.Quiet;
        _status.Foreground = _problem ? look.Warning : look.Ink;
        foreach (var button in (Button[])[_start, _previous, _next, _end, _jump, _close])
        {
            button.Background = look.Sheet;
            button.Foreground = look.Ink;
        }
    }

    private void Status(string text, bool problem = false)
    {
        _problem = problem;
        _status.Foreground = problem ? _look.Warning : _look.Ink;
        _status.Text = text;
        AutomationProperties.SetName(_status, text);
    }

    private void ClearPage()
    {
        _page = null;
        _offsets.Text = _hex.Text = _ascii.Text = "";
        _body.IsVisible = _navigation.IsVisible = false;
        _body.Offset = default;
    }

    public void Stop()
    {
        _ended = true;
        _requests.Stop();
        _source = null;
        _first = null;
        _name.Text = _title.Text = "";
        ClearPage();
        Status("");
    }

    public void Update()
    {
        if (_ended) return;
        var next = _choose();
        if (_source == next) return;
        if (!Quick && _source is not null)
        {
            // A dialog must never quietly become a view of another file.
            Stop();
            Status(PreviewFile.Changed, true);
            return;
        }
        _requests.Stop();
        _source = next;
        _first = null;
        ClearPage();
        _name.Text = "";
        _title.Text = Quick ? "快速預覽　原始位元組" : "原始位元組";
        if (next.Target.File is not { } entry)
        {
            Status(next.Target.Problem ?? PreviewFile.Unavailable, next.Target.Problem == PreviewFile.Changed);
            return;
        }
        _name.FontFamily = Look.FaceOf(entry.Name).FontFamily;
        _name.Text = SafeNames.Shown(entry.Name);
        _title.Text = (Quick ? "快速預覽　" : "") + "原始位元組"
            + (SafeNames.IsProgram(entry.Name) ? "　程式檔 " + SafeNames.Shown(entry.Extension.ToString()) : "");
        Load(0, Quick);
    }

    private async void Load(long offset, bool follow)
    {
        if (_ended || _source is not { } source || _choose() != source) { Update(); return; }
        ClearPage();
        Status(follow ? "等候選取…" : "讀取中…");
        await _requests.Start(source.Target, offset, _first, follow,
            () => !_ended && _source == source && _choose() == source, page =>
            {
                if (page.Problem is { } why) { Status(why, true); return; }
                _first ??= page.Stamp;
                _page = page;
                Draw(page);
            });
    }

    private void Draw(PreviewPage page)
    {
        var view = ByteView.Format(page, _width);
        _last = view.Last;
        (_offsets.Text, _hex.Text, _ascii.Text) = (view.Positions, view.Hex, view.Ascii);
        _body.IsVisible = !page.Bytes.IsEmpty;
        _navigation.IsVisible = _last > 0;
        _start.IsEnabled = _previous.IsEnabled = page.Offset > 0;
        _next.IsEnabled = _end.IsEnabled = page.Offset < _last;
        Status(view.Range);
    }

    public bool PageKey(Key key)
    {
        if (_page is not { } page) return false;
        if (key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            var x = key == Key.Left ? -Tokens.Wide : key == Key.Right ? Tokens.Wide : 0;
            var y = key == Key.Up ? -Tokens.Row : key == Key.Down ? Tokens.Row : 0;
            _body.Offset += new Vector(x, y);
            return true;
        }
        var offset = key switch
        {
            Key.Home => 0,
            Key.PageUp => Math.Max(0, page.Offset - PreviewFile.PageSize),
            Key.PageDown => Math.Min(_last, page.Offset + PreviewFile.PageSize),
            Key.End => _last,
            _ => -1,
        };
        if (offset < 0) return false;
        if (offset != page.Offset) Load(offset, false);
        return true;
    }

    public async void Jump()
    {
        if (_page is not { } page || _last == 0 || TopLevel.GetTopLevel(this) is not Window owner) return;
        var max = _last / PreviewFile.PageSize + 1;
        var prompt = new PromptWindow("跳頁", $"輸入頁碼（1 到 {max}）", (page.Offset / PreviewFile.PageSize + 1).ToString(CultureInfo.InvariantCulture));
        var text = await prompt.ShowDialog<string?>(owner);
        if (_ended || !ReferenceEquals(page, _page)) return;
        if (Quick) _source?.Pane.Filter.Focus();
        else Focus();
        if (text is null) return;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1 || number > max)
        {
            Status($"{ByteView.Format(page, _width).Range}　請輸入 1 到 {max} 的頁碼。", true);
            return;
        }
        Load((number - 1L) * PreviewFile.PageSize, false);
    }
}

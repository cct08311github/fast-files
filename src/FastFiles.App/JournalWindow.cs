using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Read-only history. Only the selected run ID ever goes back to the reader.</summary>
internal sealed class JournalWindow : Window
{
    private readonly Look _look = Look.For(Application.Current?.ActualThemeVariant);
    private readonly JournalPages<JournalRuns> _runs = new(JournalBrowser.Runs, p => p.Problem,
        new([], JournalProblem.Unavailable), Report);
    private JournalPages<JournalPage>? _pages;
    private readonly ListBox _files = new(), _steps = new();
    private readonly TextBlock _heading, _status, _position, _hint;
    private readonly Button _view, _back, _toggle, _first, _previous, _next;
    private readonly Control _catalog, _history;
    private readonly ScrollViewer _detail = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
    };
    private bool _pending, _busy, _closed;

    private static void Report(Exception error) => Program.Reports?.Report(DiagnosticStage.Journal, error);

    public JournalWindow()
    {
        Title = "操作紀錄";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = Look.Font;
        FontSize = Tokens.Text;
        Background = _look.Ground;
        Foreground = _look.Ink;
        (Width, Height) = (Tokens.PreviewWidth, Tokens.PreviewHeight);
        if (Screens.Primary is { } screen)
        {
            Width = Math.Min(Width, screen.WorkingArea.Width / screen.Scaling);
            Height = Math.Min(Height, screen.WorkingArea.Height / screen.Scaling - Tokens.TitleBar);
        }
        (MinWidth, MinHeight) = (Math.Min(Width, Tokens.SettingsWidth), Math.Min(Height, Tokens.LeastWindowHigh));
        AutomationProperties.SetAutomationId(this, "JournalWindow");
        _heading = Label("本機操作紀錄", _look.Ink, "JournalHeading");
        _heading.FontWeight = FontWeight.SemiBold;
        _position = Label("", _look.Quiet, "JournalPosition");
        _status = Label("", _look.Ink, "JournalStatus");
        _status.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        _hint = Label("", _look.Quiet, "JournalHint");
        _hint.FontSize = Tokens.Small;
        _hint.TextWrapping = TextWrapping.Wrap;

        _view = Press("JournalView", "查看紀錄  Enter", View);
        _back = Press("JournalBack", "回清單", BackToRuns);
        _toggle = Press("JournalPending", "待查項目", Toggle);
        _first = Press("JournalFirst", "重讀首頁", () => Read(true));
        _previous = Press("JournalPrevious", "上一頁", Previous);
        _next = Press("JournalNext", "下一頁", () => Read(false));
        var close = Press("JournalClose", "關閉  Esc", Close);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = Tokens.Narrow, Children = { _back, _toggle, _view },
        };
        var header = new DockPanel();
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.AddRange([actions, _heading]);
        var top = new StackPanel
        {
            Spacing = Tokens.Narrow, Margin = new Thickness(0, 0, 0, Tokens.Gap), Children = { header, _hint },
        };

        _catalog = Sheet(_files, "JournalRuns", "紀錄檔清單", "修改時間（本機）", "紀錄檔編號");
        _files.ItemTemplate = new FuncDataTemplate<JournalRun>((run, _) => run is null ? new TextBlock() :
            Columns(JournalText.Time(run.ModifiedUtc), run.Id.ToString("N")), supportsRecycling: false);
        _files.SelectionChanged += (_, _) => Buttons();
        _steps.ItemTemplate = new FuncDataTemplate<JournalRow>((row, _) => row is null ? new TextBlock() :
            Columns(JournalText.Time(row.Utc), JournalText.Field(row.TargetName, 80), JournalText.Step(row),
                _pending || row.Step == JournalStep.Failed || row.Step == JournalStep.SourceKept && !row.ContentsVerified),
            supportsRecycling: false);
        _steps.SelectionChanged += (_, _) => Detail();
        var rows = Sheet(_steps, "JournalSteps", "操作步驟", "紀錄時間（本機）", "目的名稱", "步驟");
        var detail = new Border { Background = _look.Sheet, Padding = new Thickness(Tokens.Gap), Child = _detail };
        Grid.SetRow(detail, 2);
        _history = new Grid
        {
            RowDefinitions = [new(GridLength.Star), new(new GridLength(Tokens.Gap)), new(GridLength.Star)],
            Children = { rows, detail },
        };
        var middle = new Grid { Children = { _catalog, _history } };
        var navigation = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = Tokens.Narrow, Children = { _first, _previous, _next, close },
        };
        var footer = new DockPanel();
        DockPanel.SetDock(navigation, Dock.Right);
        footer.Children.AddRange([navigation, _position]);
        var bottom = new StackPanel
        {
            Margin = new Thickness(0, Tokens.Gap, 0, 0), Spacing = Tokens.Narrow, Children = { _status, footer },
        };
        var root = new DockPanel { Margin = new Thickness(Tokens.Gap) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.AddRange([top, bottom, middle]);
        Content = root;
        Buttons();
        AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        Opened += (_, _) => Read(false);
        Closed += async (_, _) =>
        {
            _closed = true;
            var runs = _runs.DisposeAsync().AsTask();
            if (_pages is { } pages) await pages.DisposeAsync();
            await runs;
        };
    }

    private static TextBlock Label(string text, IBrush ink, string? id = null)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = Tokens.Text, FontFamily = Look.Font, Foreground = ink,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        if (id is not null) AutomationProperties.SetAutomationId(label, id);
        return label;
    }

    private Button Press(string id, string label, Action press)
    {
        var button = new Button
        {
            Content = label, Foreground = _look.Ink, Background = _look.Sheet, FontSize = Tokens.Small,
            Padding = new Thickness(Tokens.Gap, 0), MinWidth = 0, MinHeight = Tokens.RoomyRow,
        };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => press();
        return button;
    }

    private Grid Columns(string time, string name, string? step = null, bool warning = false)
    {
        var grid = new Grid
        {
            ColumnDefinitions = [new(new GridLength(Tokens.DateColumn + Tokens.SizeColumn)),
                new(new GridLength(step is null ? 0 : Tokens.LeastName)), new(GridLength.Star)],
        };
        var date = Label(time, _look.Quiet);
        date.TextAlignment = TextAlignment.Right;
        date.Margin = new Thickness(0, 0, Tokens.Wide, 0);
        var action = Label(step ?? "", warning ? _look.Warning : _look.Ink);
        var target = Label(name, _look.Ink);
        target.FontFamily = Look.FaceOf(name).FontFamily;
        target.TextTrimming = TextTrimming.PrefixCharacterEllipsis;
        Grid.SetColumn(action, 1);
        Grid.SetColumn(target, 2);
        grid.Children.AddRange([date, action, target]);
        return grid;
    }

    private DockPanel Sheet(ListBox list, string id, string label, string time, string name, string? step = null)
    {
        AutomationProperties.SetAutomationId(list, id);
        AutomationProperties.SetName(list, label);
        list.Background = _look.Sheet;
        list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(ListBoxItem.PaddingProperty, new Thickness(Tokens.Gap, Tokens.Tight)),
                new Setter(MinHeightProperty, Tokens.RoomyRow),
                new Setter(ListBoxItem.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
            },
        });
        var heading = Columns(time, name, step);
        heading.Margin = new Thickness(Tokens.Gap, Tokens.Narrow);
        DockPanel.SetDock(heading, Dock.Top);
        return new DockPanel { Background = _look.Sheet, Children = { heading, list } };
    }

    private void Keys(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else if (e.KeyModifiers == KeyModifiers.None && e.Key == Key.Enter && _files.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            View();
        }
        else if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Left) { e.Handled = true; BackToRuns(); }
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.PageUp) { e.Handled = true; Previous(); }
        else if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.PageDown) { e.Handled = true; Read(false); }
    }

    private void Buttons()
    {
        var catalog = _pages is null;
        _view.IsVisible = _catalog.IsVisible = catalog;
        _back.IsVisible = _toggle.IsVisible = _history.IsVisible = !catalog;
        _view.IsEnabled = !_busy && _files.SelectedItem is JournalRun;
        _toggle.IsEnabled = !_busy && (_pending || _pages?.Current?.Unfinished.Count > 0);
        _first.IsEnabled = _back.IsEnabled = !_busy;
        _previous.IsEnabled = !_busy && (_pages?.CanBack ?? _runs.CanBack);
        _next.IsEnabled = !_busy && (_pages?.CanNext ?? _runs.CanNext);
        _files.IsEnabled = _steps.IsEnabled = !_busy;
    }

    private void View()
    {
        if (_closed || _busy || _pages is not null || _files.SelectedItem is not JournalRun run) return;
        _pages = new(stop => JournalBrowser.ReadPages(run.Id, stop), p => p.Problem,
            new([], [], false, JournalProblem.Unavailable), Report);
        _heading.Text = $"操作紀錄　{run.Id:N}";
        Read(false);
    }

    private async void BackToRuns()
    {
        if (_closed || _busy || _pages is not { } pages) return;
        _busy = true;
        Buttons();
        await pages.DisposeAsync();
        if (_closed) return;
        _pages = null;
        _steps.ItemsSource = null;
        _detail.Content = null;
        _heading.Text = "本機操作紀錄";
        _busy = false;
        Present(keepSelection: true);
    }

    private async void Read(bool restart)
    {
        if (_closed || _busy || !restart && !(_pages?.CanNext ?? _runs.CanNext)) return;
        _busy = true;
        Buttons();
        Status("正在讀取本機紀錄…", false);
        var changed = _pages is { } pages ? await pages.Next(restart) : await _runs.Next(restart);
        if (_closed) return;
        _busy = false;
        if (changed) Present();
        else Buttons();
    }

    private void Previous()
    {
        if (!_closed && !_busy && (_pages?.Back() ?? _runs.Back())) Present();
    }

    private void Status(string text, bool warning)
    {
        _status.Text = text;
        _status.Foreground = warning ? _look.Warning : _look.Ink;
        AutomationProperties.SetName(_status, text);
    }

    private void Present(bool keepSelection = false)
    {
        var list = _pages is null ? _files : _steps;
        _pending = false;
        var number = _pages?.Number ?? _runs.Number;
        _position.Text = $"第 {number:N0} 頁";
        var earlier = number > 1 ? " 只保留最近兩頁，更早的內容請重讀首頁。" : "";
        if (_pages?.Current is { } page)
        {
            _hint.Text = "僅顯示記錄當時的步驟，未檢查目前檔案。名稱中的方框可能代表不可見字元。" + earlier;
            Status(JournalText.Summary(page), page.Problem is JournalProblem.Damaged or JournalProblem.Unavailable
                || page.EarlierUnfinished || page.Unfinished.Count > 0);
            _pending = page.Records.Count == 0 && page.Unfinished.Count > 0;
            ShowSteps(page);
        }
        else if (_runs.Current is { } runs)
        {
            _hint.Text = "請選取紀錄檔，再按 Enter 查看步驟。修改時間僅供參考，清單依目錄順序顯示。" + earlier;
            Status(JournalText.Summary(runs, number), runs.Problem is JournalProblem.Damaged or JournalProblem.Unavailable);
            if (!keepSelection)
            {
                _files.ItemsSource = runs.Runs;
                _files.SelectedIndex = runs.Runs.Count > 0 ? 0 : -1;
            }
        }
        Buttons();
        FocusList(list);
    }

    private static void FocusList(ListBox list)
    {
        if (list.SelectedIndex >= 0) list.ScrollIntoView(list.SelectedIndex);
        list.Focus();
    }

    private void Toggle()
    {
        if (_closed || _busy || _pages?.Current is not { } page || page.Unfinished.Count == 0) return;
        _pending = !_pending;
        ShowSteps(page);
        FocusList(_steps);
    }

    private void ShowSteps(JournalPage page)
    {
        var rows = _pending ? page.Unfinished : page.Records;
        _toggle.Content = _pending ? "本頁步驟" : page.Unfinished.Count > 0 ? $"待查項目（{page.Unfinished.Count}）" : "待查項目";
        _position.Text = $"第 {_pages!.Number:N0} 頁　{(_pending ? "待查" : "步驟")} {rows.Count:N0} 筆";
        AutomationProperties.SetName(_steps, _pending ? "截至本頁的待查項目" : "本頁操作步驟");
        _steps.ItemsSource = rows;
        _steps.SelectedIndex = rows.Count > 0 ? 0 : -1;
        Detail();
    }

    private void Detail()
    {
        _detail.Offset = default;
        _detail.Content = null;
        if (_steps.SelectedItem is not JournalRow row) return;
        var grid = new Grid { ColumnDefinitions = [new(GridLength.Auto), new(GridLength.Star)] };
        void Field(string id, string label, string value, bool warning = false)
        {
            var index = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var caption = Label(label, _look.Quiet);
            caption.Margin = new Thickness(0, 0, Tokens.Wide, Tokens.Narrow);
            caption.VerticalAlignment = VerticalAlignment.Top;
            var text = Label(value, warning ? _look.Warning : _look.Ink, "Journal" + id);
            text.FontFamily = Look.FaceOf(value).FontFamily;
            text.TextWrapping = TextWrapping.Wrap;
            Grid.SetRow(caption, index);
            Grid.SetRow(text, index);
            Grid.SetColumn(text, 1);
            grid.Children.AddRange([caption, text]);
        }
        Field("Result", _pending ? "待查原因" : "步驟說明", JournalText.Result(row, _pending),
            _pending || row.Step == JournalStep.Failed || row.Step == JournalStep.SourceKept && !row.ContentsVerified);
        Field("SourceFolder", "來源資料夾", JournalText.Field(row.SourceFolder));
        Field("SourceName", "來源名稱", JournalText.Field(row.SourceName));
        Field("TargetFolder", "目的資料夾", JournalText.Field(row.TargetFolder));
        Field("TargetName", "目的名稱", JournalText.Field(row.TargetName));
        if (row.TempName is { } temp) Field("TempName", "暫存名稱", JournalText.Field(temp));
        Field("Operation", "操作編號", $"{row.Operation:N}　項目 {1L + row.Number:N0}");
        Field("Attempt", "執行編號", row.Attempt == Guid.Empty ? "未記載" : row.Attempt.ToString("N"));
        _detail.Content = grid;
    }
}

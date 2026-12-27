using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>
/// The list of what differs, and what of it to do. Nothing is changed here.
/// ShowDialog&lt;int[]?&gt; returns the frozen row numbers, or null unless the run button was used.
/// </summary>
internal sealed class SyncPreviewWindow : OperationWindow
{
    internal SyncPreviewWindow(SyncChoices view, SyncScan scan, SyncDirection direction, bool stacked)
        : base("同步差異清單", Tokens.ResultWidth, Tokens.WindowHigh)
    {
        AutomationProperties.SetAutomationId(this, "SyncPreviewWindow");
        var one = ComparisonText.Side(true, stacked);
        var other = ComparisonText.Side(false, stacked);
        var left = FolderDifferences.Shown(scan.LeftRoot);
        var right = FolderDifferences.Shown(scan.RightRoot);
        var paths = direction switch
        {
            SyncDirection.LeftToRight => $"來源（{one}）　{left}\n目的（{other}）　{right}",
            SyncDirection.RightToLeft => $"來源（{other}）　{right}\n目的（{one}）　{left}",
            _ => $"兩側互相補齊\n{one}　{left}\n{other}　{right}",
        };
        var count = Label("SyncCount", "", Palette.Ink, true);
        var space = Label("SyncSpace", "", Palette.Warning, true);
        var detail = Label("SyncDetail", "", Palette.Ink);
        // Only rows in sight get a control and words.
        var rows = SevenRows();
        // The mark has a column of its own, so that the words of a row do not move when it is checked.
        rows.ItemTemplate = new FuncDataTemplate<int>((row, _) =>
        {
            var words = view.Words(row);
            var mark = new TextBlock { Text = view.Mark(row) };
            var text = new TextBlock { Text = words, FontFamily = Look.FaceOf(words).FontFamily, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(text, 1);
            return new Grid
            {
                ColumnDefinitions = { new ColumnDefinition(Tokens.CheckedColumn, GridUnitType.Pixel), new ColumnDefinition(GridLength.Star) },
                Children = { mark, text },
            };
        }, supportsRecycling: false);
        // Room for the scroll bar, which lies over the right edge of the rows.
        rows.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(ListBoxItem.PaddingProperty, new Thickness(Tokens.Gap, 0, Tokens.Wide, 0)) },
        });
        AutomationProperties.SetAutomationId(rows, "SyncRows");
        AutomationProperties.SetName(rows, "同步差異");
        var filters = Enum.GetValues<SyncFilter>();
        var filter = new ComboBox
        {
            ItemsSource = filters.Select(SyncChoices.FilterName).ToArray(), SelectedIndex = Array.IndexOf(filters, view.DefaultFilter),
        };
        AutomationProperties.SetAutomationId(filter, "SyncFilter");
        AutomationProperties.SetName(filter, "顯示哪些項目");
        var toggle = Press("SyncToggle", "");
        var allAdd = Press("SyncAllAdd", "勾選全部新增");
        var allReplace = Press("SyncAllReplace", "勾選全部覆寫（不含目的地較新）");
        var clear = Press("SyncClear", "清除勾選");
        allAdd.IsVisible = view.HasAdd;
        allReplace.IsVisible = view.HasReplace;
        var choosing = new WrapPanel { LineSpacing = Tokens.Gap, Children = { filter, toggle, allAdd, allReplace, clear } };
        var run = Press("SyncRun", "");
        var close = Press("SyncClose", "關閉", () => Close(null));
        close.IsCancel = true;
        Body.Children.AddRange([
            Label("SyncRoots", paths, Palette.Ink),
            Label("SyncSummary", view.Summary, Palette.Ink, true),
            Label("SyncHelp", "不會刪除任何項目。覆寫不能復原。用方向鍵查看，按空白鍵勾選。", Palette.Quiet),
            rows, detail, choosing, count, space]);
        int? Current() => rows.SelectedItem as int?;
        void Choices()
        {
            var total = view.Counts.Total;
            count.Text = view.CountText;
            space.Text = view.SpaceWarning;
            space.IsVisible = space.Text.Length > 0;
            run.Content = view.Action;
            AutomationProperties.SetName(run, view.Action);
            run.IsEnabled = total > 0;
            clear.IsEnabled = total > 0;
        }
        void Display()
        {
            var current = Current();
            toggle.IsEnabled = current is { } at && view.CanCheck(at);
            toggle.Content = current is { } row && view.CanCheck(row) ? view.IsChecked(row) ? "取消勾選" : "勾選" : "無法勾選";
            detail.Text = current is { } shown ? view.Detail(shown) : "";
            detail.FontFamily = Look.FaceOf(detail.Text).FontFamily;
        }
        // Words and accessible name are changed in place, so that selection, keyboard and scrolling stay.
        void Redraw(Control? container, int index)
        {
            if (container is not ListBoxItem item || rows.ItemsSource is not int[] shown || (uint)index >= (uint)shown.Length) return;
            var row = shown[index];
            if (item.Presenter?.Child is Grid { Children: [TextBlock mark, TextBlock text] })
                (mark.Text, text.Text) = (view.Mark(row), view.Words(row));
            AutomationProperties.SetName(item, view.Line(row));
        }
        void Refresh()
        {
            foreach (var container in rows.GetRealizedContainers()) Redraw(container, rows.IndexFromContainer(container));
            // The selected row can be kept while out of sight.
            Redraw(rows.ContainerFromIndex(rows.SelectedIndex), rows.SelectedIndex);
            Choices();
            Display();
        }
        void Toggle()
        {
            if (Current() is { } row && view.Toggle(row)) Refresh();
        }
        rows.ContainerPrepared += (_, e) => Redraw(e.Container, e.Index);
        allAdd.Click += (_, _) => { view.CheckAll(SyncKind.Add); Refresh(); };
        allReplace.Click += (_, _) => { view.CheckAll(SyncKind.Replace); Refresh(); };
        clear.Click += (_, _) => { view.Clear(); Refresh(); };
        void Fill()
        {
            var current = Current();
            var shown = view.Visible(filters[Math.Max(0, filter.SelectedIndex)]);
            rows.ItemsSource = shown;
            var at = current is { } row ? Array.BinarySearch(shown, row) : -1;
            rows.SelectedIndex = at >= 0 ? at : shown.Length > 0 ? 0 : -1;
            if (rows.SelectedIndex >= 0) rows.ScrollIntoView(rows.SelectedIndex);
            Choices();
            Display();
        }
        rows.SelectionChanged += (_, _) => Display();
        filter.SelectionChanged += (_, _) => Fill();
        Fill();
        // A press on the button stands for the row shown then.
        int? pressed = null;
        toggle.AddHandler(PointerPressedEvent, (_, _) => pressed = Current(), RoutingStrategies.Tunnel);
        // Released outside the button there is no click, and the press must not hold back the next one by key.
        // A click comes before the capture is lost.
        toggle.PointerCaptureLost += (_, _) => pressed = null;
        toggle.Click += (_, _) =>
        {
            if (pressed is null || pressed == Current()) Toggle();
            pressed = null;
        };
        run.Click += (_, _) =>
        {
            if (view.Freeze() is { } picked) Close(picked);
        };
        Actions(close, run);
        var held = false;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            // Escape is the filter's while its list is open: it closes the list, and the checks are not thrown away.
            if (e.Key == Key.Escape && filter.IsDropDownOpen) { filter.IsDropDownOpen = false; e.Handled = true; }
            else if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
            else if (e.Key == Key.Enter && run.IsKeyboardFocusWithin) e.Handled = true;
            else if (e.Key == Key.Space && (rows.IsKeyboardFocusWithin || toggle.IsKeyboardFocusWithin))
            {
                e.Handled = true;
                if (held || e.KeyModifiers != KeyModifiers.None) return;
                held = true;
                Toggle();
            }
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Space) held = false; }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => held = false;
    }
}

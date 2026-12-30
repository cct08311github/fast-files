using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// Choose what to copy to the other side. Nothing is checked beforehand and nothing is changed here.
/// ShowDialog&lt;(Direction, int[])?&gt; returns null unless a copy button was used.
/// </summary>
internal sealed class FolderComparisonWindow : OperationWindow
{
    internal FolderComparisonWindow(FolderDifferences view, bool stacked)
        : base("比對兩側資料夾", Tokens.ResultWidth, Tokens.ListHeight)
    {
        AutomationProperties.SetAutomationId(this, "FolderComparisonWindow");
        var count = Label("FolderCount", "", Palette.Ink, true);
        var detail = Label("FolderDetail", "", Palette.Ink);
        // Only rows in sight get a control and words.
        var rows = SevenRows();
        rows.ItemTemplate = new FuncDataTemplate<int>((row, _) =>
        {
            var line = view.Line(row);
            return new TextBlock { Text = line, FontFamily = Look.FaceOf(line).FontFamily, TextTrimming = TextTrimming.CharacterEllipsis };
        }, supportsRecycling: false);
        AutomationProperties.SetAutomationId(rows, "FolderRows");
        AutomationProperties.SetName(rows, "比對結果");
        var same = new CheckBox { Content = "也顯示相同的項目" };
        AutomationProperties.SetAutomationId(same, "FolderSame");
        var toggle = Press("FolderToggle", "");
        var allLeft = Press("FolderAllLeft", "勾選全部只在" + ComparisonText.Side(true, stacked) + "的");
        var allRight = Press("FolderAllRight", "勾選全部只在" + ComparisonText.Side(false, stacked) + "的");
        var clear = Press("FolderClear", "清除勾選");
        allLeft.IsVisible = view.Has(FolderComparison.Kind.LeftOnly);
        allRight.IsVisible = view.Has(FolderComparison.Kind.RightOnly);
        var choosing = new WrapPanel { LineSpacing = Tokens.Gap, Children = { toggle, allLeft, allRight, clear } };
        var toLeft = Press("FolderToLeft", "複製到" + ComparisonText.Side(true, stacked));
        var toRight = Press("FolderToRight", "複製到" + ComparisonText.Side(false, stacked));
        var close = Press("FolderClose", "關閉", () => Close(null));
        close.IsCancel = true;
        Body.Children.AddRange([
            Label("FolderSummary", view.Summary, Palette.Ink, true),
            Label("FolderHelp", "用方向鍵查看，按空白鍵勾選。只複製勾選的檔案，不刪除任何項目。", Palette.Quiet),
            rows, same, choosing, count, detail]);
        int? Current() => rows.SelectedItem as int?;
        // What the checked rows allow. Freeze goes through every row, so it is left to the copy itself.
        void Choices()
        {
            var left = view.CanCopyAll(FolderComparison.Direction.RightToLeft);
            var right = view.CanCopyAll(FolderComparison.Direction.LeftToRight);
            count.Text = $"已勾選 {view.Selected:N0} 項"
                + (view.Selected > 0 && !left && !right ? "。勾選的項目不能往同一側複製，請分次處理。" : "");
            toLeft.IsEnabled = left;
            toRight.IsEnabled = right;
            clear.IsEnabled = view.Selected > 0;
        }
        // Only the selected row, as this runs at every move.
        void Display()
        {
            var current = Current();
            toggle.IsEnabled = current is { } at && view.CanSelect(at);
            toggle.Content = current is { } row && view.CanSelect(row) ? view.IsSelected(row) ? "取消勾選" : "勾選" : "無法複製";
            detail.Text = current is { } shown ? view.Detail(shown) : "";
            detail.FontFamily = Look.FaceOf(detail.Text).FontFamily;
        }
        // Words and accessible name are changed in place, so that selection, keyboard and scrolling stay.
        void Mark(Control? container, int index)
        {
            if (container is not ListBoxItem item || rows.ItemsSource is not int[] shown || (uint)index >= (uint)shown.Length) return;
            var line = view.Line(shown[index]);
            if (item.Presenter?.Child is TextBlock text) text.Text = line;
            AutomationProperties.SetName(item, line);
        }
        void Refresh()
        {
            foreach (var container in rows.GetRealizedContainers()) Mark(container, rows.IndexFromContainer(container));
            // The selected row can be kept while out of sight.
            Mark(rows.ContainerFromIndex(rows.SelectedIndex), rows.SelectedIndex);
            Choices();
            Display();
        }
        void Toggle()
        {
            if (Current() is { } row && view.Toggle(row)) Refresh();
        }
        rows.ContainerPrepared += (_, e) => Mark(e.Container, e.Index);
        allLeft.Click += (_, _) => { view.Check(FolderComparison.Kind.LeftOnly); Refresh(); };
        allRight.Click += (_, _) => { view.Check(FolderComparison.Kind.RightOnly); Refresh(); };
        clear.Click += (_, _) => { view.Clear(); Refresh(); };
        void Fill()
        {
            var current = Current();
            var shown = view.Visible(same.IsChecked == true);
            rows.ItemsSource = shown;
            var at = current is { } row ? Array.IndexOf(shown, row) : -1;
            rows.SelectedIndex = at >= 0 ? at : shown.Length > 0 ? 0 : -1;
            if (rows.SelectedIndex >= 0) rows.ScrollIntoView(rows.SelectedIndex);
            Choices();
            Display();
        }
        rows.SelectionChanged += (_, _) => Display();
        same.IsCheckedChanged += (_, _) => Fill();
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
        void Copy(FolderComparison.Direction direction)
        {
            if (view.Freeze(direction) is { Length: > 0 } picked) Close((direction, picked));
        }
        toLeft.Click += (_, _) => Copy(FolderComparison.Direction.RightToLeft);
        toRight.Click += (_, _) => Copy(FolderComparison.Direction.LeftToRight);
        Actions(close, toLeft, toRight);
        var held = false;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
            else if (e.Key == Key.Enter && (toLeft.IsKeyboardFocusWithin || toRight.IsKeyboardFocusWithin)) e.Handled = true;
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

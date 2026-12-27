using System.Collections.ObjectModel;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Choose suggestions without touching the disk. The engine will check the chosen names separately.</summary>
internal sealed class BatchNamesWindow : OperationWindow
{
    internal BatchNamesWindow(BatchNames draft) : base("批次改名預覽", Tokens.ResultWidth, Tokens.ListHeight)
    {
        AutomationProperties.SetAutomationId(this, "BatchNamesWindow");
        var count = Label("BatchCount", "", Palette.Ink, true);
        var lines = new ObservableCollection<string>(Enumerable.Range(0, draft.Count).Select(draft.Line));
        var rows = SevenRows();
        rows.ItemsSource = lines;
        AutomationProperties.SetAutomationId(rows, "BatchRows");
        AutomationProperties.SetName(rows, "原名稱與新名稱");
        var detail = Label("BatchDetail", "", Palette.Ink);
        var warning = Label("BatchLimit", $"若完成超過 {UndoHistory.BatchLimit:N0} 項，整批將無法用 Ctrl+Z 復原。", Palette.Warning, true);
        var toggle = Press("BatchToggle", "");
        var next = Press("BatchCheck", "檢查所選名稱");
        var cancel = Press("BatchCancel", "取消", () => Close(false));
        cancel.IsCancel = true;
        Body.Children.Add(count);
        var readings = draft.Readings.Count == 0 ? null : new ComboBox
        {
            ItemsSource = draft.Readings, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch,
            // A description holds parts of names, so it wraps and never widens the window.
            ItemTemplate = new FuncDataTemplate<string>((text, _) => new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }),
        };
        if (readings is not null)
        {
            AutomationProperties.SetAutomationId(readings, "BatchReading");
            AutomationProperties.SetName(readings, "範例的解讀");
            Body.Children.AddRange([Label("BatchReadingHelp", "這個範例有不只一種解讀，請選一種：", Palette.Ink), readings]);
        }
        Body.Children.AddRange([
            Label("BatchHelp", "用方向鍵查看，按空白鍵切換。標示「待選」的項目要逐項同意。", Palette.Quiet),
            rows, toggle, detail, warning]);
        void Display()
        {
            var at = rows.SelectedIndex;
            count.Text = $"將改名 {draft.Included:N0} 項，共 {draft.Count:N0} 項。至少選兩項，檢查後會再確認。";
            next.IsEnabled = draft.Included >= 2;
            warning.IsVisible = draft.Included > UndoHistory.BatchLimit;
            toggle.IsEnabled = at >= 0 && draft.CanInclude(at);
            if (at < 0) { detail.Text = ""; return; }
            toggle.Content = !draft.CanInclude(at) ? "無法改名" : draft.IsIncluded(at) ? "略過這一項" : "同意這一項";
            detail.Text = draft.Detail(at);
            detail.FontFamily = Look.FaceOf(detail.Text).FontFamily;
            detail.Foreground = draft[at].Certainty == RenameCertainty.Unsure || !draft.CanInclude(at)
                ? Palette.Warning : Palette.Ink;
        }
        void Toggle()
        {
            var at = rows.SelectedIndex;
            if (at < 0 || !draft.Toggle(at)) return;
            lines[at] = draft.Line(at);
            rows.SelectedIndex = at;
            rows.ScrollIntoView(at);
            Display();
        }
        rows.SelectionChanged += (_, _) => Display();
        if (readings is not null)
            readings.SelectionChanged += (_, _) =>
            {
                if (readings.SelectedIndex < 0) return;
                var at = rows.SelectedIndex;
                draft.Read(readings.SelectedIndex);
                for (var i = 0; i < draft.Count; i++) lines[i] = draft.Line(i);
                rows.SelectedIndex = at;
                if (at >= 0) rows.ScrollIntoView(at);
                Display();
            };
        rows.SelectedIndex = 0;
        Display();
        var pressed = -1;
        toggle.AddHandler(PointerPressedEvent, (_, _) => pressed = rows.SelectedIndex, RoutingStrategies.Tunnel);
        // Released outside the button there is no click, and the press must not hold back the next one by key.
        // A click comes before the capture is lost.
        toggle.PointerCaptureLost += (_, _) => pressed = -1;
        toggle.Click += (_, _) =>
        {
            if (pressed < 0 || pressed == rows.SelectedIndex) Toggle();
            pressed = -1;
        };
        next.Click += (_, _) => { if (draft.Included >= 2) Close(true); };
        Actions(cancel, next);
        bool held = false;
        AddHandler(KeyDownEvent, (_, e) =>
        {
            // With the keyboard on the readings, Escape is theirs: an open list closes first, not the window.
            if (e.Key == Key.Escape && readings is not null && (readings.IsDropDownOpen || readings.IsKeyboardFocusWithin)) return;
            if (e.Key == Key.Escape) { e.Handled = true; Close(false); }
            else if (e.Key == Key.Enter && next.IsKeyboardFocusWithin) e.Handled = true;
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

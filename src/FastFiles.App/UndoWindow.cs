using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Interactivity;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>Return only the reviewed row. The owner takes it after the dialog has closed.</summary>
internal sealed class UndoWindow : OperationWindow
{
    public UndoWindow(UndoHistory history, bool restore) : base(restore ? "還原保留資料夾" : "復原")
    {
        AutomationProperties.SetAutomationId(this, "UndoWindow");
        var view = new UndoText(history, restore);
        Body.Children.Add(Label("UndoSummary", view.Summary, view.Warning ? Palette.Warning : Palette.Ink, true));
        var notice = Label("UndoNotice", view.Notice, Palette.Ink);
        notice.IsVisible = view.Notice.Length > 0;
        Body.Children.Add(notice);

        var confirm = Press("UndoConfirm", restore ? "還原這一項" : "復原這一項");
        confirm.IsEnabled = false;
        confirm.IsVisible = view.Count > 0;
        var cancel = Press("UndoCancel", view.Count == 0 ? "關閉" : "取消", () => Close(null));
        cancel.IsCancel = true;
        var index = -1;
        UndoHistory.Row? reviewed = null;
        Browse(view.Count, i =>
        {
            if (i != index && confirm.IsKeyboardFocusWithin) cancel.Focus();
            index = i;
            reviewed = view.Choice(i);
            confirm.IsEnabled = reviewed is not null;
            return view.Detail(i);
        }, view.Attention, view.Start);

        // Alt+Left/Right can change the preview between a pointer press and release.
        int? pressed = null;
        confirm.AddHandler(PointerPressedEvent, (_, _) => pressed = index, RoutingStrategies.Tunnel);
        confirm.Click += (_, _) =>
        {
            if (pressed is { } started && started != index) { pressed = null; cancel.Focus(); return; }
            if (reviewed is not null && ReferenceEquals(reviewed, view.Choice(index))) Close(reviewed);
            else Close(null);
        };
        // Start on Cancel. Confirm by click or by Space on the focused button, never a stray Enter.
        Actions(cancel, confirm);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(null); }
            else if (e.Key == Key.Enter && confirm.IsKeyboardFocusWithin) e.Handled = true;
            else if (e.Key == Key.Space && confirm.IsKeyboardFocusWithin) pressed = index;
        }, RoutingStrategies.Tunnel);
    }
}

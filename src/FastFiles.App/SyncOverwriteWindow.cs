using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Interactivity;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// The second question before files are replaced. ShowDialog&lt;bool&gt; is false unless the button that says so was
/// clicked or pressed with the space bar. Enter never does it.
/// </summary>
internal sealed class SyncOverwriteWindow : OperationWindow
{
    internal SyncOverwriteWindow(int files, int newer) : base("確認覆寫", Tokens.SettingsWidth, Tokens.PreviewShort)
    {
        AutomationProperties.SetAutomationId(this, "SyncOverwriteWindow");
        Body.Children.Add(Label("SyncOverwriteQuestion", SyncText.OverwriteQuestion(files), Palette.Ink, true));
        Body.Children.Add(Label("SyncOverwriteNotice", SyncText.OverwriteNotice(newer), Palette.Warning, true));
        var proceed = Press("SyncOverwriteProceed", "覆寫並同步", () => Close(true));
        var cancel = Press("SyncOverwriteCancel", "取消", () => Close(false));
        cancel.IsCancel = true;
        cancel.IsDefault = true;
        Actions(cancel, proceed);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(false); }
            else if (e.Key == Key.Enter && proceed.IsKeyboardFocusWithin) e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }
}

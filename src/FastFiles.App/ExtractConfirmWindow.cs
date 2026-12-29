using System.Runtime.ExceptionServices;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>
/// The question before unpacking. ShowDialog&lt;bool&gt; is false unless the button that says so was clicked or
/// pressed with the space bar, and, for an archive that expands a lot, confirmed once more. Enter never does it.
/// </summary>
internal sealed class ExtractConfirmWindow : OperationWindow
{
    private ExceptionDispatchInfo? _failure;

    // Report a failed second question through the same FileWork path as a failed first one.
    internal async Task<bool> Confirm(Window owner)
    {
        var confirmed = await ShowDialog<bool>(owner);
        _failure?.Throw();
        return confirmed;
    }

    internal ExtractConfirmWindow(ExtractPlan plan) : base("確認解壓縮")
    {
        AutomationProperties.SetAutomationId(this, "ZipConfirmWindow");
        var refused = plan.Refused != Reason.None;
        if (refused) Body.Children.Add(Label("ZipConfirmRefused", ZipText.Refused(plan, FileList.ShowSize), Palette.Warning, true));
        var places = ZipText.Source(plan) + "\n" + ZipText.NewFolder(plan);
        var paths = Label("ZipConfirmPaths", places, Palette.Ink);
        paths.FontFamily = Look.FaceOf(places).FontFamily;
        Body.Children.Add(paths);
        Body.Children.Add(Label("ZipConfirmAmount", ZipText.Amount(plan, FileList.ShowSize),
            plan.LeftOut.Count > 0 ? Palette.Warning : Palette.Ink, true));
        if (plan.LongPaths > 0)
            Body.Children.Add(Label("ZipConfirmLongPaths", ZipText.LongPaths(plan.LongPaths), Palette.Warning));
        if (plan.Archive.Zone == ZoneState.NotKept)
            Body.Children.Add(Label("ZipConfirmZone", ZipText.ZoneNotKept, Palette.Warning));
        Body.Children.Add(Label("ZipConfirmPromise", ZipText.NoOverwrite, Palette.Quiet));
        Browse(plan.LeftOut.Count, i => ZipText.LeftOutItem(plan.LeftOut[i]), _ => false);
        var proceed = Press("ZipConfirmProceed", "解壓縮");
        proceed.IsVisible = !refused;
        var cancel = Press("ZipConfirmCancel", refused ? "關閉" : "取消", () => Close(false));
        cancel.IsCancel = true;
        cancel.IsDefault = true;
        var asking = false;
        proceed.Click += (_, _) => _ = Proceed();
        async Task Proceed()
        {
            if (refused || asking) return;
            asking = true;
            try
            {
                if (plan.ExpandsALot && !await new ExtractExpandsWindow(plan.Compressed, plan.Bytes).ShowDialog<bool>(this))
                    return;
                if (IsVisible) Close(true);
            }
            catch (Exception error)
            {
                _failure = ExceptionDispatchInfo.Capture(error);
                if (IsVisible) Close(false);
            }
            finally { asking = false; }
        }
        Actions(cancel, proceed);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(false); }
            else if (e.Key == Key.Enter && proceed.IsKeyboardFocusWithin) e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }
}

/// <summary>The second question for a small archive with much in it. False unless clearly asked for.</summary>
internal sealed class ExtractExpandsWindow : OperationWindow
{
    internal ExtractExpandsWindow(long compressed, long bytes) : base("展開後非常大", Tokens.SettingsWidth, Tokens.PreviewShort)
    {
        AutomationProperties.SetAutomationId(this, "ZipExpandsWindow");
        Body.Children.Add(Label("ZipExpandsQuestion", "仍要解壓縮嗎？", Palette.Ink, true));
        Body.Children.Add(Label("ZipExpandsNotice", ZipText.Expands(compressed, bytes, FileList.ShowSize), Palette.Warning, true));
        var proceed = Press("ZipExpandsProceed", "仍要解壓縮", () => Close(true));
        var cancel = Press("ZipExpandsCancel", "取消", () => Close(false));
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

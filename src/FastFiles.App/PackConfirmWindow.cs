using Avalonia.Automation;
using Avalonia.Input;
using Avalonia.Interactivity;
using FastFiles.Core;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>
/// The question before packing. ShowDialog&lt;bool&gt; is false unless the button that says so was clicked or
/// pressed with the space bar. Enter never does it.
/// </summary>
internal sealed class PackConfirmWindow : OperationWindow
{
    internal PackConfirmWindow(PackPlan plan) : base("確認建立 ZIP")
    {
        AutomationProperties.SetAutomationId(this, "PackConfirmWindow");
        var refused = plan.Refused != Reason.None;
        if (refused) Body.Children.Add(Label("PackRefused", ZipText.Refused(plan), Palette.Warning, true));
        else if (plan.LeftOut.Count > 0)
            Body.Children.Add(Label("PackLeftOut", ZipText.NotPacked(plan.LeftOut.Count), Palette.Warning, true));
        if (plan.Items.SaysLeftOut is { } hidden)
            Body.Children.Add(Label("PackConfirmHidden", hidden, Palette.Warning, true));
        var places = ZipText.Sources(plan) + "\n" + ZipText.Target(plan);
        var paths = Label("PackPaths", places, Palette.Ink);
        paths.FontFamily = Look.FaceOf(places).FontFamily;
        Body.Children.Add(paths);
        // A refused plan has not counted everything.
        if (!refused)
        {
            Body.Children.Add(Label("PackAmount", ZipText.Amount(plan, FileList.ShowSize), Palette.Ink, true));
            Body.Children.Add(Label("PackScope", ZipText.PackScope, Palette.Quiet));
        }
        if (plan.Unextractable > 0)
            Body.Children.Add(Label("PackUnextractable", ZipText.Unextractable(plan.Unextractable), Palette.Warning));
        Body.Children.Add(Label("PackKept", ZipText.Kept, Palette.Quiet));
        Body.Children.Add(Label("PackPromise", ZipText.SourceKept + ZipText.NoOverwrite, Palette.Quiet));
        Browse(plan.LeftOut.Count, i => ZipText.NotPackedItem(plan.LeftOut[i]), _ => false);
        var proceed = Press("PackProceed", "建立 ZIP", () =>
        {
            if (!refused) Close(true);
        });
        proceed.IsVisible = !refused;
        var cancel = Press("PackConfirmCancel", refused ? "關閉" : "取消", () => Close(false));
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

using Avalonia.Automation;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>What came of packing. Pure review: this dialog cannot start, resume or repeat anything.</summary>
internal sealed class PackResultWindow : OperationWindow
{
    internal PackResultWindow(PackPlan plan, PackResult result) : base("建立 ZIP 結果")
    {
        AutomationProperties.SetAutomationId(this, "PackResultWindow");
        var ink = ZipText.Warns(plan, result) ? Palette.Warning : Palette.Ink;
        Body.Children.Add(Label("PackResultTitle", ZipText.Title(plan, result), ink, true));
        // The item at fault is in the summary, above what was never to be packed.
        Body.Children.Add(Label("PackResultSummary", ZipText.Summary(plan, result, FileList.ShowSize), ink));
        Browse(plan.LeftOut.Count, i => ZipText.NotPackedItem(plan.LeftOut[i]), _ => false);
        var close = Press("PackResultClose", "關閉", () => Close());
        close.IsCancel = true;
        Actions(close);
    }
}

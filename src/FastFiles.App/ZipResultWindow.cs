using Avalonia.Automation;
using FastFiles.Core.Operations;

namespace FastFiles.App;

/// <summary>What came of unpacking. Pure review: this dialog cannot start, resume or repeat anything.</summary>
internal sealed class ZipResultWindow : OperationWindow
{
    internal ZipResultWindow(ExtractPlan plan, ExtractResult result) : base("解壓縮結果")
    {
        AutomationProperties.SetAutomationId(this, "ZipResultWindow");
        var ink = ZipText.Warns(result) ? Palette.Warning : Palette.Ink;
        Body.Children.Add(Label("ZipResultTitle", ZipText.Title(result), ink, true));
        Body.Children.Add(Label("ZipResultSummary", ZipText.Summary(plan, result, FileList.ShowSize), ink));
        // What failed first, then what was never to be handled.
        var failed = result.Failures.Count;
        Browse(failed + result.LeftOut.Count,
            i => i < failed ? ZipText.Failure(result.Failures[i]) : ZipText.LeftOutItem(result.LeftOut[i - failed]),
            i => i < failed);
        var close = Press("ZipResultClose", "關閉", () => Close());
        close.IsCancel = true;
        Actions(close);
    }
}

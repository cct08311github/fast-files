#if FASTFILES_MEASURE
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

// Separate executable only. Use the real dialog and dispatcher, no path arguments or desktop input.
internal sealed class ComparisonProbeWindow : Window
{
    internal ComparisonProbeWindow()
    {
        Title = "FastFiles comparison check";
        Width = Tokens.NoticeWidth;
        Height = Tokens.Page * 3;
        Opened += (_, _) => Dispatcher.UIThread.Post(() => _ = Check());
    }

    private async Task Check()
    {
        bool passed;
        try { passed = await ComparisonWindow.CheckClosing(this); }
        catch (Exception) { passed = false; }
        using var output = Console.OpenStandardOutput();
        output.Write(passed ? "CANCELLED"u8 : "FAILED"u8);
        Close();
    }
}

internal sealed partial class ComparisonWindow
{
    internal static async Task<bool> CheckClosing(Window owner)
    {
        var left = (new FileEntry("oak.bin", 200_000_001, 1, FileAttributes.Normal), @"C:\Grove");
        var right = (new FileEntry("ash.bin", 200_000_001, 1, FileAttributes.Normal), @"C:\Wood");
        foreach (var test in new[] { "escape", "changed", "fault" })
        {
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var checks = 0;
            bool Current()
            {
                checks++;
                if (test == "fault") throw new InvalidOperationException();
                return test != "changed";
            }
            var view = new ComparisonWindow(left, right, false, Current, () => { calls++; cancelled.TrySetResult(); });
            view.Opened += (_, _) => opened.TrySetResult();
            var limit = TimeSpan.FromSeconds(3);
            var shown = view.ShowDialog(owner);
            // No disk access. The last progress message and a verdict are deliberately delayed past cancellation.
            var worker = Task.Run(async () =>
            {
                await release.Task;
                view.Report(left.Item1.Size);
                return new ComparisonResult(ComparisonKind.Equal);
            });
            try
            {
                await opened.Task.WaitAsync(limit);
                if (test == "escape")
                {
                    if (!view.IsVisible || view._finished || !view._timer.IsEnabled) return false;
                    var key = new KeyEventArgs { RoutedEvent = KeyDownEvent, Key = Key.Escape };
                    view._close.RaiseEvent(key);
                    if (!key.Handled) return false;
                }
                await cancelled.Task.WaitAsync(limit);
                if (test == "changed")
                {
                    if (!view.IsVisible || view._state.Text != ComparisonText.Changed) return false;
                    view.Close();
                }
                await shown.WaitAsync(limit);
                if (test != "escape" && checks != 1 || calls != 1 || worker.IsCompleted
                    || !view._finished || view.IsVisible || view._timer.IsEnabled) return false;
                var before = view._state.Text;
                release.TrySetResult();
                view.Finish(await worker.WaitAsync(limit), true);
                view.EndSession();
                if (calls != 1 || before != view._state.Text || view._timer.IsEnabled) return false;
            }
            finally
            {
                release.TrySetResult();
                view.EndSession();
                await worker.WaitAsync(limit);
            }
        }
        return true;
    }
}
#endif

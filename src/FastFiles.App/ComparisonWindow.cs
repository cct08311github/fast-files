using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

internal sealed partial class ComparisonWindow : OperationWindow, IProgress<long>
{
    private readonly TextBlock _state, _hint;
    private readonly Button _close;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly long _left, _right;
    private long _matched = -1;
    private bool _finished;

    public ComparisonWindow(PreviewTarget left, PreviewTarget right, bool stacked, Func<bool> current, Action cancel)
        : this((left.File!.Value, left.Listing.Folder!), (right.File!.Value, right.Listing.Folder!), stacked, current, cancel) { }

    private ComparisonWindow((FileEntry File, string Folder) left, (FileEntry File, string Folder) right,
        bool stacked, Func<bool> current, Action cancel) : base("比對兩個檔案的內容")
    {
        _left = left.File.Size;
        _right = right.File.Size;
        _state = Label("CompareStatus", "正在比對…", Palette.Ink, true);
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        _hint = Label("CompareHint", "比對期間可能無法寫入或改名。按 Esc 可取消並關閉。", Palette.Quiet);
        Body.Children.AddRange([_state, _hint,
            Label("CompareScope", "只比對讀取時的主要內容，不含檔案屬性及附加資料。", Palette.Quiet)]);
        ShowFile("CompareLeft", left, true);
        ShowFile("CompareRight", right, false);
        _close = Press("CompareClose", "取消並關閉", Close);
        Actions(_close);
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        }, RoutingStrategies.Tunnel);

        // Read on a worker. The timer and the final update alone touch this window.
        _timer.Tick += (_, _) =>
        {
            if (_finished) return;
            try
            {
                if (!current())
                {
                    cancel();
                    Finish(default, false);
                    return;
                }
                var n = Interlocked.Read(ref _matched);
                if (n >= 0) _state.Text = $"正在比對…　已核對 {n:N0} 個位元組";
            }
            catch (Exception error)
            {
                cancel();
                EndSession();
                Program.Reports?.Report(DiagnosticStage.Comparing, error);
            }
        };
        Opened += (_, _) => { if (!_finished) _timer.Start(); };
        Closed += (_, _) =>
        {
            _timer.Stop();
            if (!_finished) cancel();
            _finished = true;
        };

        void ShowFile(string id, (FileEntry File, string Folder) target, bool first)
        {
            var file = target.File;
            var name = SafeNames.Shown(file.Name);
            var folder = SafeNames.Shown(target.Folder);
            var label = Label(id, name, SafeNames.IsDisguised(file.Name) ? Palette.Warning : Palette.Ink, true);
            label.FontFamily = Look.FaceOf(name).FontFamily;
            var path = Label(id + "Folder", folder, Palette.Quiet);
            path.FontFamily = Look.FaceOf(folder).FontFamily;
            Body.Children.AddRange([Label(id + "Size", $"{ComparisonText.Side(first, stacked)}　{file.Size:N0} 位元組",
                Palette.Quiet), label, path]);
        }
    }

    internal void EndSession()
    {
        _finished = true;
        _timer.Stop();
        if (IsVisible) Close();
    }

    public void Report(long value) => Interlocked.Exchange(ref _matched, value);

    public void Finish(ComparisonResult result, bool current)
    {
        if (_finished) return;
        _finished = true;
        _timer.Stop();
        _close.Content = "關閉";
        var text = current ? ComparisonText.Describe(result, _left, _right) : ComparisonText.Changed;
        _state.Text = text;
        var unknown = text is ComparisonText.Unknown or ComparisonText.Changed;
        _state.Foreground = unknown ? Palette.Warning : Palette.Ink;
        _hint.Text = unknown ? "請確認檔案仍在原處且未被占用，再按 Ctrl+R 重新讀取清單。"
            : result.Kind == ComparisonKind.Different && result.FirstDifference == Math.Min(_left, _right)
                ? "較短的檔案在這個位置之前已經結束。" : "按 Esc 回到檔案清單。";
    }
}

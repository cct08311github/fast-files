using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>The box at the top: a path goes there, other text finds names below the current folder.</summary>
internal sealed class CommandBox : Panel
{
    private const int MostResults = 200;
    private readonly MainWindow _window;
    private readonly TextBox _text = new() { PlaceholderText = "輸入路徑前往，或輸入檔名在目前資料夾底下找（Ctrl K）", FontSize = 14, Height = 34, MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ListBox _results = new() { MaxHeight = 420, FontSize = 13 };
    private readonly TextBlock _state = new() { FontSize = 12, Margin = new Thickness(12, 8) };
    private readonly Border _panel = new() { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
    private readonly Popup _popup;
    private CancellationTokenSource _stop = new();
    private NameIndex? _index;
    private string _indexed = "";

    public CommandBox(MainWindow window)
    {
        _window = window;
        Width = 640;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        var stack = new DockPanel();
        DockPanel.SetDock(_state, Dock.Top);
        stack.Children.AddRange([_state, _results]);
        _panel.Child = stack;
        _popup = new Popup { PlacementTarget = _text, Placement = PlacementMode.Bottom, Child = _panel, IsLightDismissEnabled = false };
        Children.AddRange([_text, _popup]);
        _panel.Width = 640;
        _text.TextChanged += (_, _) => _ = Search();
        _text.AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        _text.LostFocus += (_, _) => { if (!_results.IsPointerOver) Close(false); };
        _results.Tapped += (_, _) => Choose();
    }

    private sealed record Result(string Path, string Shown)
    {
        public override string ToString() => Shown;
    }

    public void UseLook(Look look) => (_panel.Background, _panel.BorderBrush, _state.Foreground) = (look.Pane, look.Line, look.Muted);

    public void Open()
    {
        _text.Focus();
        _text.SelectAll();
    }

    private void Close(bool back)
    {
        _stop.Cancel();
        _popup.IsOpen = false;
        if (!back) return;
        _text.Text = "";
        _window.ActivePane.Filter.Focus();
    }

    private void Keys(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed) return;
        var count = _results.ItemCount;
        e.Handled = true;
        if (e.Key == Key.Escape) Close(true);
        else if (e.Key == Key.Enter) Choose();
        else if (e.Key == Key.Down && count > 0) Select(_results.SelectedIndex + 1);
        else if (e.Key == Key.Up && count > 0) Select(_results.SelectedIndex - 1);
        else e.Handled = false;

        void Select(int row)
        {
            _results.SelectedIndex = Math.Clamp(row, 0, count - 1);
            _results.ScrollIntoView(_results.SelectedIndex);
        }
    }

    private static bool IsPath(string text) => Path.IsPathFullyQualified(text) || OperatingSystem.IsWindows() && text.Length == 2 && text[1] == ':';

    private void Choose()
    {
        var text = (_text.Text ?? "").Trim().Trim('"');
        if (IsPath(text)) _window.GoTo(Path.GetFullPath(text.Length == 2 ? text + "\\" : text));
        else if (_results.SelectedItem is Result result && Path.GetDirectoryName(result.Path) is { } folder) _window.GoTo(folder, Path.GetFileName(result.Path));
        else return;
        Close(true);
    }

    private async Task Search()
    {
        _stop.Cancel();
        _stop = new CancellationTokenSource();
        var stop = _stop.Token;
        var text = (_text.Text ?? "").Trim();
        var root = _window.ActivePane.Folder;
        if (text.Length == 0 || IsPath(text) || text.StartsWith('\\')) { _popup.IsOpen = false; return; }
        _popup.IsOpen = true;
        if (IsOnServer(root))
        {
            // Reading everything below a folder loads a server, so that needs a setting and a word with the IT people first.
            _results.ItemsSource = null;
            _state.Text = "試作版只在本機磁碟找檔案，不掃描伺服器。";
            return;
        }
        try
        {
            if (_index is null || _indexed != root)
            {
                _results.ItemsSource = null;
                _state.Text = "正在讀取這個資料夾底下的檔名";
                var shown = Environment.TickCount64;
                var built = await Task.Run(() => NameIndex.Build(root, count =>
                {
                    if (Environment.TickCount64 - shown < 200) return;
                    shown = Environment.TickCount64;
                    Dispatcher.UIThread.Post(() => { if (!stop.IsCancellationRequested) _state.Text = $"正在讀取檔名，已讀 {count:N0} 個"; });
                }, stop), stop);
                (_index, _indexed) = (built, root);
            }
            var index = _index;
            var (count, results) = await Task.Run(() =>
            {
                var found = index.Search(new NameFilter(text));
                return (found.Length, found.Take(MostResults).Select(index.PathOf).Select(p => new Result(p, Path.GetRelativePath(root, p))).ToArray());
            }, stop);
            if (stop.IsCancellationRequested) return;
            _results.ItemsSource = results;
            _results.SelectedIndex = results.Length > 0 ? 0 : -1;
            _state.Text = $"在 {index.Count:N0} 個名稱中找到 {count:N0} 個" + (count > MostResults ? $"，顯示前 {MostResults} 個" : "")
                + (index.Skipped > 0 ? $"；有 {index.Skipped:N0} 個資料夾無法讀取" : "");
        }
        catch (OperationCanceledException) { }
    }

    private static bool IsOnServer(string folder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (folder.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        return Path.GetPathRoot(folder) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network;
    }
}

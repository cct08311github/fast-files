using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>A command as the list shows it. <see cref="Why"/> says why it cannot be used here, or is null.</summary>
internal sealed record CommandLine(string Id, string Name, string Group, string Key, string? Why);

/// <summary>The box at the top: a path goes there, other text finds names below the current folder.</summary>
internal sealed class CommandBox : Panel
{
    private const int MostResults = 200;
    private readonly MainWindow _window;
    private readonly TextBox _text = new() { PlaceholderText = "找檔案、資料夾或指令　　Ctrl K", FontSize = Tokens.Text, Height = Tokens.CommandHeight, MinHeight = Tokens.CommandHeight, Padding = new Thickness(Tokens.Gap, Tokens.Tight), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ListBox _results = new() { MaxHeight = Tokens.ListHeight, FontSize = Tokens.Text };
    private readonly TextBlock _state = new() { FontSize = Tokens.Small, Margin = new Thickness(Tokens.Gap) };
    private readonly Border _panel = new() { CornerRadius = new CornerRadius(Tokens.Radius), BorderThickness = new Thickness(Tokens.Hairline) };
    private readonly Popup _popup;
    private CancellationTokenSource _stop = new();
    private Task<NameIndex>? _index;
    private CancellationTokenSource? _reading;
    private (PaneView Pane, int Visit)? _scope;
    private Result? _pressed;

    public CommandBox(MainWindow window)
    {
        _window = window;
        Width = Tokens.CommandWidth;
        VerticalAlignment = VerticalAlignment.Center;
        var stack = new DockPanel();
        DockPanel.SetDock(_state, Dock.Top);
        stack.Children.AddRange([_state, _results]);
        _panel.Child = stack;
        _popup = new Popup { PlacementTarget = _text, Placement = PlacementMode.Bottom, Child = _panel, IsLightDismissEnabled = false };
        Children.AddRange([_text, _popup]);
        // Also when it closes by itself.
        _popup.Closed += (_, _) => Forget();
        _panel.Width = Tokens.ListWidth;
        _results.ItemTemplate = new FuncDataTemplate<Result>((result, _) => Row(result), supportsRecycling: false);
        _results.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters = { new Setter(ListBoxItem.PaddingProperty, new Thickness(Tokens.Gap, Tokens.Tight)), new Setter(MinHeightProperty, Tokens.RoomyRow) },
        });
        _text.TextChanged += (_, _) => _ = Search();
        _text.AddHandler(KeyDownEvent, Keys, RoutingStrategies.Tunnel);
        _text.LostFocus += (_, _) => { if (!_results.IsPointerOver) Close(false); };
        _results.ItemsSource = _shown;
        // The item control can show a different row by the time the button is released.
        static Result? At(object? source) => (source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext as Result;
        _results.AddHandler(PointerPressedEvent, (_, e) => _pressed = At(e.Source), RoutingStrategies.Tunnel);
        _results.Tapped += (_, e) =>
        {
            // Only a tap on a row: the scroll bar belongs to the list too and must run nothing.
            var pressed = _pressed;
            _pressed = null;
            if (!_rows.TryPick(pressed, At(e.Source))) return;
            _results.SelectedIndex = _rows.Selected;
            Choose();
        };
        Avalonia.Automation.AutomationProperties.SetName(_text, "路徑、檔名或指令");
        Avalonia.Automation.AutomationProperties.SetName(_results, "搜尋結果");
    }

    // The rows, and what the control shows of them: it only ever gets more at its end, or all anew.
    private readonly SearchRows<Result> _rows = new(r => r.Command is { } c ? c.Id : "\0" + r.Path, r => r.Command is null);
    private readonly AvaloniaList<Result> _shown = [];

    private sealed record Result(string Path, string Shown, CommandLine? Command = null, bool First = false, bool IsFolder = false)
    {
        public override string ToString() => Shown;
    }

    private Look _look = Look.For(null);

    /// <summary>A file is its path; a command is its group (said once), its name and its key.</summary>
    private Control Row(Result? result)
    {
        static TextBlock Text(string text, IBrush brush, double size) =>
            new() { Text = text, FontSize = size, Foreground = brush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        if (result?.Command is not { } command)
        {
            var file = Text(result?.Shown ?? "", _look.Ink, Tokens.Text);
            file.TextTrimming = TextTrimming.PrefixCharacterEllipsis;
            file.FontFamily = Look.FaceOf(result?.Shown ?? "").FontFamily;
            return file;
        }
        var row = new Grid { ColumnDefinitions = [new(new GridLength(Tokens.CommandGroup)), new(GridLength.Star), new(GridLength.Auto)] };
        var name = Text(command.Why is null ? command.Name : $"{command.Name}　{command.Why}", command.Why is null ? _look.Ink : _look.Quiet, Tokens.Text);
        var key = Text(command.Key, _look.Quiet, Tokens.Small);
        Grid.SetColumn(name, 1);
        Grid.SetColumn(key, 2);
        row.Children.AddRange([Text(result.First ? command.Group : "", _look.Quiet, Tokens.Small), name, key]);
        return row;
    }

    private Result[] CommandResults(string text)
    {
        var group = "";
        return [.. _window.CommandsMatching(text).Select(c =>
        {
            var first = c.Group != group;
            group = c.Group;
            return new Result("", $"指令　{c.Group}：{c.Name}{(c.Key.Length > 0 ? $"　〔{c.Key}〕" : "")}", c, first);
        })];
    }

    public void UseLook(Look look)
    {
        _look = look;
        (_panel.Background, _panel.BorderBrush, _state.Foreground) = (look.Sheet, look.Quiet, look.Quiet);
        look.Dress(_text, framed: true);
    }

    public void Open()
    {
        // A complete name or path is itself an instruction, even without a picked row.
        _text.Text = "";
        _text.Focus();
        Hide();
        _ = Search();
    }

    /// <summary>Closes the list and forgets the names below the folder, which would be old later.</summary>
    public void Reset() => Close(false);

    private void Close(bool back)
    {
        _stop.Cancel();
        Hide();
        // The keyboard leaves first, so that clearing the text does not offer the commands again.
        if (back) _window.ActivePane.Filter.Focus();
        _text.Text = "";
    }

    /// <summary>Every way of closing the list comes here.</summary>
    private void Hide()
    {
        _popup.IsOpen = false;
        Forget();
    }

    private void Forget()
    {
        _pressed = null;
        // Reuse the index while typing, but never across searches: files may have changed in any subfolder.
        _reading?.Cancel();
        _reading = null;
        _index = null;
        _scope = null;
        _rows.Clear();
        _shown.Clear();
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
            _rows.Pick(row);
            _results.SelectedIndex = _rows.Selected;
            _results.ScrollIntoView(_results.SelectedIndex);
        }
    }

    private static bool IsPath(string text) => Path.IsPathFullyQualified(text) || OperatingSystem.IsWindows() && text.Length == 2 && text[1] == ':';

    // A path is often pasted with quotes around it.
    private static string Typed(string? text) => (text ?? "").Trim().Trim('"');

    /// <summary>
    /// A path is gone to. A file is the one marked in the list of results for what is typed now. A command runs only
    /// when it was picked with the arrows or the mouse, or its whole name was typed: it must never run by surprise.
    /// </summary>
    private void Choose()
    {
        if (_popup.IsOpen && _scope != (_window.ActivePane, _window.ActivePane.Visit)) { Close(true); return; }
        var text = Typed(_text.Text);
        if (IsPath(text))
        {
            _window.GoTo(Path.GetFullPath(text.Length == 2 ? text + "\\" : text));
            Close(true);
            return;
        }
        var chosen = _rows.Choose(_popup.IsOpen, (_text.Text ?? "").Trim(), () => CommandResults(text),
            r => r.Command is { } c && c.Name.Equals(text, StringComparison.OrdinalIgnoreCase));
        if (chosen?.Command is { } command)
        {
            Close(true);
            _window.Do(command.Id);
        }
        else if (chosen is not null && Path.GetDirectoryName(chosen.Path) is { } folder)
        {
            _window.GoTo(folder, Path.GetFileName(chosen.Path), chosen.IsFolder);
            Close(true);
        }
    }

    /// <summary>Puts what was found into the list; see <see cref="SearchRows{T}"/>.</summary>
    private void Offer(string text, Result[] results)
    {
        var (replaced, added) = _rows.Offer(text, results, (int)(Tokens.ListHeight / Tokens.RoomyRow) - 1);
        if (replaced) _shown.Clear();
        _shown.AddRange(added);
        _results.SelectedIndex = _rows.Selected;
    }

    private async Task Search()
    {
        _stop.Cancel();
        _stop = new CancellationTokenSource();
        var stop = _stop.Token;
        var text = (_text.Text ?? "").Trim();
        var pane = _window.ActivePane;
        var (root, visit) = (pane.Folder, pane.Visit);
        bool Stale() => stop.IsCancellationRequested || !_popup.IsOpen || _window.ActivePane != pane || pane.Visit != visit;
        var path = Typed(text);
        if (IsPath(path) || path.StartsWith('\\') || !_text.IsFocused) { Hide(); return; }
        if (_scope != (pane, visit)) Forget();
        _scope = (pane, visit);
        _popup.IsOpen = true;
        var commands = CommandResults(text);
        // Reading everything below a folder loads a server, so that needs a setting and a word with the IT people first.
        var server = text.Length > 0 && root.Length > 0 && Program.IsOnServer(root);
        if (text.Length == 0 || root.Length == 0 || server)
        {
            Offer(text, commands);
            _state.Text = server ? "試作版只在本機磁碟找檔案，不掃描伺服器。" : "輸入路徑前往、檔名在目前資料夾底下找，或選一個指令";
            return;
        }
        try
        {
            // One reading of the folder serves every key typed meanwhile; only Forget stops it.
            if (_index is null || _index.IsFaulted)
            {
                var reading = _reading = new CancellationTokenSource();
                var token = reading.Token;
                var shown = Environment.TickCount64;
                _index = Task.Run(() => NameIndex.Build(root, count =>
                {
                    if (Environment.TickCount64 - shown < 200) return;
                    shown = Environment.TickCount64;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_reading == reading && _index is { IsCompleted: false } && (_text.Text ?? "").Trim().Length > 0)
                            _state.Text = $"正在讀取檔名，已讀 {count:N0} 個";
                    });
                }, token), token);
                _ = _index.ContinueWith(t =>
                {
                    if (t.IsCompletedSuccessfully && t.Result.Skipped > 0) Program.Reports?.Report(DiagnosticStage.Search);
                    _ = t.Exception;
                }, TaskScheduler.Default);
            }
            if (!_index.IsCompleted)
            {
                Offer(text, commands);
                _state.Text = "正在讀取這個資料夾底下的檔名";
            }
            var index = await _index.WaitAsync(stop);
            if (Stale()) return;
            var (count, results) = await Task.Run(() =>
            {
                var found = index.Search(new NameFilter(text), stop);
                return (found.Length, found.Take(MostResults).Select(i =>
                {
                    var path = index.PathOf(i);
                    return new Result(path, SafeNames.Shown(Path.GetRelativePath(root, path)), IsFolder: index.IsFolder(i));
                }).ToArray());
            }, stop);
            if (Stale()) return;
            // Files first: that is what this box was used for before it knew commands. Where the commands are shown
            // already, the files come behind them.
            Offer(text, [.. results, .. commands]);
            _state.Text = $"在 {index.Count:N0} 個名稱中找到 {count:N0} 個" + (count > MostResults ? $"，顯示前 {MostResults} 個" : "")
                + (index.Skipped > 0 ? $"；有 {index.Skipped:N0} 個資料夾無法讀取" : "");
        }
        catch (OperationCanceledException) { }
    }
}

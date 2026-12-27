using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// Finds files and content below a folder, beside the main window. It only reads; a result leads to its folder, and
/// nothing is done to files from here. What was typed and found lives only as long as this window.
/// </summary>
internal sealed class FindWindow : OperationWindow
{
    // Rows added in one turn of the timer, so that the window stays responsive with many results.
    private const int Batch = 500;

    /// <summary>One search. What it finds waits here for the timer, and cannot reach the list of a later one.</summary>
    private sealed class Search(string root, string? wanted, bool exact, bool subfolders)
        : IProgress<FileFinder.Found[]>, IProgress<FileFinder.Counts>
    {
        private readonly Lock _gate = new();
        private readonly Queue<FileFinder.Found> _waiting = new();
        private FileFinder.Counts _counts;

        public readonly string Root = root;
        public readonly string? Wanted = wanted;
        public readonly bool Exact = exact, Subfolders = subfolders;
        public readonly CancellationTokenSource Stop = new();
        // Only used on the thread of the window. Ended: the worker has returned, and Stop is disposed.
        public bool Stopping, Ended;
        public FileFinder.Result? Result;

        public FileFinder.Counts Counts { get { lock (_gate) return _counts; } }

        public void Report(FileFinder.Found[] value)
        {
            lock (_gate)
                foreach (var found in value) _waiting.Enqueue(found);
        }

        public void Report(FileFinder.Counts value)
        {
            lock (_gate) _counts = value;
        }

        public FileFinder.Found[] Take(out bool more)
        {
            lock (_gate)
            {
                var taken = new FileFinder.Found[Math.Min(Batch, _waiting.Count)];
                for (var i = 0; i < taken.Length; i++) taken[i] = _waiting.Dequeue();
                more = _waiting.Count > 0;
                return taken;
            }
        }
    }

    private readonly Func<FileFinder.Found, bool, string?> _go;
    private readonly Func<FileFinder.Found, Task<string>> _copy;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private readonly AvaloniaList<FileFinder.Found> _found = [];
    private readonly TextBlock _rootLine, _state, _detail;
    private readonly TextBox _names = Box("FindNames", "名稱包含"), _text = Box("FindText", "內容包含");
    private readonly CheckBox _subfolders = Check("FindSubfolders", "包含子資料夾"), _exact = Check("FindExact", "完全相同（分大小寫與繁簡）");
    private readonly ListBox _rows;
    private readonly Button _start, _goTo, _view;
    private string _root;
    // The search whose results are in the list.
    private Search? _search;
    private bool _closed;

    /// <param name="go">Goes to a result, and views it if asked; returns why not, or null.</param>
    /// <param name="copy">Copies the full path of a result; returns what to say.</param>
    /// <param name="again">The key that opened the window was pressed in it.</param>
    internal FindWindow(string root, Func<FileFinder.Found, bool, string?> go, Func<FileFinder.Found, Task<string>> copy, Action again)
        : base("搜尋檔案名稱與內容", Tokens.ResultWidth, Tokens.WindowHigh)
    {
        (_root, _go, _copy) = (root, go, copy);
        AutomationProperties.SetAutomationId(this, "FindWindow");
        _rootLine = Label("FindRoot", "", Palette.Ink, true);
        _state = Label("FindState", "", Palette.Ink);
        AutomationProperties.SetLiveSetting(_state, AutomationLiveSetting.Polite);
        _detail = Label("FindDetail", "", Palette.Ink);
        // With this a pasted line break stays and is refused in words, instead of the rest being dropped unsaid.
        (_text.AcceptsReturn, _text.MaxLines) = (true, 1);
        _subfolders.IsChecked = true;
        _start = Press("FindStart", "開始搜尋", () => { if (Searching) StopSearch(); else Start(); });
        _start.Margin = default;
        _rows = new ListBox
        {
            Height = Tokens.RoomyRow * 7, ItemsSource = _found, AutoScrollToSelectedItem = false,
            // Only rows in sight get a control and words.
            ItemTemplate = new FuncDataTemplate<FileFinder.Found>((found, _) =>
            {
                var line = found is null || _search is null ? "" : FindText.Line(found, _search.Root);
                return new TextBlock { Text = line, FontFamily = Look.FaceOf(line).FontFamily, TextTrimming = TextTrimming.CharacterEllipsis };
            }, supportsRecycling: false),
        };
        AutomationProperties.SetAutomationId(_rows, "FindRows");
        AutomationProperties.SetName(_rows, "搜尋結果");
        _rows.ContainerPrepared += (_, e) =>
        {
            if (_search is { } search && (uint)e.Index < (uint)_found.Count)
                AutomationProperties.SetName(e.Container, FindText.Line(_found[e.Index], search.Root));
        };
        _rows.SelectionChanged += (_, _) => Display();
        _goTo = Press("FindGo", "前往所在位置", () => Go(view: false));
        _view = Press("FindView", "檢視", () => Go(view: true));
        var options = new WrapPanel { ItemSpacing = Tokens.Wide, Children = { _subfolders, _exact } };
        Body.Children.AddRange([_rootLine, _names, _text, options, _start, _state, _rows, _detail]);
        Actions(_view, _goTo);
        ShowRoot();
        Display();
        // After Actions, which gives the keyboard to a button.
        Opened += (_, _) => _names.Focus();
        _timer.Tick += (_, _) => Present();
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            Stop();
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            // The input method uses these keys itself while it composes a word.
            if (e.Key == Key.ImeProcessed) return;
            e.Handled = true;
            var inRows = _rows.IsKeyboardFocusWithin;
            if (e.Key == Key.Escape) { if (Searching && !_search!.Stopping) StopSearch(); else Close(); }
            else if (e.Key == Key.F7 && e.KeyModifiers == KeyModifiers.Alt) again();
            else if (e.Key == Key.Enter && (_names.IsFocused || _text.IsFocused)) { if (!Searching) Start(); }
            else if (e.Key == Key.Enter && inRows) Go(view: false);
            else if (e.Key == Key.F3 && e.KeyModifiers == KeyModifiers.None && inRows) Go(view: true);
            else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && inRows) _ = Copy();
            else e.Handled = false;
        }, RoutingStrategies.Tunnel);
    }

    private static TextBox Box(string id, string name)
    {
        var box = new TextBox { PlaceholderText = name };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, name);
        return box;
    }

    private static CheckBox Check(string id, string text)
    {
        var check = new CheckBox { Content = text };
        AutomationProperties.SetAutomationId(check, id);
        return check;
    }

    private bool Searching => _search is { Ended: false };

    private FileFinder.Found? Current => _rows.SelectedItem as FileFinder.Found;

    /// <summary>Another start folder for the next search. A search that runs keeps its own.</summary>
    internal void Retarget(string root)
    {
        if (Searching) return;
        _root = root;
        ShowRoot();
    }

    /// <summary>Asks the worker to end. It is disposed of only after it has.</summary>
    internal void Stop()
    {
        if (_search is not { Ended: false, Stopping: false } search) return;
        search.Stopping = true;
        search.Stop.Cancel();
    }

    private void StopSearch()
    {
        Stop();
        _start.IsEnabled = false;
        _state.Text = "正在停止";
    }

    private void ShowRoot()
    {
        var shown = FolderDifferences.Shown(_root);
        _rootLine.Text = "起點　" + shown;
        _rootLine.FontFamily = Look.FaceOf(shown).FontFamily;
    }

    private void Say(string text, bool warning)
    {
        _state.Text = text;
        _state.Foreground = warning ? Palette.Warning : Palette.Ink;
    }

    private void Start()
    {
        var (root, names, content) = (_root, _names.Text ?? "", _text.Text ?? "");
        var local = content.Length == 0 || PreviewFile.LocalPath(root) && !Program.IsOnServer(root);
        if (FindText.Refusal(names, content, local) is { } refusal)
        {
            Say(refusal, true);
            return;
        }
        var exact = _exact.IsChecked == true;
        var search = new Search(root, content.Length > 0 ? content : null, exact, _subfolders.IsChecked == true);
        var query = new FileFinder.FindQuery(names, content.Length > 0 ? TextQuery.Create(content, exact) : null, search.Subfolders);
        _search = search;
        _found.Clear();
        _start.Content = "停止";
        Say(FindText.Progress(0, default), false);
        Display();
        _timer.Start();
        _ = Run(search, query);
    }

    private async Task Run(Search search, FileFinder.FindQuery query)
    {
        var stop = search.Stop.Token;
        try
        {
            // A thread of its own: the read changes its placeholder mode, and a disk can hold it for long.
            search.Result = await Task.Factory.StartNew(() => FileFinder.Find(search.Root, query,
                new SortOrder(SortColumn.Name, false), search, search, stop), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Exception error) { Program.Reports?.Report(DiagnosticStage.Search, error); }
        finally
        {
            search.Ended = true;
            search.Stop.Dispose();
        }
        if (!_closed && _search == search) Present();
    }

    // Appends in the order found. Nothing is sorted again, so the selection and the scroll position stay.
    private void Present()
    {
        if (_closed || _search is not { } search) return;
        // Read first: once the worker has ended, everything it found is waiting.
        var ended = search.Ended;
        var rows = search.Take(out var more);
        if (rows.Length > 0) _found.AddRange(rows);
        if (!ended)
        {
            if (!search.Stopping) Say(FindText.Progress(_found.Count, search.Counts), false);
            return;
        }
        _start.Content = "開始搜尋";
        _start.IsEnabled = true;
        if (more) return;
        _timer.Stop();
        if (search.Result is { } result)
            Say(FindText.Done(result, _found.Count, search.Subfolders), result.Status != FileFinder.State.Complete);
        else Say("搜尋中斷，結果不完整。", true);
    }

    private void Display()
    {
        var current = Current;
        _goTo.IsEnabled = current is not null;
        _view.IsEnabled = current is { Entry.IsFolder: false };
        _detail.Inlines ??= [];
        _detail.Inlines.Clear();
        if (current is null || _search is not { } search) return;
        var (text, start, length) = FindText.Detail(current, search.Wanted, search.Exact);
        _detail.FontFamily = Look.FaceOf(text).FontFamily;
        if (length == 0) _detail.Inlines.Add(new Run(text));
        else
            _detail.Inlines.AddRange([new Run(text[..start]),
                new Run(text.Substring(start, length)) { FontWeight = FontWeight.Bold, TextDecorations = TextDecorations.Underline },
                new Run(text[(start + length)..])]);
    }

    private void Go(bool view)
    {
        if (Current is not { } found || view && found.Entry.IsFolder) return;
        if (_go(found, view) is { } why) Say(why, true);
    }

    private async Task Copy()
    {
        if (Current is not { } found) return;
        var said = await _copy(found);
        if (!_closed) Say(said, false);
    }
}

using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Finds files and content below a folder. What was typed lives only as long as this window.</summary>
internal sealed class FindWindow : SideWindow
{
    // Rows added in one turn of the timer, so that the window stays responsive with many results.
    private const int Batch = 500;

    /// <summary>One search. What it finds waits here for the timer, and cannot reach the list of a later one.</summary>
    private sealed class Search(string root, string? wanted, bool exact, bool subfolders)
        : Job, IProgress<FileFinder.Found[]>, IProgress<FileFinder.Counts>
    {
        private readonly Lock _gate = new();
        private readonly Queue<FileFinder.Found> _waiting = new();
        private FileFinder.Counts _counts;

        public readonly string Root = root;
        public readonly string? Wanted = wanted;
        public readonly bool Exact = exact, Subfolders = subfolders;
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

    private readonly Action _again;
    private readonly AvaloniaList<FileFinder.Found> _found = [];
    private readonly TextBox _names = Box("FindNames", "名稱包含"), _text = Box("FindText", "內容包含");
    private readonly CheckBox _subfolders = Check("FindSubfolders", "包含子資料夾"), _exact = Check("FindExact", "完全相同（分大小寫與繁簡）");

    /// <param name="again">The key that opened the window was pressed in it.</param>
    internal FindWindow(string root, Func<FileFinder.Found, bool, string?> go, Func<FileFinder.Found, Task<(string Said, bool Failed)>> copy,
        Action again)
        : base("Find", "搜尋檔案名稱與內容", "開始搜尋", root, go, copy)
    {
        _again = again;
        // With this a pasted line break stays and is refused in words, instead of the rest being dropped unsaid.
        (_text.AcceptsReturn, _text.MaxLines) = (true, 1);
        _subfolders.IsChecked = true;
        Rows.ItemsSource = _found;
        // Only rows in sight get a control and words.
        Rows.ItemTemplate = new FuncDataTemplate<FileFinder.Found>((found, _) =>
        {
            var line = found is null || Latest is not Search search ? "" : FindText.Line(found, search.Root);
            return new TextBlock { Text = line, FontFamily = Look.FaceOf(line).FontFamily, TextTrimming = TextTrimming.CharacterEllipsis };
        }, supportsRecycling: false);
        Rows.ContainerPrepared += (_, e) =>
        {
            if (Latest is Search search && (uint)e.Index < (uint)_found.Count)
                AutomationProperties.SetName(e.Container, FindText.Line(_found[e.Index], search.Root));
        };
        var options = new WrapPanel { ItemSpacing = Tokens.Wide, Children = { _subfolders, _exact } };
        Lay(_names, _text, options);
        // After Actions, which gives the keyboard to a button.
        Opened += (_, _) => _names.Focus();
    }

    private static TextBox Box(string id, string name)
    {
        var box = new TextBox { PlaceholderText = name };
        AutomationProperties.SetAutomationId(box, id);
        AutomationProperties.SetName(box, name);
        return box;
    }

    protected override FileFinder.Found? Current => Rows.SelectedItem as FileFinder.Found;

    protected override bool OwnKey(KeyEventArgs e)
    {
        if (e.Key == Key.F7 && e.KeyModifiers == KeyModifiers.Alt) _again();
        else if (e.Key == Key.Enter && (_names.IsFocused || _text.IsFocused)) { if (!Running) Start(); }
        else return false;
        return true;
    }

    protected override void Start()
    {
        var (root, names, content) = (Root, _names.Text ?? "", _text.Text ?? "");
        var local = content.Length == 0 || PreviewFile.LocalPath(root) && !Program.IsOnServer(root);
        if (FindText.Refusal(names, content, local) is { } refusal)
        {
            Say(refusal, true);
            return;
        }
        var exact = _exact.IsChecked == true;
        var search = new Search(root, content.Length > 0 ? content : null, exact, _subfolders.IsChecked == true);
        var query = new FileFinder.FindQuery(names, content.Length > 0 ? TextQuery.Create(content, exact) : null, search.Subfolders);
        _found.Clear();
        Say(FindText.Progress(0, default), false);
        Begin(search, stop => search.Result = FileFinder.Find(search.Root, query,
            new SortOrder(SortColumn.Name, false), search, search, stop));
    }

    // Appends in the order found. Nothing is sorted again, so the selection and the scroll position stay.
    protected override void Present()
    {
        if (IsGone || Latest is not Search search) return;
        // Read first: once the worker has ended, everything it found is waiting.
        var ended = search.Ended;
        var rows = search.Take(out var more);
        if (rows.Length > 0) _found.AddRange(rows);
        if (!ended)
        {
            if (!search.Stopping) Say(FindText.Progress(_found.Count, search.Counts), false);
            return;
        }
        Finished();
        if (more)
        {
            // The worker has ended, so the words of the search must not stay.
            Say(FindText.Listing, false);
            return;
        }
        Timer.Stop();
        if (search.Result is { } result)
            Say(FindText.Done(result, _found.Count, search.Subfolders), result.Status != FileFinder.State.Complete);
        else Say("搜尋中斷，結果不完整。", true);
    }

    protected override void Describe()
    {
        if (Current is not { } current || Latest is not Search search) return;
        var (text, start, length) = FindText.Detail(current, search.Wanted, search.Exact);
        Detail.FontFamily = Look.FaceOf(text).FontFamily;
        if (length == 0) Detail.Inlines!.Add(new Run(text));
        else
            Detail.Inlines!.AddRange([new Run(text[..start]),
                new Run(text.Substring(start, length)) { FontWeight = FontWeight.Bold, TextDecorations = TextDecorations.Underline },
                new Run(text[(start + length)..])]);
    }
}

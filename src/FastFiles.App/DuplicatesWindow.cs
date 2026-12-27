using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Lists the files of equal content below a folder. It offers nothing that removes or chooses a file.</summary>
internal sealed class DuplicatesWindow : SideWindow
{
    private sealed class Search(string root, bool subfolders) : Job, IProgress<DuplicateFiles.Progress>
    {
        private readonly Lock _gate = new();
        private DuplicateFiles.Progress _progress;

        public readonly string Root = root;
        public readonly bool Subfolders = subfolders;
        // Written by the worker before it returns.
        public DuplicateFiles.Result? Result;
        public List<DuplicatesText.Row>? Found;

        public DuplicateFiles.Progress Progress { get { lock (_gate) return _progress; } }

        public void Report(DuplicateFiles.Progress value)
        {
            lock (_gate) _progress = value;
        }
    }

    private readonly AvaloniaList<DuplicatesText.Row> _rows = [];
    private readonly CheckBox _subfolders = Check("DuplicatesSubfolders", "包含子資料夾");

    internal DuplicatesWindow(string root, Func<FileFinder.Found, bool, string?> go,
        Func<FileFinder.Found, Task<(string Said, bool Failed)>> copy)
        : base("Duplicates", "找重複檔案", "開始尋找", root, go, copy)
    {
        _subfolders.IsChecked = true;
        Rows.ItemsSource = _rows;
        // Only rows in sight get a control and words.
        Rows.ItemTemplate = new FuncDataTemplate<DuplicatesText.Row>((row, _) =>
        {
            var line = Line(row);
            return new TextBlock
            {
                Text = line, FontFamily = Look.FaceOf(line).FontFamily, TextTrimming = TextTrimming.CharacterEllipsis,
                FontWeight = row is { File: null } ? FontWeight.SemiBold : FontWeight.Normal,
            };
        }, supportsRecycling: false);
        Rows.ContainerPrepared += (_, e) =>
        {
            if ((uint)e.Index < (uint)_rows.Count) AutomationProperties.SetName(e.Container, Line(_rows[e.Index]));
        };
        Lay(Label("DuplicatesNotice", DuplicatesText.Notice, Palette.Quiet), _subfolders);
        // After Actions, which gives the keyboard to a button that is not yet usable.
        Opened += (_, _) => StartButton.Focus();
    }

    private string Line(DuplicatesText.Row? row) =>
        row is null || Latest is not Search search ? "" : DuplicatesText.Line(row, search.Root);

    // A heading stands for no one file.
    protected override FileFinder.Found? Current => (Rows.SelectedItem as DuplicatesText.Row)?.File;

    protected override void Start()
    {
        var root = Root;
        if (!PreviewFile.LocalPath(root) || Program.IsOnServer(root))
        {
            Say(DuplicatesText.LocalOnly, true);
            return;
        }
        var search = new Search(root, _subfolders.IsChecked == true);
        _rows.Clear();
        Say(DuplicatesText.Progress(default), false);
        Begin(search, stop =>
        {
            var result = DuplicateFiles.Find(search.Root, search.Subfolders, search, stop);
            // Made here, so that the window only has to take them.
            search.Found = DuplicatesText.Rows(result);
            search.Result = result;
        });
    }

    // The list is filled once, at the end: groups are only known to be complete then.
    protected override void Present()
    {
        if (IsGone || Latest is not Search search) return;
        if (!search.Ended)
        {
            if (!search.Stopping) Say(DuplicatesText.Progress(search.Progress), false);
            return;
        }
        Finished();
        Timer.Stop();
        if (search.Result is { } result && search.Found is { } rows)
        {
            _rows.AddRange(rows);
            Say(DuplicatesText.Done(result, search.Subfolders), result.Status != DuplicateFiles.State.Complete);
        }
        else Say("尋找中斷，沒有結果。", true);
    }

    protected override void Describe()
    {
        if (Current is not { } current) return;
        var text = FindText.Detail(current, null, false).Text;
        Detail.FontFamily = Look.FaceOf(text).FontFamily;
        Detail.Inlines!.Add(new Run(text));
    }
}

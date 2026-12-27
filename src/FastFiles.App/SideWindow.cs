using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>
/// A window beside the main window that only reads: a worker looks below a folder, and a result leads to its folder.
/// Nothing is done to files from here. What was found lives only as long as the window.
/// </summary>
internal abstract class SideWindow : OperationWindow
{
    /// <summary>One run of the worker. Its owner keeps what it finds, apart from that of any later run.</summary>
    protected class Job
    {
        public readonly CancellationTokenSource Stop = new();
        // Only used on the thread of the window. Ended: the worker has returned, and Stop is disposed.
        public bool Stopping, Ended;
    }

    private readonly Func<FileFinder.Found, bool, string?> _go;
    private readonly Func<FileFinder.Found, Task<(string Said, bool Failed)>> _copy;
    private readonly string _startText;
    private readonly TextBlock _rootLine;
    private readonly Button _goTo, _view;
    protected readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
    protected readonly TextBlock State, Detail;
    protected readonly ListBox Rows;
    protected readonly Button StartButton;
    protected string Root;
    // The run whose results are in the list.
    protected Job? Latest;
    protected bool IsGone;

    /// <param name="id">The start of the automation names of the window and its parts.</param>
    /// <param name="go">Goes to a result, and views it if asked; returns why not, or null.</param>
    /// <param name="copy">Copies the full path of a result; returns what to say, and whether it failed.</param>
    protected SideWindow(string id, string title, string startText, string root,
        Func<FileFinder.Found, bool, string?> go, Func<FileFinder.Found, Task<(string Said, bool Failed)>> copy)
        : base(title, Tokens.ResultWidth, Tokens.WindowHigh)
    {
        (Root, _go, _copy, _startText) = (root, go, copy, startText);
        AutomationProperties.SetAutomationId(this, id + "Window");
        _rootLine = Label(id + "Root", "", Palette.Ink, true);
        State = Label(id + "State", "", Palette.Ink);
        AutomationProperties.SetLiveSetting(State, AutomationLiveSetting.Polite);
        Detail = Label(id + "Detail", "", Palette.Ink);
        StartButton = Press(id + "Start", startText, () => { if (Running) Halt(); else Start(); });
        StartButton.Margin = default;
        Rows = SevenRows();
        Rows.AutoScrollToSelectedItem = false;
        AutomationProperties.SetAutomationId(Rows, id + "Rows");
        AutomationProperties.SetName(Rows, "搜尋結果");
        Rows.SelectionChanged += (_, _) => Display();
        _goTo = Press(id + "Go", "前往所在位置", () => Go(view: false));
        _view = Press(id + "View", "檢視", () => Go(view: true));
    }

    /// <summary>Call at the end of the constructor, with the controls that stand between the start folder and the state.</summary>
    protected void Lay(params ReadOnlySpan<Control> options)
    {
        Body.Children.Add(_rootLine);
        Body.Children.AddRange(options.ToArray());
        Body.Children.AddRange([StartButton, State, Rows, Detail]);
        Actions(_view, _goTo);
        ShowRoot();
        Display();
        Timer.Tick += (_, _) => Present();
        Closed += (_, _) =>
        {
            IsGone = true;
            Timer.Stop();
            Stop();
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            // The input method uses these keys itself while it composes a word.
            if (e.Key == Key.ImeProcessed) return;
            e.Handled = true;
            var inRows = Rows.IsKeyboardFocusWithin;
            if (e.Key == Key.Escape) { if (Running && !Latest!.Stopping) Halt(); else Close(); }
            else if (OwnKey(e)) { }
            else if (e.Key == Key.Enter && inRows) Go(view: false);
            else if (e.Key == Key.F3 && e.KeyModifiers == KeyModifiers.None && inRows) Go(view: true);
            else if (e.Key == Key.C && e.KeyModifiers == KeyModifiers.Control && inRows) _ = Copy();
            else e.Handled = false;
        }, RoutingStrategies.Tunnel);
    }

    protected static CheckBox Check(string id, string text)
    {
        var check = new CheckBox { Content = text };
        AutomationProperties.SetAutomationId(check, id);
        return check;
    }

    /// <summary>The result that is selected, or null when nothing that can be gone to is.</summary>
    protected abstract FileFinder.Found? Current { get; }

    /// <summary>Starts a new run from Root.</summary>
    protected abstract void Start();

    /// <summary>Shows what the latest run has so far, or its end. Called by the timer and when a worker returns.</summary>
    protected abstract void Present();

    /// <summary>Writes into Detail what is known of the selection.</summary>
    protected abstract void Describe();

    /// <summary>Keys of this window only; returns whether the key was used.</summary>
    protected virtual bool OwnKey(KeyEventArgs e) => false;

    protected bool Running => Latest is { Ended: false };

    /// <summary>Ends when the worker of the latest run has returned, also after the window has closed. Never faults.</summary>
    internal Task Idle { get; private set; } = Task.CompletedTask;

    /// <summary>Another start folder for the next run. A run keeps its own.</summary>
    internal void Retarget(string root)
    {
        if (Running) return;
        Root = root;
        ShowRoot();
    }

    /// <summary>Asks the worker to end. It is disposed of only after it has.</summary>
    internal void Stop()
    {
        if (Latest is not { Ended: false, Stopping: false } job) return;
        job.Stopping = true;
        job.Stop.Cancel();
    }

    private void Halt()
    {
        Stop();
        StartButton.IsEnabled = false;
        State.Text = "正在停止";
    }

    private void ShowRoot()
    {
        var shown = FolderDifferences.Shown(Root);
        _rootLine.Text = "起點　" + shown;
        _rootLine.FontFamily = Look.FaceOf(shown).FontFamily;
    }

    protected void Say(string text, bool warning)
    {
        State.Text = text;
        State.Foreground = warning ? Palette.Warning : Palette.Ink;
    }

    /// <summary>Makes job the latest one and runs its work beside the window.</summary>
    protected void Begin(Job job, Action<CancellationToken> work)
    {
        Latest = job;
        StartButton.Content = "停止";
        Display();
        Timer.Start();
        Idle = Run(job, work);
    }

    /// <summary>After Begin, when the worker has returned.</summary>
    protected void Finished()
    {
        StartButton.Content = _startText;
        StartButton.IsEnabled = true;
    }

    private async Task Run(Job job, Action<CancellationToken> work)
    {
        var stop = job.Stop.Token;
        try
        {
            // A thread of its own: the read changes its placeholder mode, and a disk can hold it for long.
            await Task.Factory.StartNew(() => work(stop), CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch (Exception error) { Program.Reports?.Report(DiagnosticStage.Search, error); }
        finally
        {
            job.Ended = true;
            job.Stop.Dispose();
        }
        try
        {
            if (!IsGone && Latest == job) Present();
        }
        catch (Exception error) { Program.Reports?.Report(DiagnosticStage.Search, error); }
    }

    protected void Display()
    {
        var current = Current;
        _goTo.IsEnabled = current is not null;
        _view.IsEnabled = current is { Entry.IsFolder: false };
        Detail.Inlines ??= [];
        Detail.Inlines.Clear();
        Describe();
    }

    private void Go(bool view)
    {
        if (Current is not { } found || view && found.Entry.IsFolder) return;
        if (_go(found, view) is { } why) Say(why, true);
    }

    private async Task Copy()
    {
        if (Current is not { } found) return;
        try
        {
            var (said, failed) = await _copy(found);
            if (!IsGone) Say(said, failed);
        }
        catch (Exception error)
        {
            Program.Reports?.Report(DiagnosticStage.Clipboard, error);
            if (!IsGone) Say("無法複製路徑，請再試一次。", true);
        }
    }
}

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FastFiles.Core;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    private PreviewPane? _preview;
    private bool _comparing;
    private PreviewRequests? _previewRequests;

    private bool PreviewAllowed() => !_closed && !_hidden && !_measuring && !_options.Measuring
        && _preview is not { Quick: false };

    private PreviewPane NewPreview(bool quick, Action close)
    {
        var view = new PreviewPane(_previewRequests ??= new PreviewRequests { Reports = Program.Reports }, quick,
            () => new PreviewSource(_active, _active.Visit, _active.Preview()), close);
        view.UseLook(Look.For(ActualThemeVariant));
        return view;
    }

    // One pane may be behind the preview. Keep its tabs, cursor and scroll position.
    private void FocusPane(PaneView pane)
    {
        pane.IsVisible = true;
        pane.Filter.Focus();
        PlaceQuick();
    }

    private void PlaceQuick()
    {
        if (_preview is not { Quick: true } quick) return;
        _active.IsVisible = true;
        Other.IsVisible = false;
        Grid.SetColumn(quick, Grid.GetColumn(Other));
        Grid.SetRow(quick, Grid.GetRow(Other));
    }

    private void ToggleQuick()
    {
        if (_preview is not null) { CloseQuick(); return; }
        if (!PreviewAllowed() || Program.Raised) return;
        _preview = NewPreview(true, CloseQuick);
        _panes.Children.Add(_preview);
        PlaceQuick();
        _preview.Update();
    }

    private void CloseQuick()
    {
        if (_preview is not { Quick: true }) return;
        EndPreview();
        if (!_hidden && !_closed) _active.Filter.Focus();
    }

    private void EndPreview()
    {
        var view = _preview;
        _preview = null;
        view?.Stop();
        if (view is { Quick: true })
        {
            _panes.Children.Remove(view);
            _left.IsVisible = _right.IsVisible = true;
        }
    }

    private bool ComparisonAllowed() => OperatingSystem.IsWindows() && PreviewAllowed()
        && _fileStop is null && !OwnedWindows.Any();

    private async Task CompareFiles()
    {
        if (!ComparisonAllowed() || Program.Raised) return;
        if (_comparing) { _active.Note = "上次比對仍在停止中，請稍後再試。"; return; }
        if (_preview is not null)
        {
            _active.Note = "請先按 Ctrl+Q 關閉快速預覽，再比對兩個窗格的檔案。";
            return;
        }

        var left = _left.Preview(comparing: true);
        var right = _right.Preview(comparing: true);
        if (left.Problem is not null || right.Problem is not null)
        {
            _active.Note = ComparisonText.Side(left.Problem is not null, _stacked) + "　" + (left.Problem ?? right.Problem);
            return;
        }
        var visits = (_left.Visit, _right.Visit);
        bool Current() => !_hidden && !_closed && IsVisible && _preview is null && _fileStop is null
            && !Program.Raised && _left.IsVisible && _right.IsVisible && _left.ReadyForFiles && _right.ReadyForFiles
            && visits == (_left.Visit, _right.Visit)
            && left == _left.Preview(comparing: true) && right == _right.Preview(comparing: true);
        if (!Current()) { _active.Note = PreviewFile.Changed; return; }

        _comparing = true;
        using var stop = new CancellationTokenSource();
        ComparisonWindow? view = null;
        try
        {
            view = new ComparisonWindow(left, right, _stacked, Current, stop.Cancel);
            // Returning the focus is tied to closing the dialog, never to a late worker response.
            view.Closed += (_, _) => { if (!_hidden && !_closed) _active.Filter.Focus(); };
            var shown = view.ShowDialog(this);
            if (!shown.IsCompleted && Current())
            {
                // Closing returns control immediately. Keep the slot until a blocked read has actually ended.
                ComparisonResult result;
                Exception? failure = null;
                // The read changes this worker's placeholder mode. Never return it to a shared pool.
                try
                {
                    result = await Task.Factory.StartNew(() => FileComparison.Compare(left, right, stop.Token, view),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                catch (Exception error) { failure = error; result = default; }
                if (!shown.IsCompleted && !stop.IsCancellationRequested)
                {
                    if (result.Kind == ComparisonKind.Unknown) Program.Reports?.Report(DiagnosticStage.Comparing, failure);
                    view.Finish(result, Current());
                }
            }
            else if (!shown.IsCompleted) view.Finish(default, false);
            await shown;
        }
        finally
        {
            // Even a fault while showing the result must disarm UI callbacks before disposing stop.
            try { view?.EndSession(); }
            finally { _comparing = false; }
        }
    }

    private async Task ViewFile()
    {
        if (!PreviewAllowed() || Program.Raised) return;
        if (_active.Preview().Problem is { } reason) { _active.Note = reason; return; }
        var resume = _preview is { Quick: true };
        CloseQuick();
        var window = new Window
        {
            Title = "位元組預覽 — FastFiles", FontFamily = Look.Font,
            Width = Math.Min(Tokens.PreviewWidth, Bounds.Width), Height = Math.Min(Tokens.PreviewHeight, Bounds.Height),
            MinWidth = Tokens.PreviewMinimum, MinHeight = Tokens.PreviewShort,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var view = NewPreview(false, window.Close);
        _preview = view;
        window.Content = view;
        window.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.G && e.KeyModifiers == KeyModifiers.Control) { e.Handled = true; view.Jump(); return; }
            if (e.KeyModifiers != KeyModifiers.None) return;
            if (e.Key == Key.Escape) { e.Handled = true; window.Close(); }
            else e.Handled = view.PageKey(e.Key);
        }, RoutingStrategies.Tunnel);
        // Take the choice with the key press, before the dialog's first layout can run other work.
        view.Update();
        window.Opened += (_, _) => view.Focus();
        window.Closed += (_, _) => { if (_preview == view) EndPreview(); };
        try { await window.ShowDialog(this); }
        finally
        {
            if (_preview == view) EndPreview();
            if (!_hidden && !_closed)
            {
                _active.Filter.Focus();
                if (resume && _preview is null) ToggleQuick();
            }
        }
    }
}

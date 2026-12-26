using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using FastFiles.Core;

namespace FastFiles.App;

internal sealed partial class MainWindow
{
    private PreviewPane? _preview;
    private PreviewRequests? _previewRequests;

    private bool PreviewAllowed() => !_closed && !_hidden && !_measuring && _options.BenchFile is null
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

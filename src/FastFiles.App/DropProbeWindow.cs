#if FASTFILES_MEASURE
using System.Runtime.Versioning;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>Only the separate Windows test executable. No file access, path arguments or clipboard.</summary>
[SupportedOSPlatform("windows")]
internal sealed class DropProbeWindow : Window
{
    private readonly Stream _pipe = Console.OpenStandardOutput();
    private readonly DropPad _left, _right;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(60) };
    private int _results;
    private bool _failed, _lifetimeChecked;

    internal DropProbeWindow()
    {
        Title = "FastFiles drop check";
        Width = Tokens.NoticeWidth;
        Height = Tokens.CommandGroup + Tokens.Page * 4;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        CanResize = false;
        _left = Create('L');
        _right = Create('R');
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        Grid.SetColumn(_right, 1);
        grid.Children.AddRange([_left, _right]);
        Content = grid;
        Opened += (_, _) => _timer.Start();
        _timer.Tick += (_, _) => { _failed = true; Close(); };
        Closing += (_, _) =>
        {
            _timer.Stop();
            _left.Stop();
            _right.Stop();
        };
        Closed += (_, _) =>
        {
            _pipe.WriteByte((byte)(!_failed && _results == 5 && _lifetimeChecked ? '!' : '?'));
            _pipe.Dispose();
        };
    }

    private DropPad Create(char side) => new(
        () => new DropVisit(_ => !_failed && IsVisible, bytes =>
        {
            // Lifetime checks replay stale visits on the owning thread. No such callback is allowed through.
            if (_results >= 5) { _failed = true; return; }
            var marker = bytes is null ? '0' : Match(bytes, false) ? '1' : Match(bytes, true) ? '2' : '?';
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsVisible || _failed) return;
                _pipe.WriteByte((byte)side);
                _pipe.WriteByte((byte)marker);
                _pipe.Flush();
                if (++_results == 5) _ = CheckThenClose();
            });
        }), _ => _failed = true) { Margin = new Thickness(Tokens.Wide) };

    private async Task CheckThenClose()
    {
        try { _lifetimeChecked = Content is Grid grid && await _left.CheckLifetime(grid, _right); }
        catch (Exception) { _failed = true; }
        if (IsVisible) Close();
    }

    // Compare the fixed fixture verbatim. Never print provider input, even on failure.
    private static bool Match(byte[] bytes, bool several)
    {
        var expected = new byte[128];
        expected[0] = 20;
        expected[16] = 1;
        var names = several ? "C:\\Orchard\\梨.bin\0C:\\Orchard\\青松𠮷.txt\0\0" : "C:\\Orchard\\elm.bin\0\0";
        Encoding.Unicode.GetBytes(names, expected.AsSpan(20));
        return bytes.AsSpan().SequenceEqual(expected);
    }
}
#endif

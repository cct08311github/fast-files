#if FASTFILES_MEASURE
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace FastFiles.App;

// Run on the two real controls after the last OLE drop. No new drag, pointer movement or provider calls.
internal sealed partial class DropPad
{
    internal async Task<bool> CheckLifetime(Grid grid, DropPad other)
    {
        var here = Centre();
        var there = other.Centre();
        var registration = _registration;
        if (registration is null || Begin() is not { } first || !first.Current(here)
            || other.Begin() is not { } neighbour || !neighbour.Current(there)) return false;

        IsEnabled = false;
        if (IsEffectivelyEnabled || Begin() is not null || first.Current(here)) return false;
        first.Review(null);
        IsEnabled = true;
        if (!first.Current(here)) return false;

        ShowWindow(_window, 0);
        try
        {
            if (IsWindowVisible(_window) != 0 || Begin() is not null || first.Current(here)) return false;
            first.Review(null);
        }
        finally { ShowWindow(_window, 4); } // SW_SHOWNOACTIVATE
        if (!first.Current(here)) return false;

        EnableWindow(_window, 0);
        try
        {
            if (IsWindowEnabled(_window) != 0 || Begin() is not null || first.Current(here)) return false;
        }
        finally { EnableWindow(_window, 1); }
        if (!first.Current(here) || !CheckCover(first, here) || !first.Current(here)) return false;

        // The child handle may be reused. The previous registration and visit must not be.
        if (!await Reattach(grid, first, here) || ReferenceEquals(registration, _registration)
            || Begin() is not { } next || !next.Current(here) || !neighbour.Current(there)) return false;
        Stop();
        if (_registration is not null || Begin() is not null || next.Current(here)) return false;
        next.Review(null);
        return await Reattach(grid, next, here) && _registration is null && Begin() is null && neighbour.Current(there);
    }

    private DropPoint Centre()
    {
        var point = this.PointToScreen(new Point(Bounds.Width / 2, Bounds.Height / 2));
        return new DropPoint(point.X, point.Y);
    }

    private bool CheckCover(DropVisit visit, DropPoint point)
    {
        const uint visibleChild = 0x50000000;
        if (GetClientRect(_window, out var area) == 0) return false;
        var cover = CreateWindowExW(0, "BUTTON", "", visibleChild, 0, 0, area.Right, area.Bottom, _window, 0, 0, 0);
        if (cover == 0) return false;
        try
        {
            return WindowFromPoint(point) == cover && !visit.Current(point) && Begin()?.Current(point) != true;
        }
        finally
        {
            if (DestroyWindow(cover) == 0) throw new InvalidOperationException();
        }
    }

    private async Task<bool> Reattach(Grid grid, DropVisit previous, DropPoint point)
    {
        grid.Children.Remove(this);
        if (_registration is not null || Begin() is not null || previous.Current(point)) return false;
        previous.Review(null);
        grid.Children.Add(this);
        // Wait for the native child to cover its original point again, including after Stop.
        var clock = Stopwatch.StartNew();
        do
        {
            await Task.Delay(20);
            if (_window != 0 && IsEffectivelyEnabled && IsEffectivelyVisible && WindowFromPoint(point) == _window)
            {
                previous.Review(null);
                return !previous.Current(point);
            }
        } while (clock.Elapsed < TimeSpan.FromSeconds(2));
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PadArea(int Left, int Top, int Right, int Bottom);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int GetClientRect(nint window, out PadArea area);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int ShowWindow(nint window, int command);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int EnableWindow(nint window, int enabled);
}
#endif

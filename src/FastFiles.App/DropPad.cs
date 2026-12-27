using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace FastFiles.App;

/// <summary>One dedicated child. Leave the top level and the other pane's OLE registration alone.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class DropPad : NativeControlHost
{
    // DropDriver checks IDs 0x1231 and 0x1232 in a new measurement process with exactly two pads.
    private static int _next = 0x1230;
    private readonly Func<DropVisit?> _begin;
    private readonly Action<Exception> _report;
    private DropRegistration? _registration;
    private nint _window;
    private int _id;
    private bool _stopped;

    internal DropPad(Func<DropVisit?> begin, Action<Exception> report)
    {
        _begin = begin;
        _report = report;
        Focusable = false;
        Avalonia.Automation.AutomationProperties.SetName(this, "拖入檔案以複製");
    }

    private void Report(Exception error)
    {
        try { _report(error); }
        catch (Exception) { }
    }

    private void Register()
    {
        if (_window == 0 || _stopped || _registration is not null) return;
        try { _registration = DropRegistration.Attach(_window, _id, Begin, Report); }
        catch (Exception error) { Report(error); }
    }

    private DropVisit? Begin()
    {
        if (_stopped || _registration is not { } registration || TopLevel.GetTopLevel(this) is not Window owner
            || owner.TryGetPlatformHandle()?.Handle is not { } root || root == 0) return null;
        // ExplorerTarget only calls us on our STA, and checks Current again after the provider returns.
        // Guard the handoff too, so a visit can never deliver to a later registration.
        bool Available() => CheckAccess() && !_stopped && ReferenceEquals(registration, _registration)
            && IsEffectivelyVisible && IsEffectivelyEnabled && owner.IsVisible && owner.IsEnabled
            && ReferenceEquals(TopLevel.GetTopLevel(this), owner) && owner.TryGetPlatformHandle()?.Handle == root
            && _window != 0 && GetAncestor(_window, 2) == root && IsWindowEnabled(root) != 0
            && IsWindowVisible(_window) != 0 && IsWindowEnabled(_window) != 0;
        if (!Available() || _begin() is not { } visit) return null;
        return new DropVisit(point => Available() && WindowFromPoint(point) == _window && visit.Current(point),
            bytes => { if (Available()) visit.Review(bytes); });
    }

    internal void Stop()
    {
        _stopped = true;
        Release();
    }

    private void Release()
    {
        var old = _registration;
        _registration = null;
        try { old?.Dispose(); }
        catch (Exception error) { Report(error); }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Register();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Release();
        base.OnDetachedFromVisualTree(e);
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        const uint child = 0x40000000, centre = 1, notify = 0x100, verticalCentre = 0x200;
        _id = Interlocked.Increment(ref _next);
        _window = CreateWindowExW(0, "STATIC", "拖入複製", child | centre | notify | verticalCentre,
            0, 0, 1, 1, parent.Handle, _id, 0, 0);
        if (_window == 0)
        {
            Report(new Win32Exception(Marshal.GetLastPInvokeError()));
            return base.CreateNativeControlCore(parent);
        }
        Register();
        return new PlatformHandle(_window, "HWND");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (_window == 0 || _window != control.Handle) { base.DestroyNativeControlCore(control); return; }
        Release();
        var child = _window;
        _window = 0;
        if (GetDlgCtrlID(child) != _id) { Report(new InvalidOperationException()); return; }
        if (DestroyWindow(child) == 0) Report(new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWindowExW(uint ex, string type, string title, uint style, int x, int y,
        int width, int height, nint parent, nint id, nint instance, nint extra);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32", SetLastError = true)] private static partial int DestroyWindow(nint window);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int GetDlgCtrlID(nint window);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial nint WindowFromPoint(DropPoint point);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial nint GetAncestor(nint window, uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int IsWindowEnabled(nint window);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int IsWindowVisible(nint window);
}

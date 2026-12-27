using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace FastFiles.App;

/// <summary>Register only a dedicated child on its owning STA. Dispose before destroying the child.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class DropRegistration : IDisposable
{
    private readonly nint _window;
    private readonly int _id;
    private readonly uint _owner;
    private readonly ExplorerTarget _target;
    private bool _active;

    private DropRegistration(nint window, int id, Func<DropVisit?> begin, Action<Exception> report)
    {
        _window = window;
        _id = id;
        _owner = GetCurrentThreadId();
        _target = new ExplorerTarget(begin, report, ExplorerData.ReadList);
    }

    // A private control ID also distinguishes a newly created window that reused the old handle.
    private bool OwnsChild() => _window != 0 && _id != 0 && GetWindowThreadProcessId(_window, 0) == _owner
        && (GetWindowLongW(_window, -16) & 0x40000000) != 0 && GetDlgCtrlID(_window) == _id;

    internal static unsafe DropRegistration Attach(nint window, int id, Func<DropVisit?> begin, Action<Exception> report)
    {
        var registration = new DropRegistration(window, id, begin, report);
        if (!registration.OwnsChild()) throw new InvalidOperationException();
        var status = OleInitialize(0);
        if (status < 0) throw new COMException(null, status);
        try
        {
            var ptr = ComInterfaceMarshaller<IExplorerTarget>.ConvertToUnmanaged(registration._target);
            if (ptr == null) throw new InvalidOperationException();
            try
            {
                if (!registration.OwnsChild()) throw new InvalidOperationException();
                status = RegisterDragDrop(window, (nint)ptr);
                if (status != 0) throw new COMException(null, status);
                registration._active = true;
                return registration;
            }
            finally { ComInterfaceMarshaller<IExplorerTarget>.Free(ptr); }
        }
        finally
        {
            if (!registration._active)
            {
                registration._target.Retire();
                OleUninitialize();
            }
        }
    }

    public void Dispose()
    {
        if (GetCurrentThreadId() != _owner) throw new InvalidOperationException();
        if (!_active) return;
        _active = false;
        _target.Retire();
        try
        {
            if (!OwnsChild()) throw new InvalidOperationException();
            var status = RevokeDragDrop(_window);
            if (status != 0) throw new COMException(null, status);
        }
        finally { OleUninitialize(); }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial int OleInitialize(nint reserved);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial void OleUninitialize();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial int RegisterDragDrop(nint window, nint target);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("ole32")] private static partial int RevokeDragDrop(nint window);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32")] private static partial uint GetCurrentThreadId();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial uint GetWindowThreadProcessId(nint window, nint process);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int GetWindowLongW(nint window, int index);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32")] private static partial int GetDlgCtrlID(nint window);
}

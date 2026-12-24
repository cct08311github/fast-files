using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastFiles.App;

/// <summary>
/// Lets a later start ask the program that already runs to show its window. The channel is two named events of
/// Windows: one can say "show", the other "shown", and nothing else, so no path and no argument can pass through.
/// Only this user may use them.
/// </summary>
internal sealed unsafe partial class SingleInstance : IDisposable
{
    /// <summary>Long enough for a first program that is still starting on a slow computer.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly EventWaitHandle _show, _shown;
    private RegisteredWaitHandle? _waiting;

    private SingleInstance(EventWaitHandle show, EventWaitHandle shown) => (_show, _shown) = (show, shown);

    /// <summary>
    /// The channel when this is the first program. Null with handedOver = true when another one has shown itself.
    /// Null with handedOver = false when the names cannot be used or the other one does not answer; this program
    /// then runs on its own.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static SingleInstance? Claim(out bool handedOver)
    {
        const uint manualReset = 0x1, setState = 0x2, synchronize = 0x100000, rights = setState | synchronize;
        handedOver = false;
        using var user = WindowsIdentity.GetCurrent();
        if (user.User is not { Value: var sid }) return null;
        // A protected list with one entry: this user, and only to set the event and to wait for it.
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW($"D:P(A;;0x{rights:X};;;{sid})", 1, out var descriptor, 0) == 0) return null;
        EventWaitHandle? show = null, shown = null;
        var first = false;
        try
        {
            var attributes = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = descriptor };
            // The answer first, so that whoever finds the request also finds it. It stays set until the next request
            // clears it, so that two starts at the same time both see it.
            shown = Create(&attributes, $@"Local\FastFiles.Shown.{sid}", manualReset, rights, out _);
            // Flags 0: it resets itself after one waiter.
            if (shown is not null) show = Create(&attributes, $@"Local\FastFiles.Show.{sid}", 0, rights, out first);
        }
        finally { LocalFree(descriptor); }
        if (show is null || shown is null)
        {
            shown?.Dispose();
            return null;
        }
        if (first) return new SingleInstance(show, shown);
        using (show)
        using (shown)
        {
            // The user just started this program, so it may take the front; it passes that on.
            GrantFront();
            // An answer to an earlier start says nothing about now.
            shown.Reset();
            show.Set();
            handedOver = shown.WaitOne(Patience);
        }
        return null;
    }

    /// <summary>Calls on another thread for each request, also for one that came before this call.</summary>
    public void Listen(Action show) =>
        _waiting ??= ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => show(), null, Timeout.Infinite, false);

    /// <summary>Tells the starts that wait that the window has been shown.</summary>
    public void Answer()
    {
        if (!_shown.SafeWaitHandle.IsClosed) _shown.Set();
    }

    /// <summary>Gives the names up, so that the next start is a new program.</summary>
    public void Dispose()
    {
        _waiting?.Unregister(null);
        _show.Dispose();
        _shown.Dispose();
    }

    /// <summary>
    /// Null when Windows refuses: access denied, or the name belongs to another kind of object. An event that exists
    /// keeps its own list of who may use it.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static EventWaitHandle? Create(SecurityAttributes* attributes, string name, uint flags, uint rights, out bool created)
    {
        const int alreadyExists = 183;
        var handle = CreateEventExW(attributes, name, flags, rights);
        created = handle != 0 && Marshal.GetLastPInvokeError() != alreadyExists;
        // The kind of reset belongs to the object in Windows, not to this wrapper.
        return handle == 0 ? null : new EventWaitHandle(false, EventResetMode.ManualReset) { SafeWaitHandle = new SafeWaitHandle(handle, true) };
    }

    /// <summary>
    /// Lets the other program take the front. Windows remembers one program only, so it is named when exactly one
    /// other process of this same program runs here; with several, which one listens is not known, and any program
    /// may take the front until the next key or click of the user.
    /// </summary>
    private static void GrantFront()
    {
        const int anyProcess = -1;
        using var me = Process.GetCurrentProcess();
        var others = new List<int>();
        foreach (var process in Process.GetProcessesByName(me.ProcessName))
            using (process)
                if (process.Id != me.Id && process.SessionId == me.SessionId && IsThisProgram(process.Id)) others.Add(process.Id);
        _ = AllowSetForegroundWindow(others is [var only] ? only : anyProcess);
    }

    /// <summary>Asks Windows only for the path of the program file, without reading the other process.</summary>
    private static bool IsThisProgram(int id)
    {
        const uint queryLimited = 0x1000;
        var process = OpenProcess(queryLimited, 0, id);
        if (process == 0) return false;
        try
        {
            const int most = 1024;
            var path = stackalloc char[most];
            var length = most;
            return QueryFullProcessImageNameW(process, 0, path, &length) != 0
                && string.Equals(new string(path, 0, length), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseHandle(process); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint Descriptor;
        public int Inherit;
    }

    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateEventExW(SecurityAttributes* attributes, string name, uint flags, uint access);
    [LibraryImport("kernel32")] private static partial nint OpenProcess(uint access, int inherit, int id);
    [LibraryImport("kernel32")] private static partial int QueryFullProcessImageNameW(nint process, uint flags, char* path, int* length);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out nint descriptor, nint size);
    [LibraryImport("user32")] private static partial int AllowSetForegroundWindow(int process);
}

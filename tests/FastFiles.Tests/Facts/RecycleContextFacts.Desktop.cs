using System.Runtime.InteropServices;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    private static string DesktopName(Guid nonce) => "FastFilesTrial-" + nonce.ToString("N");

    private static nint NewDesktop(string name)
    {
        // A new desktop in this station, with the default security descriptor. Create it on a
        // short-lived thread so that the test thread never attaches to the test desktop.
        nint desktop = 0;
        var error = 0;
        var worker = new Thread(() =>
        {
            const uint createWindow = 2;
            desktop = CreateDesktopW(name, 0, 0, 0, createWindow, 0);
            error = Marshal.GetLastPInvokeError();
        }) { IsBackground = true };
        worker.Start();
        worker.Join();
        Assert.True(desktop != 0, $"Could not create an isolated test desktop ({error}).");
        return desktop;
    }

    private static unsafe string ObjectName(nint obj)
    {
        Assert.NotEqual(0, obj);
        const int capacity = 256, name = 2;
        var buffer = stackalloc char[capacity];
        var ok = GetUserObjectInformationW(obj, name, buffer, capacity * sizeof(char), out var bytes);
        Assert.True(ok != 0 && bytes >= 4 && bytes <= capacity * sizeof(char) && bytes % sizeof(char) == 0
            && buffer[bytes / sizeof(char) - 1] == '\0');
        return new string(buffer, 0, (int)bytes / sizeof(char) - 1);
    }

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CloseDesktop(nint desktop);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetProcessWindowStation();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetThreadDesktop(uint thread);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetUserObjectInformationW(nint obj, int index, char* value, int size, out uint needed);
}

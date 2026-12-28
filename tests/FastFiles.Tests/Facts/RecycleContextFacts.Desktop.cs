using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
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

    private static string Access(string station, string name, string program)
    {
        const uint read = 1, createWindow = 2, createMenu = 4, enumerate = 0x40, write = 0x80;
        const uint readAttributes = 2, globalAtoms = 0x20;
        var ws = OpenWindowStationW(station, 0, readAttributes | globalAtoms);
        var stationError = ws == 0 ? Marshal.GetLastPInvokeError() : 0;
        if (ws != 0) Assert.NotEqual(0, CloseWindowStation(ws));
        var desktop = OpenDesktopW(name, 0, 0, read | createWindow | createMenu | enumerate | write);
        var desktopError = desktop == 0 ? Marshal.GetLastPInvokeError() : 0;
        if (desktop != 0) Assert.NotEqual(0, CloseDesktop(desktop));
        const uint readExecute = 0xA0000000, share = 7, openExisting = 3;
        using var file = CreateFileW(program, readExecute, share, 0, openExisting, 0, 0);
        var fileError = file.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        return $"program {fileError}, station {stationError}, desktop {desktopError}";
    }

    private static unsafe uint RunOnDesktop(SafeAccessTokenHandle token, string program, string options,
        string environment, string target)
    {
        var command = $"\"{program}\" {options}\0".ToCharArray();
        const uint unicode = 0x400, noWindow = 0x08000000;
        fixed (char* args = command, block = environment, name = target)
        {
            var startup = new Startup { Size = (uint)sizeof(Startup), Desktop = (nint)name };
            var ok = CreateProcessAsUserW(token, program, args, 0, 0, 0, unicode | noWindow,
                block, Path.GetDirectoryName(program)!, in startup, out var info);
            var error = Marshal.GetLastPInvokeError();
            Assert.True(ok != 0, $"Could not start the limited test process ({error}).");
            return WaitForChild(info);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenWindowStationW(string name, int inherit, uint access);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenDesktopW(string name, uint flags, int inherit, uint access);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CloseWindowStation(nint station);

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

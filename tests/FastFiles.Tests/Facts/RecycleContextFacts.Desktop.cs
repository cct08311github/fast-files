using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    private static string DesktopName(Guid nonce) => "FastFilesTrial-" + nonce.ToString("N");

    private static void RequireUnusedDesktop(string name)
    {
        // Probe only the per-launch random name. Never enumerate the station or attach to an existing desktop.
        const uint readObjects = 1;
        const int notFound = 2;
        var existing = OpenDesktopW(name, 0, 0, readObjects);
        var error = Marshal.GetLastPInvokeError();
        if (existing != 0)
        {
            Assert.NotEqual(0, CloseDesktop(existing));
            throw new InvalidOperationException("The test desktop already exists.");
        }
        Assert.True(error == notFound, $"Could not verify a new desktop name ({error}).");
    }

    private static nint NewDesktop(string name, bool inspect = false, nint security = 0)
    {
        // A new desktop in this station. Create it on a
        // short-lived thread so that the test thread never attaches to the test desktop.
        nint desktop = 0;
        var error = 0;
        var worker = new Thread(() =>
        {
            const uint readObjects = 1, createWindow = 2;
            desktop = CreateDesktopW(name, 0, 0, 0, inspect ? createWindow | readObjects : createWindow, security);
            error = Marshal.GetLastPInvokeError();
        }) { IsBackground = true };
        worker.Start();
        worker.Join();
        Assert.True(desktop != 0, $"Could not create an isolated test desktop ({error}).");
        return desktop;
    }

    private static unsafe uint RunOnDesktop(SafeAccessTokenHandle token, string program, char[] command,
        string environment, string target, bool display, Guid nonce)
    {
        var station = display ? DisplayStation : StationName(nonce);
        Assert.True(nonce != Guid.Empty && target == station + @"\" + DesktopName(nonce));
        const uint unicode = 0x400, noWindow = 0x08000000;
        ProcessInfo info;
        fixed (char* args = command, block = environment, name = target)
        {
            var startup = new Startup { Size = (uint)sizeof(Startup), Desktop = (nint)name };
            var ok = display
                ? CreateProcessWithTokenW(token, 0, program, args, unicode | noWindow,
                    block, AppContext.BaseDirectory, in startup, out info)
                : CreateProcessAsUserW(token, program, args, 0, 0, 0, unicode | noWindow,
                    block, AppContext.BaseDirectory, in startup, out info);
            var error = Marshal.GetLastPInvokeError();
            Assert.True(ok != 0, $"Could not start the limited test process ({error}).");
        }
        return WaitForChild(info);
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logonFlags,
        string app, char* args, uint flags, char* environment, string directory, in Startup startup, out ProcessInfo info);

    private static unsafe string ObjectName(nint obj)
    {
        Assert.NotEqual(0, obj);
        const int capacity = 256, name = 2;
        var buffer = stackalloc char[capacity];
        var ok = GetUserObjectInformationW(obj, name, buffer, capacity * sizeof(char), out var bytes);
        var error = Marshal.GetLastPInvokeError();
        Assert.True(ok != 0, $"Could not query the object name (error {error}).");
        Assert.True(bytes is >= 4 and <= capacity * sizeof(char) && bytes % sizeof(char) == 0,
            "Invalid object name size.");
        var value = new ReadOnlySpan<char>(buffer, (int)bytes / sizeof(char));
        Assert.True(value[^1] == '\0' && !value[..^1].Contains('\0'), "Invalid object name terminator.");
        return new string(value[..^1]);
    }

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenDesktopW(string name, uint flags, int inherit, uint access);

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

    [LibraryImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int GetUserObjectInformationW(nint obj, int index, char* value, int size, out uint needed);
}

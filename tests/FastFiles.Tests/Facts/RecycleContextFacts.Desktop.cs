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

    // The restricted child may inherit exactly one station and one new desktop. No standard
    // handles, files or access tokens. The desktop cannot be switched to and no ACL is edited.
    private static unsafe uint RunOnDesktop(SafeAccessTokenHandle token, string program, char[] command,
        string environment, string desktopName, bool console)
    {
        ProcessInfo info;
        bool desktopClosed, stationClosed;
        var station = ObjectName(GetProcessWindowStation());
        const uint readAttributes = 2, globalAtoms = 0x20;
        var windowStation = OpenWindowStationW(station, 1, readAttributes | globalAtoms);
        Assert.NotEqual(0, windowStation);
        try
        {
            const uint read = 1, createWindow = 2, createMenu = 4, enumerate = 0x40, write = 0x80;
            var desktop = OpenDesktopW(desktopName, 0, 1, read | createWindow | createMenu | enumerate | write);
            Assert.NotEqual(0, desktop);
            try
            {
                nuint bytes = 0;
                Assert.Equal(0, InitializeProcThreadAttributeList(0, 1, 0, ref bytes));
                Assert.InRange((long)bytes, 1, 16384);
                var buffer = stackalloc byte[(int)bytes];
                var list = (nint)buffer;
                Assert.NotEqual(0, InitializeProcThreadAttributeList(list, 1, 0, ref bytes));
                try
                {
                    const nuint handleList = 0x20002;
                    nint* only = stackalloc nint[2] { windowStation, desktop };
                    Assert.NotEqual(0, UpdateProcThreadAttribute(list, 0, handleList, (nint)only,
                        (nuint)(2 * sizeof(nint)), 0, 0));
                    const uint unicode = 0x400, noWindow = 0x08000000, extended = 0x80000, newConsole = 0x10;
                    var target = station + @"\" + desktopName;
                    fixed (char* args = command, block = environment, name = target)
                    {
                        var startup = new ExtendedStartup
                        {
                            Basic = new Startup
                            {
                                Size = (uint)sizeof(ExtendedStartup), Desktop = (nint)name,
                                Flags = console ? 1u : 0u, Show = 0, // STARTF_USESHOWWINDOW, SW_HIDE
                            },
                            Attributes = list,
                        };
                        var ok = CreateProcessAsUserW(token, program, args, 0, 0, 1,
                            unicode | (console ? newConsole : noWindow) | extended,
                            block, AppContext.BaseDirectory, in startup, out info);
                        var error = Marshal.GetLastPInvokeError();
                        Assert.True(ok != 0, $"Could not start the limited test process ({error}).");
                    }
                }
                finally { DeleteProcThreadAttributeList(list); }
            }
            finally { desktopClosed = CloseDesktop(desktop) != 0; }
        }
        finally { stationClosed = CloseWindowStation(windowStation) != 0; }
        // A cleanup error must not leave a launched child running after its parent unmounts the disk.
        var exit = WaitForChild(info);
        Assert.True(desktopClosed && stationClosed);
        return exit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedStartup
    {
        internal Startup Basic;
        internal nint Attributes;
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenWindowStationW(string name, int inherit, uint access);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenDesktopW(string name, uint flags, int inherit, uint access);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CloseWindowStation(nint station);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int InitializeProcThreadAttributeList(nint list, uint count, uint flags, ref nuint bytes);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, nint value, nuint size,
        nint previous, nint returned);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void DeleteProcThreadAttributeList(nint list);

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

using System.Runtime.InteropServices;
using System.Security.Principal;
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

    private enum Launch { AsLimitedCaller, WithToken, AsUser }

    private static uint RunOnDesktop(SafeAccessTokenHandle token, string program, string options,
        string environment, string target, Launch mode)
    {
        Assert.True(target.Contains('\\') && target.EndsWith(DesktopName(Guid.ParseExact(target[^32..], "N")),
            StringComparison.Ordinal));
        var command = $"\"{program}\" {options}\0".ToCharArray();
        var launch = mode == Launch.AsLimitedCaller ? WindowsIdentity.RunImpersonated(token, Start) : Start();
        var exit = launch.Error != 0 ? unchecked((uint)launch.Error) : WaitForChild(launch.Process);
        using var other = WindowsIdentity.GetCurrent(ifImpersonating: true);
        Assert.Null(other);
        return exit;

        unsafe (ProcessInfo Process, int Error) Start()
        {
            const uint unicode = 0x400, noWindow = 0x08000000;
            fixed (char* args = command, block = environment, name = target)
            {
                var startup = new Startup { Size = (uint)sizeof(Startup), Desktop = (nint)name };
                var ok = mode == Launch.WithToken
                    ? CreateProcessWithTokenW(token, 0, program, args, unicode | noWindow,
                        block, AppContext.BaseDirectory, in startup, out var info)
                    : CreateProcessAsUserW(token, program, args, 0, 0, 0, unicode | noWindow,
                        block, AppContext.BaseDirectory, in startup, out info);
                var error = Marshal.GetLastPInvokeError();
                return (info, ok != 0 ? 0 : error == 0 ? -1 : error);
            }
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logon, string app,
        char* args, uint flags, char* environment, string directory, in Startup startup, out ProcessInfo info);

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

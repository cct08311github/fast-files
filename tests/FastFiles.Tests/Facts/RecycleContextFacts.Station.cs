using System.Runtime.InteropServices;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

// SetProcessWindowStation changes the test host's station, even on a worker thread.
[CollectionDefinition("windows facts", DisableParallelization = true)]
public sealed class WindowsFactCollection;

public sealed partial class RecycleContextFacts
{
    [Fact]
    public void F163_NewWindowStationIsExclusiveAndReleasedEvenAfterFailure()
    {
        if (!HostedRunner)
        {
            const string reason = "Needs a disposable GitHub-hosted Windows test process.";
            Note("not run", reason);
            Assert.Skip(reason);
        }

        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        Assert.NotNull(identity.User);
        var before = ObjectName(GetProcessWindowStation());
        var nonce = Guid.NewGuid();
        var reached = false;
        var stop = new OperationCanceledException();
        Assert.Same(stop, Assert.Throws<OperationCanceledException>(() =>
        {
            OnTestDesktop(nonce, identity.User, display: false, (target, security) =>
            {
                Assert.NotEqual(0, security);
                Assert.True(target == StationName(nonce) + @"\" + DesktopName(nonce));
                Assert.True(ObjectName(GetProcessWindowStation()) == before && before != StationName(nonce));
                var duplicate = CreateWindowStationW(StationName(nonce), CreateOnly, StationAccess, 0);
                var error = Marshal.GetLastPInvokeError();
                if (duplicate != 0) Assert.NotEqual(0, CloseWindowStation(duplicate));
                Assert.True(duplicate == 0 && error != 0);
                reached = true;
                throw stop;
            });
        }));
        Assert.True(reached && ObjectName(GetProcessWindowStation()) == before);
        Assert.Equal(1u, OnTestDesktop(nonce, identity.User, display: false, (_, _) => 1u));
        Assert.True(ObjectName(GetProcessWindowStation()) == before);
        Expect("private station", "reject duplicate, restore and recreate after exception", "checked", true);
    }

    [Fact]
    public void F164_RejectAnExistingDisplayDesktopAndCloseAfterFailure()
    {
        if (!HostedRunner)
        {
            const string reason = "Needs a disposable GitHub-hosted Windows test process.";
            Note("not run", reason);
            Assert.Skip(reason);
        }
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        Assert.NotNull(identity.User);
        var nonce = Guid.NewGuid();
        var original = GetThreadDesktop(GetCurrentThreadId());
        var stop = new OperationCanceledException();
        Assert.Same(stop, Assert.Throws<OperationCanceledException>(() =>
        {
            OnTestDesktop(nonce, identity.User, display: true, (target, security) =>
            {
                Assert.NotEqual(0, security);
                Assert.True(target == DisplayStation + @"\" + DesktopName(nonce));
                Assert.True(ObjectName(original) != DesktopName(nonce));
                Assert.Throws<InvalidOperationException>(() =>
                    OnTestDesktop(nonce, identity.User, display: true, (_, _) => 0u));
                throw stop;
            });
        }));
        Assert.Equal(1u, OnTestDesktop(nonce, identity.User, display: true, (_, _) => 1u));
        Assert.True(GetThreadDesktop(GetCurrentThreadId()) == original && OnDisplayStation());
        Expect("isolated display desktop", "refuse reuse, close on failure and recreate", "checked", true);
    }

    private const string DisplayStation = "WinSta0";
    private static bool OnDisplayStation() =>
        ObjectName(GetProcessWindowStation()).Equals(DisplayStation, StringComparison.OrdinalIgnoreCase);

    private const uint CreateOnly = 1;
    private const uint StationAccess = 0x0001 | 0x0002 | 0x0008; // Enumerate desktops, read attributes, create desktop.
    private static string StationName(Guid nonce) => "FastFilesStation-" + nonce.ToString("N");

    // Use the descriptor only when creating new objects. Never open or edit another desktop's permissions.
    // The pointer is valid only within the synchronous launch callback and never enters the child.
    private static unsafe uint OnTestDesktop(Guid nonce, SecurityIdentifier user, bool display, Func<string, nint, uint> launch)
    {
        Assert.True(HostedRunner && nonce != Guid.Empty);
        var stationName = StationName(nonce);
        var desktopName = DesktopName(nonce);
        var original = GetProcessWindowStation();
        var originalName = ObjectName(original);
        Assert.False(originalName.Equals(stationName, StringComparison.OrdinalIgnoreCase));
        using var owner = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        Assert.NotNull(owner.User);
        var child = owner.User == user ? "" : $"(A;;GA;;;{user.Value})";
        var access = $"D:P(A;;GA;;;SY)(A;;GA;;;{owner.User.Value}){child}S:(ML;;NW;;;ME)";
        var ok = ConvertStringSecurityDescriptorToSecurityDescriptorW(access, 1, out var descriptor, 0);
        var error = Marshal.GetLastPInvokeError();
        Assert.True(ok != 0 && descriptor != 0, $"Could not prepare test object access ({error}).");
        try
        {
            var attributes = new ObjectAttributes { Length = sizeof(ObjectAttributes), Descriptor = descriptor };
            var security = (nint)(&attributes);
            if (display)
            {
                // Never modify the station, its input desktop or access to either one.
                Assert.True(OnDisplayStation(), "The test runner needs a display station.");
                RequireUnusedDesktop(desktopName);
                var isolated = NewDesktop(desktopName, inspect: true, security: security);
                try
                {
                    Assert.True(OnDisplayStation() && ObjectName(isolated) == desktopName
                        && ObjectName(GetThreadDesktop(GetCurrentThreadId())) != desktopName);
                    return launch(DisplayStation + @"\" + desktopName, security);
                }
                finally { Assert.NotEqual(0, CloseDesktop(isolated)); }
            }
            var station = CreateWindowStationW(stationName, CreateOnly, StationAccess, security);
            error = Marshal.GetLastPInvokeError();
            Assert.True(station != 0, $"Could not create a new test station ({error}).");
            nint desktop = 0;
            try
            {
                Assert.True(ObjectName(station) == stationName);
                Assert.NotEqual(0, SetProcessWindowStation(station));
                try
                {
                    Assert.True(ObjectName(GetProcessWindowStation()) == stationName);
                    desktop = NewDesktop(desktopName, inspect: true, security: security);
                }
                finally { Assert.NotEqual(0, SetProcessWindowStation(original)); }
                Assert.True(ObjectName(GetProcessWindowStation()) == originalName);
                return launch(stationName + @"\" + desktopName, security);
            }
            finally
            {
                try
                {
                    if (desktop != 0) Assert.NotEqual(0, CloseDesktop(desktop));
                }
                finally { Assert.NotEqual(0, CloseWindowStation(station)); }
            }
        }
        finally { Native.LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal int Length;
        internal nint Descriptor;
        internal int Inherit;
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision,
        out nint descriptor, nint size);

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint CreateWindowStationW(string name, uint flags, uint access, nint security);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int SetProcessWindowStation(nint station);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CloseWindowStation(nint station);
}

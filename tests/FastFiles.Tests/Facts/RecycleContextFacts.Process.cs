using System.Runtime.InteropServices;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

// The regular fact runner is elevated. Run one fact in a separate, limited copy of this test
// executable. The VHD belongs to the parent. Only the child creates samples on that disk.
public sealed partial class RecycleContextFacts
{
    private const string Trial = "FASTFILES_RECYCLE_TRIAL";

    private void OnTestVolume(string method, Action<string, Guid, Action<string>> check, Action<string> verify,
        params string[] required)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted"
            || Environment.GetEnvironmentVariable("CI") != "true")
        {
            const string reason = "Needs a disposable GitHub-hosted Windows desktop and a new test disk.";
            Note("not run", reason);
            Assert.Skip(reason);
        }

        using var other = WindowsIdentity.GetCurrent(ifImpersonating: true);
        Assert.Null(other);
        if (Environment.GetEnvironmentVariable(Trial) is { } ticket)
        {
            RunLimitedCheck(ticket, check);
            return;
        }

        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        Assert.True(Elevated(identity.AccessToken));
        Assert.NotNull(identity.User);
        var disk = Keep(new TestDisk(Box, "ntfs", 512, direct: true));
        Assert.NotNull(disk.Drive);
        var mounted = Hold(disk.Root);
        var direct = Hold(disk.Drive);
        var path = FinalPath(mounted);
        var id = Stamp(mounted).Id;
        Assert.True(FixedDirectory.VolumeRoot(path, out var root, out var volume)
            && root == path && volume != Guid.Empty && FinalPath(direct) == root
            && id is { IsKnown: true, OnServer: false } && id.IsSameAs(Stamp(direct).Id)
            && id.Volume != Stamp(Hold(Box.Root)).Id.Volume && TestDrive(disk.Drive));
        var nonce = Guid.NewGuid();
        var sample = Path.Combine(disk.Root, "trial-" + nonce.ToString("N"));
        Assert.False(Path.Exists(sample));
        Expect("fresh disk", "separate fixed NTFS volume, same root through both paths", "checked", true);

        var exit = RunLimited(method, nonce, $"{disk.Drive[0]}|{volume:N}|{id.Volume:X16}|{id.File:X32}|{nonce:N}|{identity.User}");
        // Read only names that the parent chose, on the original mount. Never print the ticket or packet.
        Assert.True(Stamp(mounted).Id.IsSameAs(id) && Stamp(direct).Id.IsSameAs(id) && FinalPath(direct) == root);
        var result = exit == uint.MaxValue ? "timed out" : $"exit 0x{exit:X8}";
        Expect("limited test process", "normal exit", result, exit == 0);
        foreach (var step in required.Prepend("limited").Append("finished"))
        {
            var found = File.Exists(Path.Combine(sample, step + ".ok"));
            Expect(step, "witness from this run", found ? "checked" : "missing", found);
        }
        if (exit == 0)
        {
            verify(sample);
            Expect("independent read", "samples on original mount", "checked", true);
        }
    }

    // Do not accept a path, an existing folder or an existing test file from the environment.
    private void RunLimitedCheck(string ticket, Action<string, Guid, Action<string>> check)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        Assert.False(Elevated(identity.AccessToken));
        Assert.False(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
        var parts = ticket.Split('|', 7);
        Assert.True(parts.Length == 6 && parts[0] is [>= 'G' and <= 'Z'] && identity.User?.Value == parts[5]);
        Assert.True(Guid.TryParseExact(parts[1], "N", out var volume) && volume != Guid.Empty);
        Assert.True(Guid.TryParseExact(parts[4], "N", out var nonce) && nonce != Guid.Empty);
        Assert.True(ObjectName(GetThreadDesktop(GetCurrentThreadId())) == DesktopName(nonce));
        var drive = parts[0] + @":\";
        var root = Hold(drive);
        var id = Stamp(root).Id;
        Assert.True(id is { IsKnown: true, OnServer: false } && parts[2] == $"{id.Volume:X16}"
            && parts[3] == $"{id.File:X32}" && FixedDirectory.VolumeRoot(FinalPath(root), out var path, out var actual)
            && path == FinalPath(root) && actual == volume
            && id.Volume != Stamp(Hold(AppContext.BaseDirectory.TrimEnd('\\'))).Id.Volume && TestDrive(drive));

        var sample = Path.Combine(drive, "trial-" + nonce.ToString("N"));
        Assert.NotEqual(0, CreateDirectoryW(sample, 0));
        var parent = Hold(sample);
        Assert.True(Stamp(parent) is { IsFolder: true, ReparseTag: 0 } created && created.Id.Volume == id.Volume
            && FinalPath(parent) == FinalPath(root) + Path.GetFileName(sample));
        Mark(Sandbox.Marker);
        Mark("limited.ok");
        check(sample, volume, step => Mark(step + ".ok"));
        Mark("finished.ok");

        void Mark(string name)
        {
            using var file = File.Open(Path.Combine(sample, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
    }

    private static bool TestDrive(string root)
    {
        var disk = new DriveInfo(root);
        return disk.DriveType == DriveType.Fixed && disk.DriveFormat == "NTFS"
            && disk.VolumeLabel.Equals("fftest", StringComparison.OrdinalIgnoreCase)
            && disk.TotalSize is > 400L * 1024 * 1024 and <= 512L * 1024 * 1024;
    }

    private uint RunLimited(string method, Guid nonce, string ticket)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate
            | TokenAccessLevels.AssignPrimary);
        var program = Path.Combine(AppContext.BaseDirectory, "FastFiles.Tests.exe");
        Assert.True(File.Exists(program) && method is nameof(F148_LimitedUserComparesPacketsAndRejectsStaleAnswers)
            or nameof(F149_CancelOneSampleAndRecycleAnotherOnTheIsolatedDisk)
            or nameof(F150_WaitForTheOversizeWarningAndOnlyDecline));
        // Never inherit credentials or a public fact log. Listing tests cannot start an operation.
        string[] keys = ["SystemRoot", "SystemDrive", "WINDIR", "USERPROFILE", "APPDATA", "LOCALAPPDATA",
            "TMP", "TEMP", "DOTNET_ROOT", "DOTNET_ROOT_X64", "GITHUB_ACTIONS", "RUNNER_ENVIRONMENT", "CI"];
        var values = keys.Where(k => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k)))
            .Select(k => $"{k}={Environment.GetEnvironmentVariable(k)}")
            .Append("DOTNET_CLI_TELEMETRY_OPTOUT=1").ToArray();
        static string Block(IEnumerable<string> entries) => string.Join('\0', entries.Order(StringComparer.OrdinalIgnoreCase))
            + "\0\0";
        var desktopName = DesktopName(nonce);
        var desktop = NewDesktop(desktopName);
        try
        {
            using var lua = Limited(identity.AccessToken, true);
            using var filtered = Limited(identity.AccessToken, false);
            var a = Diagnose(lua, "limited user");
            var b = Diagnose(filtered, "administrators disabled");
            Assert.True(a.HasValue || b.HasValue, "The restricted process could not list tests.");
            var token = a.HasValue ? lua : filtered;
            var console = a ?? b!.Value;
            Assert.False(Elevated(token));
            var command = $"\"{program}\" -method {typeof(RecycleContextFacts).FullName}.{method}\0".ToCharArray();
            var environment = Block(values.Append("FASTFILES_SYSTEM_TESTS=1").Append($"{Trial}={ticket}"));
            return RunOnDesktop(token, program, command, environment, desktopName, console);
        }
        finally { Assert.NotEqual(0, CloseDesktop(desktop)); }

        bool? Diagnose(SafeAccessTokenHandle token, string label)
        {
            using var user = new WindowsIdentity(token.DangerousGetHandle());
            if (Elevated(token) || user.User != identity.User
                || new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
            {
                Note(label, "not eligible");
                return null;
            }
            var listing = Block(values);
            foreach (var console in new[] { false, true })
            {
                var code = RunOnDesktop(token, program, $"\"{program}\" -list tests\0".ToCharArray(), listing,
                    desktopName, console);
                Note(label + (console ? " with own console" : " without console"), $"list tests exit 0x{code:X8}");
                if (code == 0) return console;
            }
            return null;
        }
    }

    private static unsafe SafeAccessTokenHandle Limited(SafeAccessTokenHandle original, bool lua)
    {
        var group = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var sid = new byte[group.BinaryLength];
        group.GetBinaryForm(sid, 0);
        const uint disableMaxPrivilege = 1, limitedUser = 4;
        fixed (byte* address = sid)
        {
            var admin = new Group { Sid = (nint)address };
            var ok = CreateRestrictedToken(original, disableMaxPrivilege | (lua ? limitedUser : 0),
                lua ? 0u : 1u, lua ? 0 : (nint)(&admin), 0, 0, 0, 0, out var token);
            var error = Marshal.GetLastPInvokeError();
            if (ok != 0 && !token.IsInvalid) return token;
            token.Dispose();
            throw new InvalidOperationException($"Restricted test identity unavailable ({error}).");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Group
    {
        internal nint Sid;
        internal uint Attributes;
    }

    private static uint WaitForChild(ProcessInfo info)
    {
        using var thread = new SafeWaitHandle(info.Thread, true);
        using var process = new SafeProcessHandle(info.Process, true);
        var wait = WaitForSingleObject(process, 90_000);
        if (wait != 0)
        {
            // Only the process returned by this launch, never an arbitrary PID.
            Assert.NotEqual(0, TerminateProcess(process, 1));
            Assert.Equal(0u, WaitForSingleObject(process, 5000));
            return uint.MaxValue; // Fail in the parent after recording which steps were reached.
        }
        Assert.NotEqual(0, GetExitCodeProcess(process, out var exit));
        return exit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        internal uint Size;
        internal nint Reserved, Desktop, Title;
        internal uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        internal ushort Show, ReservedSize;
        internal nint Data, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        internal nint Process, Thread;
        internal uint ProcessId, ThreadId;
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int CreateProcessAsUserW(SafeAccessTokenHandle token, string app, char* args,
        nint processAttributes, nint threadAttributes, int inherit, uint flags, char* environment, string directory,
        in ExtendedStartup startup, out ProcessInfo info);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateDirectoryW(string path, nint security);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int TerminateProcess(SafeProcessHandle process, uint code);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetExitCodeProcess(SafeProcessHandle process, out uint code);
}

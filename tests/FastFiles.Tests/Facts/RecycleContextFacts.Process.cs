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
    private const string PossibleDeletion = "possible-permanent-deletion";

    private static bool HostedRunner => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
        && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted"
        && Environment.GetEnvironmentVariable("CI") == "true";

    private void OnTestVolume(string method, Action<string, Guid, Action<string>> check,
        Action<string, SecurityIdentifier> verify,
        params string[] required)
    {
        if (!HostedRunner)
        {
            const string reason = "Needs a disposable GitHub-hosted Windows desktop and a new test disk.";
            Note("not run", reason);
            Assert.Skip(reason);
        }

        using var other = WindowsIdentity.GetCurrent(ifImpersonating: true);
        Assert.Null(other);
        if (Environment.GetEnvironmentVariable(Trial) is { } ticket)
        {
            RunLimitedCheck(ticket, NeedsDisplay(method), check);
            return;
        }

        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate
            | TokenAccessLevels.AssignPrimary);
        Assert.True(Elevated(identity.AccessToken));
        Assert.NotNull(identity.User);
        var parentLevel = Integrity(identity.AccessToken);
        using var pair = Paired(identity);
        using var restricted = pair is null ? Limited(identity.AccessToken, reduce: true) : null;
        var first = pair ?? restricted!;
        var display = NeedsDisplay(method);
        var before = Integrity(first);
        var privateDefaults = restricted is not null && before is IntegrityLevel.Medium or IntegrityLevel.High;
        if (privateDefaults) Assert.True(TrialAccountGate.IsTestJob(HostedRunner, Environment.GetEnvironmentVariable));
        var parentDefaults = privateDefaults ? ReadDefaults(identity.AccessToken) : null;
        var firstDefaults = privateDefaults ? ReadDefaults(first) : null;
        using (var firstUser = new WindowsIdentity(first.DangerousGetHandle()))
        {
            var same = firstUser.User == identity.User;
            var raised = Elevated(first);
            var ordinary = OrdinaryRoles(firstUser);
            Note("first limited copy", $"same user {same}, elevated {raised}, ordinary roles {ordinary}, level {before}");
            Assert.True(same && !raised && ordinary);
        }
        using var lowered = privateDefaults ? MediumCopy(first, identity.User) : null;
        if (privateDefaults)
        {
            Assert.NotNull(lowered);
            Assert.True(ReadDefaults(identity.AccessToken).AsSpan().SequenceEqual(parentDefaults));
            Assert.True(ReadDefaults(first).AsSpan().SequenceEqual(firstDefaults));
            Expect("original object defaults", "parent and first copy unchanged", "checked", true);
        }
        var token = lowered ?? first;
        var unchanged = Elevated(identity.AccessToken) && Integrity(identity.AccessToken) == parentLevel
            && Integrity(first) == before && SameLimitedUser(first);
        Expect("original identities", "unchanged parent and first limited copy",
            $"first {before}, copied {lowered is not null}, unchanged {unchanged}", unchanged);
        Assert.True(unchanged);
        var level = Integrity(token);
        var eligible = level == IntegrityLevel.Medium && SameLimitedUser(token);
        Expect("limited test identity", "same user, medium integrity, not elevated, no administrator role",
            $"integrity {level}, eligible {eligible}", eligible);
        Assert.True(eligible, "No eligible identity. No sample disk was created.");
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
        var device = TestDevicePath(direct);
        var mapping = CheckDriveNames(disk.Drive, volume, device);
        Note("parent drive mapping", $"letter {mapping.Letter}, volume {mapping.Volume}");
        Assert.Equal((0, 0), mapping);
        var limited = WindowsIdentity.RunImpersonated(token, () => CheckDriveNames(disk.Drive, volume, device));
        Note("limited drive mapping", $"letter {limited.Letter}, volume {limited.Volume}");
        var expected = identity.User;
        var source = $"{disk.Drive[0]}|{volume:N}|{id.Volume:X16}|{id.File:X32}|";
        uint? copyExit = null;
        if (limited == (0, 0))
        {
            if (display)
            {
                var read = WindowsIdentity.RunImpersonated(token, StationReadAccess);
                Note("limited copy station read", $"result {read}");
                Assert.Equal(0, read);
            }
            copyExit = RunIsolated(method, nonce, source, expected, sameUser: true,
                (app, command, environment, target, security) =>
                    RunOnDesktop(token, app, command, environment, target, display, nonce, security));
        }
        uint exit;
        if (TrialAccountGate.CanStartPrivateTrial(display, limited, copyExit, HostedRunner,
            Environment.GetEnvironmentVariable, UnusedDisk))
        {
            Note("limited copy", copyExit is null ? "both mapping checks denied before launch"
                : "initialization failed (0xC0000142) before creating any sample");
            nonce = Guid.NewGuid();
            sample = Path.Combine(disk.Root, "trial-" + nonce.ToString("N"));
            Assert.False(Path.Exists(sample));
            (exit, expected) = RunWithTestAccount(method, nonce, source, identity.User);
            Expect("temporary user", "different local identity, profile and account removed", "checked", true);
        }
        else
        {
            Assert.Equal((0, 0), limited);
            Assert.NotNull(copyExit);
            exit = copyExit.Value;
        }
        // Read only names that the parent chose, on the original mount. Never print the ticket or packet.
        Assert.True(Stamp(mounted).Id.IsSameAs(id) && Stamp(direct).Id.IsSameAs(id) && FinalPath(direct) == root);
        var result = exit == uint.MaxValue ? "timed out" : $"exit 0x{exit:X8}";
        if (File.Exists(Path.Combine(sample, PossibleDeletion + ".ok")))
            Expect("sample recovery", "no indication of permanent deletion", "possible permanent deletion", false);
        if (Directory.Exists(sample) && !File.GetAttributes(sample).HasFlag(FileAttributes.ReparsePoint))
        {
            var traces = Directory.EnumerateFiles(sample, "observe-*.ok", SearchOption.TopDirectoryOnly);
            foreach (var pathName in traces.Take(64))
                if (TrialTrace.Describe(Path.GetFileName(pathName)) is { } observation)
                    Note("trial observation", observation);
        }
        Expect("limited test process", "normal exit", result, exit == 0);
        foreach (var step in required.Prepend("limited").Append("finished"))
        {
            var found = File.Exists(Path.Combine(sample, step + ".ok"));
            Expect(step, "witness from this run", found ? "checked" : "missing", found);
        }
        if (exit == 0)
        {
            verify(sample, expected);
            Expect("independent read", "samples on original mount", "checked", true);
        }

        bool UnusedDisk()
        {
            if (!Stamp(mounted).Id.IsSameAs(id) || !Stamp(direct).Id.IsSameAs(id)
                || FinalPath(mounted) != root || FinalPath(direct) != root || !TestDrive(disk.Drive)) return false;
            var currentMount = Hold(disk.Root);
            var currentDrive = Hold(disk.Drive);
            if (!Stamp(currentMount).Id.IsSameAs(id) || !Stamp(currentDrive).Id.IsSameAs(id)
                || FinalPath(currentMount) != root || FinalPath(currentDrive) != root
                || TestDevicePath(currentDrive) != device || CheckDriveNames(disk.Drive, volume, device) != (0, 0))
                return false;
            var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
            return !Directory.EnumerateFileSystemEntries(disk.Root, "*", all)
                .Any(p => Path.GetFileName(p).StartsWith("trial-", StringComparison.OrdinalIgnoreCase));
        }

        bool SameLimitedUser(SafeAccessTokenHandle candidate)
        {
            using var user = new WindowsIdentity(candidate.DangerousGetHandle());
            return user.User == identity.User && !Elevated(candidate) && OrdinaryRoles(user);
        }
    }

    private static bool OrdinaryRoles(WindowsIdentity user)
    {
        var principal = new WindowsPrincipal(user);
        return !principal.IsInRole(WindowsBuiltInRole.Administrator)
            && !principal.IsInRole(WindowsBuiltInRole.PowerUser);
    }

    // Do not accept a path, an existing folder or an existing test file from the environment.
    private void RunLimitedCheck(string ticket, bool display, Action<string, Guid, Action<string>> check)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        Assert.False(Elevated(identity.AccessToken));
        Assert.Equal(IntegrityLevel.Medium, Integrity(identity.AccessToken));
        Assert.True(OrdinaryRoles(identity));
        var parts = ticket.Split('|', 7);
        Assert.True(parts.Length == 6 && parts[0] is [>= 'G' and <= 'Z'] && identity.User?.Value == parts[5]);
        Assert.True(Guid.TryParseExact(parts[1], "N", out var volume) && volume != Guid.Empty);
        Assert.True(Guid.TryParseExact(parts[4], "N", out var nonce) && nonce != Guid.Empty);
        Assert.True(nonce != Guid.Empty && (display ? OnDisplayStation() : ObjectName(GetProcessWindowStation()) == StationName(nonce))
            && ObjectName(GetThreadDesktop(GetCurrentThreadId())) == DesktopName(nonce));
        var drive = parts[0] + @":\";
        var root = Hold(drive);
        var id = Stamp(root).Id;
        Assert.True(id is { IsKnown: true, OnServer: false } && parts[2] == $"{id.Volume:X16}"
            && parts[3] == $"{id.File:X32}" && FixedDirectory.VolumeRoot(FinalPath(root), out var path, out var actual)
            && path == FinalPath(root) && actual == volume
            && id.Volume != Stamp(Hold(AppContext.BaseDirectory.TrimEnd('\\'))).Id.Volume && TestDrive(drive));

        var mapping = CheckDriveNames(drive, volume, TestDevicePath(root));
        Assert.Equal((0, 0), mapping);
        var sample = Path.Combine(drive, "trial-" + nonce.ToString("N"));
        Assert.NotEqual(0, CreateDirectoryW(sample, 0));
        var parent = Hold(sample);
        Assert.True(Stamp(parent) is { IsFolder: true, ReparseTag: 0 } created && created.Id.Volume == id.Volume
            && FinalPath(parent) == FinalPath(root) + Path.GetFileName(sample));
        Mark(Sandbox.Marker);
        Mark("limited.ok");
        var trace = new TrialTrace("candidate", step => Mark(step + ".ok"));
        trace.Record(TrialField.DriveRead, mapping.Letter);
        trace.Record(TrialField.VolumeRead, mapping.Volume);
        Assert.Equal((0, 0), CheckDriveNames(drive, volume, TestDevicePath(root)));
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

    private static int ElevationType(SafeAccessTokenHandle token)
    {
        const int type = 18;
        Assert.NotEqual(0, GetTokenInformation(token, type, out var value, sizeof(int), out var size));
        Assert.Equal(sizeof(int), size);
        return value;
    }

    private enum IntegrityLevel { Other, Low, Medium, High, System }

    private static unsafe IntegrityLevel Integrity(SafeAccessTokenHandle token)
    {
        const int integrity = 25, capacity = 128;
        var info = stackalloc byte[capacity];
        Assert.NotEqual(0, ReadTokenInfo(token, integrity, info, capacity, out var size));
        Assert.InRange(size, sizeof(nint) + sizeof(uint) + 12, capacity);
        var sid = *(byte**)info;
        Assert.True(sid >= info + sizeof(nint) + sizeof(uint) && sid <= info + size - 12 && sid[1] == 1);
        var label = new SecurityIdentifier((nint)sid);
        if (label.IsWellKnown(WellKnownSidType.WinMediumLabelSid)) return IntegrityLevel.Medium;
        if (label.IsWellKnown(WellKnownSidType.WinHighLabelSid)) return IntegrityLevel.High;
        if (label.IsWellKnown(WellKnownSidType.WinLowLabelSid)) return IntegrityLevel.Low;
        if (label.IsWellKnown(WellKnownSidType.WinSystemLabelSid)) return IntegrityLevel.System;
        return IntegrityLevel.Other;
    }

    private static unsafe SafeAccessTokenHandle? Paired(WindowsIdentity identity)
    {
        const int full = 2, limited = 3, linked = 19;
        if (ElevationType(identity.AccessToken) != full) return null;
        nint handle = 0;
        var ok = ReadTokenInfo(identity.AccessToken, linked, &handle, sizeof(nint), out var size);
        Assert.True(ok != 0 && size == sizeof(nint) && handle != 0);
        using var pair = new SafeAccessTokenHandle(handle);
        using var user = new WindowsIdentity(pair.DangerousGetHandle());
        Assert.True(ElevationType(pair) == limited && !Elevated(pair) && user.User == identity.User
            && !new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator));
        return Limited(pair, reduce: false);
    }

    private static SafeAccessTokenHandle Limited(SafeAccessTokenHandle original, bool reduce)
    {
        const uint disableMaxPrivilege = 1, limitedUser = 4;
        var ok = CreateRestrictedToken(original, disableMaxPrivilege | (reduce ? limitedUser : 0),
            0, 0, 0, 0, 0, 0, out var result);
        if (ok != 0 && !result.IsInvalid) return result;
        var error = Marshal.GetLastPInvokeError();
        result.Dispose();
        throw new InvalidOperationException($"Restricted test identity unavailable ({error}).");
    }

    // Only this second copy receives adjustment access. Never set a label on the parent or a linked token.
    private unsafe SafeAccessTokenHandle MediumCopy(SafeAccessTokenHandle restricted, SecurityIdentifier trialUser)
    {
        const int impersonation = 2, primary = 1, integrity = 25;
        const TokenAccessLevels access = TokenAccessLevels.AssignPrimary | TokenAccessLevels.Query
            | TokenAccessLevels.Duplicate | TokenAccessLevels.AdjustDefault;
        var ok = DuplicateTokenEx(restricted, access, 0, impersonation, primary, out var copy);
        var error = Marshal.GetLastPInvokeError();
        try
        {
            Assert.True(ok != 0 && !copy.IsInvalid, $"Could not copy the restricted test identity ({error}).");
            var existingLevel = Integrity(copy);
            Assert.Equal(Integrity(restricted), existingLevel);
            if (existingLevel == IntegrityLevel.Medium)
            {
                PrepareDefaults(copy, trialUser);
                return copy;
            }
            Assert.Equal(IntegrityLevel.High, existingLevel);
            var medium = new SecurityIdentifier(WellKnownSidType.WinMediumLabelSid, null);
            var data = new byte[sizeof(MandatoryLabel) + medium.BinaryLength];
            medium.GetBinaryForm(data, sizeof(MandatoryLabel));
            fixed (byte* buffer = data)
            {
                const uint groupIntegrity = 0x20;
                var label = (MandatoryLabel*)buffer;
                label->Sid = (nint)(buffer + sizeof(MandatoryLabel));
                label->Attributes = groupIntegrity;
                ok = SetTokenInformation(copy, integrity, label, data.Length);
                error = Marshal.GetLastPInvokeError();
                Assert.True(ok != 0, $"Could not lower the test copy's integrity ({error}).");
            }
            Assert.Equal(IntegrityLevel.Medium, Integrity(copy));
            PrepareDefaults(copy, trialUser);
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MandatoryLabel
    {
        internal nint Sid;
        internal uint Attributes;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DuplicateTokenEx(SafeAccessTokenHandle existing, TokenAccessLevels access,
        nint attributes, int impersonation, int kind, out SafeAccessTokenHandle copy);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int SetTokenInformation(SafeAccessTokenHandle token, int kind,
        void* data, int size);

    [LibraryImport("advapi32.dll", EntryPoint = "GetTokenInformation")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int ReadTokenInfo(SafeAccessTokenHandle token, int kind, void* value,
        int size, out int needed);

    private static bool NeedsDisplay(string method) => method switch
    {
        nameof(F148_LimitedUserComparesPacketsAndRejectsStaleAnswers) => false,
        nameof(F149_CancelOneSampleAndRecycleAnotherOnTheIsolatedDisk)
            or nameof(F150_WaitForTheOversizeWarningAndOnlyDecline) => true,
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    private static uint RunIsolated(string method, Guid nonce, string source, SecurityIdentifier expected,
        bool sameUser, Func<string, char[], string, string, nint, uint> start)
    {
        var program = Path.Combine(AppContext.BaseDirectory, "FastFiles.Tests.exe");
        Assert.True(File.Exists(program));
        var display = NeedsDisplay(method);
        Assert.True(!display || sameUser);
        // A small, explicit environment. No CI credentials or public fact log.
        var ticket = $"{source}{nonce:N}|{expected.Value}";
        List<string> keys = ["SystemRoot", "SystemDrive", "WINDIR", "DOTNET_ROOT", "DOTNET_ROOT_X64",
            "GITHUB_ACTIONS", "RUNNER_ENVIRONMENT", "CI"];
        if (sameUser) keys.AddRange(["USERPROFILE", "APPDATA", "LOCALAPPDATA", "TMP", "TEMP"]);
        var values = keys.Where(k => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(k)))
            .Select(k => $"{k}={Environment.GetEnvironmentVariable(k)}")
            .Append("DOTNET_CLI_TELEMETRY_OPTOUT=1").Append($"PATH={Environment.SystemDirectory}")
            .Append("FASTFILES_SYSTEM_TESTS=1").Append($"{Trial}={ticket}");
        var environment = string.Join('\0', values.Order(StringComparer.OrdinalIgnoreCase)) + "\0\0";
        var command = $"\"{program}\" -method {typeof(RecycleContextFacts).FullName}.{method}\0".ToCharArray();
        return OnTestDesktop(nonce, expected, display, (target, security) =>
            start(program, command, environment, target, security));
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
        in Startup startup, out ProcessInfo info);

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

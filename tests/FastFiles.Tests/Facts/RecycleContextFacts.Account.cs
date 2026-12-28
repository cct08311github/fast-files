using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    // Called once, only on the designated hosted Windows job after the limited copy failed to
    // initialize on a still-unused test volume. No caller-provided account, command or path.
    private static unsafe (uint Exit, SecurityIdentifier User) RunWithTestAccount(
        string method, Guid nonce, string source, SecurityIdentifier parent)
    {
        Assert.True(nonce != Guid.Empty && method == nameof(F148_LimitedUserComparesPacketsAndRejectsStaleAnswers)
            && TrialAccountGate.IsTestJob(HostedRunner, Environment.GetEnvironmentVariable));
        const int length = 36;
        var name = "fftrial" + Guid.NewGuid().ToString("N")[..12];
        var marker = Guid.NewGuid().ToString("N");
        char* buffer = stackalloc char[length + 1];
        var secret = new Span<char>(buffer, length + 1);
        try
        {
            RandomNumberGenerator.GetItems("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789".AsSpan(),
                secret[..length]);
            secret[0] = (char)('A' + RandomNumberGenerator.GetInt32(26));
            secret[1] = (char)('a' + RandomNumberGenerator.GetInt32(26));
            secret[2] = (char)('0' + RandomNumberGenerator.GetInt32(10));
            secret[3] = '!';
            secret[length] = '\0';
            var key = (nint)buffer;
            fixed (char* username = name, comment = marker)
            {
                const uint ordinaryUser = 1, script = 1, normalAccount = 0x200;
                var local = new AccountInfo
                {
                    Name = (nint)username, Password = key, Privilege = ordinaryUser,
                    Flags = script | normalAccount, Comment = (nint)comment,
                };
                var status = NetUserAdd(0, 1, in local, 0);
                // Never attempt cleanup for a collision or any other unsuccessful creation.
                Assert.True(status == 0, $"Could not create the temporary test user ({status}).");
            }

            SecurityIdentifier? user = null;
            try
            {
                user = FindTestUser(name, marker);
                Assert.True(user is not null && user != parent && user.IsAccountSid());
                Assert.False(HasProfile(user));
                try
                {
                    var exit = RunIsolated(method, nonce, source, user, sameUser: false,
                        (app, command, environment, target, _) =>
                            StartTestUser(name, key, length, app, command, environment, target));
                    Assert.True(HasProfile(user), "No independent test profile was loaded.");
                    return (exit, user);
                }
                finally
                {
                    Assert.True(FindTestUser(name, marker) == user);
                    if (HasProfile(user))
                    {
                        var removed = DeleteProfileW(user.Value, 0, 0);
                        var error = Marshal.GetLastPInvokeError();
                        Assert.True(removed != 0, $"Temporary test profile cleanup failed ({error}).");
                        Assert.False(HasProfile(user));
                    }
                }
            }
            finally
            {
                var actual = FindTestUser(name, marker);
                Assert.True(actual is not null && actual != parent && (user is null || user == actual));
                var status = NetUserDel(0, name);
                Assert.True(status == 0, $"Temporary test user cleanup failed ({status}).");
                Assert.True(FindTestUser(name, marker) is null);
            }
        }
        finally { CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(secret)); }
    }

    private static bool HasProfile(SecurityIdentifier user)
    {
        const string profiles = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\";
        using var key = Registry.LocalMachine.OpenSubKey(profiles + user.Value, writable: false);
        return key is not null;
    }

    private static unsafe SecurityIdentifier? FindTestUser(string name, string marker)
    {
        const uint notFound = 2221;
        var status = NetUserGetInfo(0, name, 23, out var data);
        if (status == notFound) return null;
        Assert.True(status == 0 && data != 0, $"Could not verify the test user ({status}).");
        try
        {
            var entry = (AccountIdentity*)data;
            Assert.True(entry->Sid != 0 && Marshal.PtrToStringUni(entry->Name) == name
                && Marshal.PtrToStringUni(entry->Comment) == marker, "Temporary test user changed.");
            return new SecurityIdentifier(entry->Sid);
        }
        finally { Assert.Equal(0u, NetApiBufferFree(data)); }
    }

    private static unsafe uint StartTestUser(string name, nint key, int length, string program,
        char[] command, string environment, string target)
    {
        const uint loadProfile = 1, unicode = 0x400, noWindow = 0x08000000;
        ProcessInfo info;
        fixed (char* args = command, block = environment, desktop = target)
        {
            var startup = new Startup { Size = (uint)sizeof(Startup), Desktop = (nint)desktop };
            var ok = CreateProcessWithLogonW(name, Environment.MachineName, key, loadProfile,
                program, args, unicode | noWindow, block, AppContext.BaseDirectory, in startup, out info);
            var error = Marshal.GetLastPInvokeError();
            CryptographicOperations.ZeroMemory(new Span<byte>((void*)key, (length + 1) * sizeof(char)));
            Assert.True(ok != 0, $"Could not start the temporary test process ({error}).");
        }
        return WaitForChild(info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccountInfo
    {
        internal nint Name, Password;
        internal uint Age, Privilege;
        internal nint Home, Comment;
        internal uint Flags;
        internal nint Script;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccountIdentity
    {
        internal nint Name, FullName, Comment;
        internal uint Flags;
        internal nint Sid;
    }

    [LibraryImport("netapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint NetUserAdd(nint server, uint level, in AccountInfo user, nint parameter);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint NetUserGetInfo(nint server, string name, uint level, out nint data);

    [LibraryImport("netapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint NetApiBufferFree(nint data);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint NetUserDel(nint server, string name);

    [LibraryImport("userenv.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DeleteProfileW(string sid, nint path, nint computer);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial int CreateProcessWithLogonW(string name, string domain, nint key, uint logon,
        string program, char* args, uint flags, char* environment, string directory, in Startup startup,
        out ProcessInfo info);
}

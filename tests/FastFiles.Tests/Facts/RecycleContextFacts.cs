using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

// Only inspect a restricted copy of this process's own identity. Do not apply it, launch a program,
// impersonate another user or change any account, directory, privilege or recycle policy.
[SupportedOSPlatform("windows")]
public sealed partial class RecycleContextFacts : WindowsFacts
{
    [Fact]
    public void F123_InspectTheElevationOfALimitedCopyWithoutChangingTheTestProcess()
    {
        using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
        Assert.Null(impersonated);
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        var original = Elevated(identity.AccessToken);
        const uint disableMaxPrivilege = 1, limitedUser = 4;
        var ok = CreateRestrictedToken(identity.AccessToken, disableMaxPrivilege | limitedUser,
            0, 0, 0, 0, 0, 0, out var limited);
        var error = ok != 0 ? 0 : Marshal.GetLastPInvokeError();
        using (limited)
        {
            ExpectError("derive limited identity for observation only", 0, error);
            Assert.True(ok != 0 && !limited.IsInvalid);
            var raised = Elevated(limited);
            Expect("no elevation gained", "same or lower", raised ? "raised" : "not raised", !raised || original);
            Note("eligibility for a separate process test", raised ? "blocked by elevation" : "requires process verification");
        }
        using var again = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        Expect("test process unchanged", "same elevation", "checked", original == Elevated(again.AccessToken));
        using var after = WindowsIdentity.GetCurrent(ifImpersonating: true);
        Assert.Null(after);
    }

    private static bool Elevated(SafeAccessTokenHandle token)
    {
        const int elevation = 20;
        Assert.NotEqual(0, GetTokenInformation(token, elevation, out var result, sizeof(int), out var needed));
        Assert.Equal(sizeof(int), needed);
        return result != 0;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateRestrictedToken(SafeAccessTokenHandle existing, uint flags,
        uint disableCount, nint disable, uint removeCount, nint remove, uint restrictCount, nint restrict,
        out SafeAccessTokenHandle limited);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value,
        int size, out int needed);
}

using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    private const int TokenDefaultDacl = 6;

    // The native result points back inside the returned portion of the caller's own buffer.
    private static unsafe byte[] ReadDefaults(SafeAccessTokenHandle token)
    {
        var buffer = new byte[65536 + sizeof(nint)];
        fixed (byte* start = buffer)
        {
            Assert.NotEqual(0, ReadTokenInfo(token, TokenDefaultDacl, start, buffer.Length, out var used));
            Assert.InRange(used, sizeof(nint) + 8, buffer.Length);
            var offset = *(byte**)start - start;
            var length = TrialAccountGate.AclLength(buffer.AsSpan(0, used), offset);
            Assert.True(length > 0);
            return buffer.AsSpan((int)offset, length).ToArray();
        }
    }

    // Only called during initialization of our second, already lowered copy. These defaults apply
    // to objects created by the trial. They do not set permissions on the token or any existing object.
    private unsafe void PrepareDefaults(SafeAccessTokenHandle copy, SecurityIdentifier user)
    {
        using var identity = new WindowsIdentity(copy.DangerousGetHandle());
        Assert.True(user.IsAccountSid() && identity.User == user && !Elevated(copy)
            && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator));
        var original = new RawAcl(ReadDefaults(copy), 0);
        Assert.NotEmpty(original);
        foreach (var entry in original)
            Assert.True(entry is CommonAce { AceQualifier: AceQualifier.AccessAllowed, IsCallback: false });
        var before = WindowsIdentity.RunImpersonated(copy, ReopenNewEvent);
        Note("limited event before", before ? "reopened" : "access denied");

        const int all = 0x10000000;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var acl = new RawAcl(GenericAcl.AclRevision, 2);
        acl.InsertAce(0, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, all, user, false, null));
        acl.InsertAce(1, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, all, system, false, null));
        var bytes = new byte[acl.BinaryLength];
        acl.GetBinaryForm(bytes, 0);
        fixed (byte* data = bytes)
        {
            var list = (nint)data;
            var ok = SetTokenInformation(copy, TokenDefaultDacl, &list, sizeof(nint));
            var error = Marshal.GetLastPInvokeError();
            Assert.True(ok != 0, $"Could not initialize the trial's object defaults ({error}).");
        }
        Assert.True(ReadDefaults(copy).AsSpan().SequenceEqual(bytes));
        var after = WindowsIdentity.RunImpersonated(copy, ReopenNewEvent);
        Expect("limited event after", "reopened", after ? "reopened" : "access denied", after);
        Assert.True(after);
    }

    private static bool ReopenNewEvent()
    {
        var name = @"Local\FastFilesTrial-" + Guid.NewGuid().ToString("N");
        using var created = new EventWaitHandle(false, EventResetMode.ManualReset, name, out var fresh);
        Assert.True(fresh);
        try
        {
            using var opened = EventWaitHandle.OpenExisting(name);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
    }
}

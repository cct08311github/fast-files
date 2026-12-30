using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum AccessRoute { Disk, FullShare, ChangeShare }
    public enum TargetList { Same, Inheriting, Protected }

    [Theory]
    [InlineData(AccessRoute.Disk, TargetList.Same)]
    [InlineData(AccessRoute.Disk, TargetList.Inheriting)]
    [InlineData(AccessRoute.Disk, TargetList.Protected)]
    [InlineData(AccessRoute.FullShare, TargetList.Same)]
    [InlineData(AccessRoute.FullShare, TargetList.Inheriting)]
    [InlineData(AccessRoute.FullShare, TargetList.Protected)]
    [InlineData(AccessRoute.ChangeShare, TargetList.Same)]
    [InlineData(AccessRoute.ChangeShare, TargetList.Inheriting)]
    [InlineData(AccessRoute.ChangeShare, TargetList.Protected)]
    public void F64_CheckTheTargetsAccessListOnTheHeldCopy(AccessRoute route, TargetList target)
    {
        var local = Box.Folder("grove");
        Box.File(local, "pine.txt", "new needles");
        var old = new FileInfo(Box.File(local, "fir.txt", "old needles"));
        if (target != TargetList.Same)
        {
            // A distinct explicit entry without granting anyone a new right.
            var rules = old.GetAccessControl(AccessControlSections.Access);
            rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
                FileSystemRights.WriteData, AccessControlType.Deny));
            if (target == TargetList.Protected) rules.SetAccessRuleProtection(true, true);
            old.SetAccessControl(rules);
        }

        var changeOnly = route == AccessRoute.ChangeShare;
        var seen = route == AccessRoute.Disk ? local : Share(Box.Root, changeOnly).Of(local);
        var opened = Files.HoldFolder(seen, out var held);
        Assert.True(opened.Ok, $"Could not hold the folder: error {opened.Code}");
        using var folder = (WindowsFileSystem.Held)held!;
        if (route == AccessRoute.Disk)
        {
            Assert.True(Files.FileSystem(folder, out var name).Ok);
            Assert.Equal("NTFS", name, ignoreCase: true);
        }
        using var source = Item(folder, "pine.txt", Use.Read);
        using var guard = Child(folder.Handle, "fir.txt", Native.FileReadData | ForGuard, Native.ShareRead);
        var before = Stamp(guard);
        Assert.True(before.Id.IsKnown && before.Id.OnServer == (route != AccessRoute.Disk));
        var wanted = ReadDacl(guard);
        Assert.Equal(target == TargetList.Protected, wanted.Protected);
        if (!wanted.Protected) Assert.True(wanted.Inherited);

        var watch = new ObservedCopy(Stamp(source, Files), "spruce.tmp");
        var copied = Files.Copy(folder, "pine.txt", folder, "spruce.tmp", watch);
        Expect("copy with both originals held", "done", copied.Ok ? "done" : $"error {copied.Code}", copied.Ok);
        if (!copied.Ok) return;
        using var temp = (WindowsFileSystem.Held)Item(folder, "spruce.tmp", Use.Finish);
        Assert.True(Files.Flush(temp).Ok);
        var made = Stamp(temp.Handle);
        Assert.True(made is { IsFolder: false, Links: 1, ReparseTag: 0 });
        var id = made.Id;
        Assert.True(watch.Made.IsSameAs(id) && watch.Made.OnServer == id.OnServer);
        Assert.True(id.IsKnown && id.OnServer == before.Id.OnServer && !id.MayBeSameAs(before.Id)
            && !id.MayBeSameAs(Stamp(source, Files).Id));
        CheckCopyAccess(temp.Handle, id, guard, wanted, target == TargetList.Same, changeOnly);

        // The old name must still lead to the guarded object, also after a denied WRITE_DAC.
        using var original = Child(folder.Handle, "fir.txt", Native.FileReadAttributes | Native.ReadControl);
        var after = Stamp(original);
        var unchanged = before.Id.IsSameAs(after.Id) && before == after && wanted.Matches(ReadDacl(original));
        Expect("old name, identity, stamp and list", "unchanged", unchanged ? "unchanged" : "changed", unchanged);
        ExpectNames("no rename", local, "pine.txt", "fir.txt", "spruce.tmp");
        Assert.Equal("old needles", Text(folder.Handle, "fir.txt"));
        Assert.Equal("new needles", Text(folder.Handle, "pine.txt"));
        var read = Files.OpenContent(temp, "", false, false, out var content);
        using (content)
        {
            Assert.True(read.Ok, $"Reading the held copy: error {read.Code}");
            Assert.NotNull(content);
            Span<byte> buffer = stackalloc byte[32];
            Assert.True(content.CheckHandle(out var size).Ok && size == "new needles"u8.Length);
            Assert.True(content.Read(0, buffer, out var count).Ok);
            Assert.True(buffer[..count].SequenceEqual("new needles"u8));
        }
    }

    private void CheckCopyAccess(SafeFileHandle temp, FileIdentity id, SafeFileHandle guard,
        DaclSnapshot wanted, bool expectEqual, bool changeOnly)
    {
        const uint query = Native.FileReadAttributes | Native.ReadControl;
        void CheckIdentity(SafeFileHandle reopened)
        {
            Assert.False(reopened.IsInvalid);
            var actual = Stamp(reopened).Id;
            Assert.True(id.IsSameAs(actual) && id.OnServer == actual.OnServer);
        }

        DaclSnapshot ReadCopy(string stage)
        {
            using var reader = Native.ReOpenFile(temp, query, Other.All, Native.OpenReparsePoint);
            var error = reader.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            ExpectError($"reopen for READ_CONTROL {stage}", 0, error);
            CheckIdentity(reader);
            return ReadDacl(reader);
        }

        var initial = ReadCopy("before");
        var equal = wanted.Matches(initial);
        Expect("initial lists", expectEqual ? "equal" : "different", equal ? "equal" : "different", equal == expectEqual);
        if (equal) Note("WRITE_DAC", "not requested");
        else
        {
            using var writer = Native.ReOpenFile(temp, query | Native.WriteDac, Other.All, Native.OpenReparsePoint);
            var error = writer.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            ExpectError("reopen for WRITE_DAC", changeOnly ? 5 : 0, error);
            if (!writer.IsInvalid)
            {
                CheckIdentity(writer);
                if (!changeOnly) ExpectError("copy the guarded list", 0, Other.CopyDacl(guard, writer));
            }
        }
        var final = ReadCopy("after");
        var expected = changeOnly ? initial : wanted;
        Expect("DACL protected", $"{expected.Protected}", $"{final.Protected}", expected.Protected == final.Protected);
        var matches = expected.Acl.AsSpan().SequenceEqual(final.Acl);
        Expect("every ACE in order", "equal", matches ? "equal" : "different", matches);
    }

    // Keep the ordered ACEs in memory only. Never write identities or raw descriptors to the fact log.
    private readonly record struct DaclSnapshot(bool Protected, bool Inherited, byte[] Acl)
    {
        public bool Matches(DaclSnapshot other) => Protected == other.Protected && Acl.AsSpan().SequenceEqual(other.Acl);
    }

    private static unsafe DaclSnapshot ReadDacl(SafeFileHandle file)
    {
        const int fileObject = 1;
        const uint dacl = 4;
        nint list, descriptor;
        var error = Native.GetSecurityInfo(file, fileObject, dacl, null, null, &list, null, &descriptor);
        Assert.True(error == 0, $"Reading the access list: error {error}");
        try
        {
            Assert.True(list != 0 && descriptor != 0);
            var data = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, data, 0, data.Length);
            var security = new RawSecurityDescriptor(data, 0);
            var acl = security.DiscretionaryAcl;
            Assert.NotNull(acl);
            var ordered = new byte[acl.BinaryLength];
            acl.GetBinaryForm(ordered, 0);
            return new((security.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0,
                acl.Cast<GenericAce>().Any(ace => ace.IsInherited), ordered);
        }
        finally { Native.LocalFree(descriptor); }
    }

    [LibraryImport("advapi32")]
    private static partial uint GetSecurityDescriptorLength(nint descriptor);
}

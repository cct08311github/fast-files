using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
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
    public void F66_OnlyTheVerifiedCopyMayReceiveTheGuardedList(AccessRoute route, TargetList target)
    {
        const string old = "fir.txt", source = "pine.txt", temporary = "spruce.tmp";
        var local = Box.Folder("trees");
        Box.File(local, source, "new needles");
        var file = new FileInfo(Box.File(local, old, "old needles"));
        if (target != TargetList.Same)
        {
            var rules = file.GetAccessControl(AccessControlSections.Access);
            rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
                FileSystemRights.WriteData, AccessControlType.Deny));
            if (target == TargetList.Protected) rules.SetAccessRuleProtection(true, true);
            file.SetAccessControl(rules);
        }

        var limited = route == AccessRoute.ChangeShare;
        var seen = route == AccessRoute.Disk ? local : Share(Box.Root, limited).Of(local);
        using var folder = (WindowsFileSystem.Held)HeldFolder(seen);
        using var reading = (WindowsFileSystem.Held)Item(folder, source, Use.Read);
        using (var seenOld = Item(folder, old, Use.Look))
        {
            var refused = Files.Reopen(seenOld, Use.ReadForMove, out var unsafeGuard);
            using (unsafeGuard)
            {
                Assert.Equal(FsKind.Other, refused.Kind);
                Assert.Null(unsafeGuard);
            }
        }
        using var guard = (WindowsFileSystem.Held)Item(folder, old, Use.ReadForMove);
        var before = Stamp(guard.Handle);
        Assert.True(before.Id.IsKnown && before.Id.OnServer == (route != AccessRoute.Disk));
        var wanted = ReadDacl(guard.Handle);
        Assert.Equal(target == TargetList.Protected, wanted.Protected);

        var from = Stamp(reading, Files);
        var sourceList = ReadDacl(reading.Handle);
        var watch = new ObservedCopy(from, temporary);
        var copied = Files.Copy(folder, source, folder, temporary, watch);
        Assert.True(copied.Ok, $"Copy failed: error {copied.Code}");
        using var temp = (WindowsFileSystem.Held)Item(folder, temporary, Use.Finish);
        Assert.True(Files.Flush(temp).Ok);
        var made = Stamp(temp.Handle);
        Assert.True(made is { IsFolder: false, Links: 1, ReparseTag: 0 });
        Assert.True(watch.Made.IsSameAs(made.Id) && watch.Made.OnServer == made.Id.OnServer);
        Assert.True(!made.Id.MayBeSameAs(before.Id) && !made.Id.MayBeSameAs(from.Id));

        // F64's independent decoder reads all ACEs in order, including the inheritance flags.
        DaclSnapshot CopyList()
        {
            using var reader = Child(folder.Handle, temporary, Native.FileReadAttributes | Native.ReadControl);
            var current = Stamp(reader).Id;
            Assert.True(made.Id.IsSameAs(current) && made.Id.OnServer == current.OnServer);
            return ReadDacl(reader);
        }

        var initial = CopyList();
        var same = target == TargetList.Same;
        Assert.Equal(same, wanted.Matches(initial));
        Assert.False(Files.MatchPermissions(reading, temp, true).Ok);
        Assert.False(Files.MatchPermissions(guard, reading, true).Ok);
        Assert.False(Files.MatchPermissions(temp, guard, true).Ok);
        Assert.False(Files.MatchPermissions(guard, guard, true).Ok);
        var check = Files.MatchPermissions(guard, temp, false);
        Expect("verify without applying", $"{same}", $"{check.Ok}, error {check.Code}", check.Ok == same);
        Assert.True(initial.Matches(CopyList()));
        Assert.True(wanted.Matches(ReadDacl(guard.Handle)));

        var applied = Files.MatchPermissions(guard, temp, true);
        var allowed = same || !limited;
        Expect("match permissions", allowed ? "success" : "access denied", $"{applied.Kind}, error {applied.Code}",
            allowed ? applied.Ok : applied is { Kind: FsKind.AccessDenied, Code: 5 });
        var after = CopyList();
        var matches = (allowed ? wanted : initial).Matches(after);
        Expect("copy list and protection", "unchanged or exact", $"{matches}", matches);
        var final = Files.MatchPermissions(guard, temp, false);
        Expect("verify again", $"{allowed}", $"{final.Ok}, error {final.Code}", final.Ok == allowed);
        var unchanged = before == Stamp(guard.Handle) && wanted.Matches(ReadDacl(guard.Handle));
        Expect("original stamp and list", "unchanged", unchanged ? "unchanged" : "changed", unchanged);
        Assert.True(guard.KeepsWritersOut && temp.KeepsWritersOut);
        Assert.Equal(from, Stamp(reading, Files));
        Assert.True(sourceList.Matches(ReadDacl(reading.Handle)));
        using var named = Child(folder.Handle, old, Native.FileReadAttributes);
        Assert.Equal(before, Stamp(named));
        ExpectNames("all three names", local, old, source, temporary);
        Assert.Equal("old needles", Text(folder.Handle, old));
        Assert.Equal("new needles", Text(folder.Handle, source));
        Assert.Equal("new needles", Text(folder.Handle, temporary));
    }
}

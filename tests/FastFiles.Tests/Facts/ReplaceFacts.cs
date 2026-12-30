using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Design 2.5 and decisions 1 and 2: replacing a file, on this computer and on a server.</summary>
[SupportedOSPlatform("windows")]
public sealed class ReplaceFacts : WindowsFacts
{
    private (string Local, SafeFileHandle Held) Pair(bool share)
    {
        var (local, seen) = Place(share);
        Box.File(local, "target.txt", "old");
        Box.File(local, "temp.tmp", "new");
        return (local, Hold(seen));
    }

    private static uint Replace(SafeFileHandle held, RenameMode mode)
    {
        using var temp = Child(held, "temp.tmp", ForChange);
        return WindowsFiles.Rename(temp, null, "target.txt", mode);
    }

    // After a replace that succeeded: the name leads to the new content, and the temporary name is gone.
    private void ExpectReplaced(string local)
    {
        var text = File.ReadAllText(Path.Combine(local, "target.txt"));
        Expect("content under the name", "new", text, text == "new");
        var left = File.Exists(Path.Combine(local, "temp.tmp"));
        Expect("the temporary file", "gone", left ? "there" : "gone", !left);
    }

    [Fact]
    public void F16_PosixReplaceWhileTheGuardIsOpen()
    {
        var (local, held) = Pair(false);
        Box.File(local, "control.txt", "old");
        Box.File(local, "control.tmp", "new");
        using (var control = Child(held, "control.tmp", ForChange))
            ExpectStatus("control: classic replace of a file nobody has open", NtStatus.Success,
                WindowsFiles.Rename(control, null, "control.txt", RenameMode.Replace));
        using var guard = Child(held, "target.txt", ForGuard, ShareOfGuard);
        var before = Stamp(guard);
        ExpectError("another program opens the guarded file for writing", 32,
            Other.TryOpen(Path.Combine(local, "target.txt"), Native.FileWriteData));
        var classic = Replace(held, RenameMode.Replace);
        ExpectStatus("classic replace while the guard is open", NtStatus.AccessDenied, classic);
        if (NtStatus.Ok(classic)) return;
        ExpectStatus("FileRenameInformationEx, replace with POSIX semantics, guard open", NtStatus.Success, Replace(held, RenameMode.ReplaceOpen));
        var text = Text(held, "target.txt");
        Expect("content under the name", "new", text, text == "new");
        Expect("the guard still is the old file", before.Id.ToString(), Stamp(guard).Id.ToString(), Stamp(guard).Id == before.Id);
    }

    [Theory]
    [InlineData("writing and shares everything", Native.FileWriteData, 7u)]
    [InlineData("reading and does not share delete", Native.FileReadData, 3u)]
    public void F17_TheGuardIsRefusedForAFileInUse(string use, uint access, uint shared)
    {
        foreach (var share in new[] { false, true })
        {
            var local = Box.Folder(share ? "server" : "disk");
            var file = Box.File(local, "target.txt");
            var held = Hold(share ? Share(Box.Root).Of(local) : local);
            ExpectError($"another program is {use}", 0, Other.Open(file, access, shared, out var other));
            using (other)
            {
                var status = WindowsFiles.Open(held, "target.txt", ForGuard, ShareOfGuard, out var guard);
                guard.Dispose();
                ExpectStatus($"guard ({(share ? "share" : "disk")})", NtStatus.SharingViolation, status);
            }
        }
    }

    [Theory]
    [InlineData(7u, true)]
    [InlineData(3u, false)]
    public void F18_WithoutAGuardPosixReplaceTakesAFileThatIsOpen(uint shared, bool replaced)
    {
        var (local, held) = Pair(false);
        ExpectError($"another program has the target open, sharing {shared}", 0,
            Other.Open(Path.Combine(local, "target.txt"), Native.FileReadData, shared, out var other));
        using (other)
        {
            ExpectStatus("POSIX replace without a guard", replaced ? NtStatus.Success : NtStatus.SharingViolation,
                Replace(held, RenameMode.ReplaceOpen));
        }
        if (!replaced) ExpectStatus("control: the same after the other program closed", NtStatus.Success, Replace(held, RenameMode.ReplaceOpen));
        ExpectReplaced(local);
    }

    [Fact]
    public void F19_TheServerHasNoPosixReplaceButTheClassicOneWorks()
    {
        var (local, held) = Pair(true);
        var status = Replace(held, RenameMode.ReplaceOpen);
        // The answer differs from the documents; the program does not try this on servers and takes a failure of it as
        // "not replaced".
        Note("FileRenameInformationEx over the share", Status(status));
        Expect("FileRenameInformationEx over the share", "not available", Status(status), !NtStatus.Ok(status));
        var kept = File.ReadAllText(Path.Combine(local, "target.txt"));
        Expect("target after that", "old", kept, kept == "old");
        if (NtStatus.Ok(status)) return;
        // Decision 2 as the program does it: compare under the guard, close it, rename at once.
        using (var guard = Child(held, "target.txt", ForGuard, ShareOfGuard)) Note("target stamp", Stamp(guard).ToString());
        ExpectStatus("classic replace directly after closing the guard", NtStatus.Success, Replace(held, RenameMode.Replace));
        var text = File.ReadAllText(Path.Combine(local, "target.txt"));
        Expect("content under the name", "new", text, text == "new");
    }

    [Theory]
    [InlineData("writing on the server", Native.FileWriteData, false)]
    [InlineData("writing through the share", Native.FileWriteData, true)]
    [InlineData("reading on the server", Native.FileReadData, false)]
    [InlineData("reading through the share", Native.FileReadData, true)]
    public void F20_AnOpenTargetIsRefusedByTheRename(string use, uint access, bool throughShare)
    {
        var (local, seen) = Place(true);
        var target = Box.File(local, "target.txt", "old");
        Box.File(local, "temp.tmp", "new");
        var held = Hold(seen);
        // Opened after the guard would have been closed, and sharing everything, the most that can be allowed.
        ExpectError($"another program is {use}", 0,
            Other.Open(throughShare ? Path.Combine(seen, "target.txt") : target, access, Other.All, out var other));
        using (other)
        {
            ExpectStatus("classic replace on the share", NtStatus.AccessDenied, Replace(held, RenameMode.Replace));
        }
        var text = File.ReadAllText(target);
        Expect("target", "old", text, text == "old");

        // A share can keep the file open a little longer than the program did.
        var after = Replace(held, RenameMode.Replace);
        for (var i = 0; i < 40 && !NtStatus.Ok(after); i++, after = Replace(held, RenameMode.Replace)) Thread.Sleep(500);
        ExpectStatus("control: the same replace after the other program closed", NtStatus.Success, after);
        text = File.ReadAllText(target);
        Expect("target after the control", "new", text, text == "new");
    }

    [Theory]
    [InlineData("longer content")]
    [InlineData("same size")]
    [InlineData("another file with the same size and time")]
    [InlineData("changed through the share")]
    public void F21_TheShareShowsAChangeAtTheLastMoment(string change)
    {
        var (local, seen) = Place(true);
        var target = Box.File(local, "target.txt", "old");
        var time = new DateTime(2020, 5, 6, 7, 8, 10, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(target, time);
        var held = Hold(seen);
        ItemStamp Look()
        {
            using var guard = Child(held, "target.txt", ForGuard, ShareOfGuard);
            return Stamp(guard);
        }

        var shown = Look();
        if (change == "longer content") File.WriteAllText(target, "old and more");
        else if (change == "same size") File.WriteAllText(target, "OLD");
        else if (change == "changed through the share") File.WriteAllText(Path.Combine(seen, "target.txt"), "OLD");
        else
        {
            var other = Box.File(local, "other.txt", "xyz");
            File.SetLastWriteTimeUtc(other, time);
            File.Delete(target);
            File.Move(other, target);
        }
        var now = Look();
        var differs = now.Id != shown.Id || now.Size != shown.Size || now.Modified != shown.Modified;
        Expect($"identity, size or time seen at once after: {change}", "differ",
            $"id {(now.Id == shown.Id ? "same" : "differs")}, size {shown.Size} to {now.Size}, time {(now.Modified == shown.Modified ? "same" : "differs")}",
            differs);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F22_TheTargetsPermissionsSurviveAReplace(bool share, bool protectedList)
    {
        var (local, held) = Pair(share);
        var target = new FileInfo(Path.Combine(local, "target.txt"));
        var rules = target.GetAccessControl();
        // A right that no new file in the folder would have: anonymous may read.
        rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        if (protectedList) rules.SetAccessRuleProtection(true, true);
        target.SetAccessControl(rules);
        var wanted = Dacl(target.FullName);

        using (var guard = Child(held, "target.txt", ForGuard, ShareOfGuard))
        using (var temp = Child(held, "temp.tmp", ForChange | Native.ReadControl | Native.WriteDac))
        {
            ExpectError("set the target's list on the temporary file by handle", 0, Other.CopyDacl(guard, temp));
            var before = Dacl(Path.Combine(local, "temp.tmp"));
            Expect("list of the temporary file", wanted, before, before == wanted);
            if (!share) ExpectStatus("replace", NtStatus.Success, WindowsFiles.Rename(temp, null, "target.txt", RenameMode.ReplaceOpen));
        }
        if (share) ExpectStatus("replace", NtStatus.Success, Replace(held, RenameMode.Replace));
        var after = Dacl(target.FullName);
        Expect("list under the name after the replace", wanted, after, after == wanted);
        ExpectReplaced(local);
    }

    /// <summary>What the list means: whether it is protected, and its entries. The bookkeeping flags of Windows are left out.</summary>
    private static string Dacl(string path)
    {
        var security = new FileInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(r => $"{r.AccessControlType} {r.IdentityReference} {(int)r.FileSystemRights:X}{(r.IsInherited ? " inherited" : "")}");
        return $"protected={security.AreAccessRulesProtected}; {string.Join("; ", rules)}";
    }

    [Fact]
    public void F23_AShareWithChangeRightOnlyRefusesWriteDac()
    {
        var local = Box.Folder("work");
        var held = Hold(Share(Box.Root, changeOnly: true).Of(local));
        Box.File(local, "temp.tmp");
        foreach (var (what, access, expected) in new[]
        {
            ("without WRITE_DAC", ForChange | Native.FileWriteData, NtStatus.Success),
            ("with READ_CONTROL", ForGuard, NtStatus.Success),
            ("with WRITE_DAC", ForChange | Native.WriteDac, NtStatus.AccessDenied),
        })
        {
            var status = WindowsFiles.Open(held, "temp.tmp", access, Other.All, out var file);
            file.Dispose();
            ExpectStatus($"open {what}", expected, status);
        }
    }
}

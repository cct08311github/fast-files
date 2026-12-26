using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Design 2.4 step 7, 2.6 and 2.7: rename, move and delete through handles.</summary>
[SupportedOSPlatform("windows")]
public sealed class RenameFacts : WindowsFacts
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F11_RenameInTheSameFolder(bool share)
    {
        var (local, seen) = Place(share);
        var held = Hold(seen);
        Box.File(local, "old.txt", "old");
        Box.File(local, "taken.txt", "taken");
        using (var item = Child(held, "old.txt", ForChange))
        {
            ExpectStatus("onto a taken name without replace", NtStatus.ObjectNameCollision,
                WindowsFiles.Rename(item, null, "taken.txt", RenameMode.KeepExisting));
            ExpectStatus("to a free name, simple name and no root", NtStatus.Success,
                WindowsFiles.Rename(item, null, "new.txt", RenameMode.KeepExisting));
            Expect("names", "[new.txt][taken.txt]", Names(local), Names(local) == "[new.txt][taken.txt]");
            ExpectStatus("case only, without replace", NtStatus.Success, WindowsFiles.Rename(item, null, "NEW.txt", RenameMode.KeepExisting));
        }
        Expect("names after the case change", "[NEW.txt][taken.txt]", Names(local), Names(local) == "[NEW.txt][taken.txt]");
        var text = Text(held, "taken.txt");
        Expect("the taken file", "taken", text, text == "taken");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F12_MoveIntoAnotherHeldFolder(bool share)
    {
        var (local, seen) = Place(share);
        var from = Box.Folder("work", "from");
        var to = Box.Folder("work", "to");
        Box.File(from, "file.txt");
        var source = Hold(Path.Combine(seen, "from"));
        var target = Hold(Path.Combine(seen, "to"));
        Note("final path of the held target", FinalPath(target));
        using var item = Child(source, "file.txt", ForChange);

        var status = WindowsFiles.Rename(item, target, "file.txt", RenameMode.KeepExisting);
        var moved = File.Exists(Path.Combine(to, "file.txt"));
        var stayed = File.Exists(Path.Combine(from, "file.txt"));
        if (!share) ExpectStatus("with RootDirectory", NtStatus.Success, status);
        else Note("with RootDirectory over the share", Status(status));
        Expect("after RootDirectory: moved when it succeeded, untouched when refused", "yes",
            $"status {Status(status)}, moved {moved}, stayed {stayed}", NtStatus.Ok(status) ? moved && !stayed : stayed && !moved);

        if (moved) ExpectStatus("back by full name", NtStatus.Success, WindowsFiles.RenameByFullName(item, source,
            "file.txt", RenameMode.KeepExisting));
        status = WindowsFiles.RenameByFullName(item, target, "file.txt", RenameMode.KeepExisting);
        ExpectStatus("by the full name, no root", NtStatus.Success, status);
        Expect("file is in the target", "yes", File.Exists(Path.Combine(to, "file.txt")) ? "yes" : "no", File.Exists(Path.Combine(to, "file.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F13_RenamingOneHardLinkOntoAnotherRemovesAName(bool share)
    {
        var (local, seen) = Place(share);
        var first = Box.File(local, "a.txt", "one file");
        Other.HardLink(Path.Combine(local, "b.txt"), first);
        var held = Hold(seen);
        uint status;
        using (var item = Child(held, "a.txt", ForChange)) status = WindowsFiles.Rename(item, null, "b.txt", RenameMode.KeepExisting);
        Expect("rename a onto b without replace", "succeeds and a name is gone (the trap)", $"status {Status(status)}, names {Names(local)}",
            NtStatus.Ok(status) && Names(local) == "[b.txt]");
    }

    [Theory]
    [InlineData(false, "junction")]
    [InlineData(true, "junction")]
    [InlineData(false, "folder symlink")]
    [InlineData(true, "folder symlink")]
    [InlineData(false, "file symlink")]
    [InlineData(true, "file symlink")]
    public void F14_RenameAndDeleteActOnTheLinkItself(bool share, string kind)
    {
        var (local, seen) = Place(share);
        var target = Box.Folder("target");
        var kept = Box.File(target, "keep.txt", "keep");
        var link = Path.Combine(local, "link");
        if (kind == "junction") Other.Junction(link, target);
        else if (kind == "folder symlink") Directory.CreateSymbolicLink(link, target);
        else File.CreateSymbolicLink(link, kept);
        var held = Hold(seen);

        var status = WindowsFiles.Open(held, "link", ForChange, Other.All, out var item);
        using (item)
        {
            ExpectStatus("open the link itself", NtStatus.Success, status);
            var stamp = Stamp(item);
            Expect("it is a link", "yes", $"tag {Status(stamp.ReparseTag)}", stamp.IsLink);
            ExpectStatus("rename it", NtStatus.Success, WindowsFiles.Rename(item, null, "renamed", RenameMode.KeepExisting));
            ExpectStatus("delete it", NtStatus.Success, WindowsFiles.Delete(item));
        }
        Expect("the link is gone", "[]", Names(local), Names(local) == "[]");
        var whole = File.Exists(kept) && File.ReadAllText(kept) == "keep";
        Expect("what it pointed to", "unchanged", whole ? "unchanged" : "CHANGED", whole);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F15_WhatDeletingByHandleRefusesAndLeavesVisible(bool share)
    {
        var (local, seen) = Place(share);
        var full = Box.Folder("work", "full");
        Box.File(full, "inside.txt");
        var readOnly = Box.File(local, "read only.txt");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var open = Box.File(local, "open.txt");
        var held = Hold(seen);

        foreach (var (name, expected) in new[] { ("full", NtStatus.DirectoryNotEmpty), ("read only.txt", NtStatus.CannotDelete) })
        {
            using var item = Child(held, name, ForChange);
            ExpectStatus($"delete \"{name}\"", expected, WindowsFiles.Delete(item));
        }

        ExpectError("another program reads and shares delete", 0, Other.Open(open, Native.FileReadData, Other.All, out var reader));
        using (reader)
        {
            using (var item = Child(held, "open.txt", ForChange)) ExpectStatus("delete while it is read", NtStatus.Success, WindowsFiles.Delete(item));
            var listed = Names(local).Contains("[open.txt]", StringComparison.Ordinal);
            Expect("name while still open (no POSIX delete)", "still listed", listed ? "still listed" : "gone", listed);
            var status = WindowsFiles.Open(held, "open.txt", Native.FileReadAttributes, Other.All, out var again);
            again.Dispose();
            ExpectStatus("open it again", NtStatus.DeletePending, status);
        }
        var gone = !Names(local).Contains("[open.txt]", StringComparison.Ordinal);
        Expect("after the last handle closed", "gone", gone ? "gone" : "still listed", gone);
    }
}

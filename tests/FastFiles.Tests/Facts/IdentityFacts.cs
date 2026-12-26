using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Design 2.2 and 2.8: FileIdInfo tells two names of one file apart from two files, also over a share.</summary>
[SupportedOSPlatform("windows")]
public sealed class IdentityFacts : WindowsFacts
{
    private ItemStamp StampOf(string folder, string name)
    {
        using var held = Hold(folder);
        using var file = Child(held, name, Native.FileReadAttributes);
        return Stamp(file);
    }

    [Fact]
    public void F09_OneFileHasOneIdByEveryWayToIt()
    {
        var work = Box.Folder("work");
        var file = Box.File(work, "file.txt");
        Box.File(work, "same content.txt");
        Other.HardLink(Path.Combine(work, "hard link.txt"), file);
        var junction = Path.Combine(Box.Root, "junction");
        Other.Junction(junction, work);
        var share = Share(Box.Root);
        var subst = Keep(new Subst(work));

        var direct = StampOf(work, "file.txt");
        Expect("id on the disk", "known", direct.Id.ToString(), direct.Id.IsKnown);
        foreach (var (way, folder, name) in new[]
        {
            (@"\\localhost share", share.Of(work), "file.txt"), ("subst drive", subst.Drive + @"\", "file.txt"),
            ("junction in the path", junction, "file.txt"), ("hard link", work, "hard link.txt"),
        })
        {
            var other = StampOf(folder, name);
            Expect($"id by {way}", $"{direct.Id.Volume:X}:{direct.Id.File:X}", $"{other.Id.Volume:X}:{other.Id.File:X}",
                other.Id.IsSameAs(direct.Id));
        }
        var served = StampOf(share.Of(work), "file.txt").Id.OnServer;
        Expect("a file of this computer is seen as on a server", "disk False, share True",
            $"disk {direct.Id.OnServer}, share {served}", !direct.Id.OnServer && served);
        var second = StampOf(work, "same content.txt");
        Expect("id of another file", "different", second.Id.ToString(), second.Id.IsKnown && second.Id != direct.Id);
        Expect("links of the hard linked file", "2", direct.Links.ToString(), direct.Links == 2);
        var folderHere = StampOf(Box.Root, "work").Id;
        using var viaShare = Hold(share.Of(work));
        Expect("id of a held folder over the share", folderHere.ToString(), Stamp(viaShare).Id.ToString(),
            Stamp(viaShare).Id.IsSameAs(folderHere));
    }

    [Fact]
    public void F10_SharingKeepsAHeldSourceUnchanged()
    {
        var work = Box.Folder("work");
        var file = Box.File(work, "source.txt");
        var share = Share(Box.Root);
        var held = Hold(work);
        // The source of a copy as designed: read data and attributes and security, share reading only.
        var source = Keep(Child(held, "source.txt", Native.FileReadData | Native.FileReadAttributes | Native.ReadControl, Native.ShareRead));
        foreach (var (way, path) in new[] { ("here", file), ("by the share", share.Of(file)) })
        {
            ExpectError($"open for writing ({way})", 32, Other.TryOpen(path, Native.FileWriteData));
            ExpectError($"open for delete ({way})", 32, Other.TryOpen(path, Native.Delete));
            ExpectError($"open for reading ({way})", 0, Other.TryOpen(path, Native.FileReadData));
        }
        var other = Box.File(work, "other.txt", "other");
        using (var mover = Child(held, "other.txt", ForChange))
        {
            var status = WindowsFiles.Rename(mover, null, "source.txt", RenameMode.Replace);
            ExpectStatus("replacing the held source with another file", NtStatus.AccessDenied, status);
        }
        Expect("both files are still there", "yes", File.Exists(file) && File.Exists(other) ? "yes" : "no", File.Exists(file) && File.Exists(other));
        source.Dispose();
        using (var mover = Child(held, "other.txt", ForChange))
            ExpectStatus("control: the same replace after the hold is let go", NtStatus.Success,
                WindowsFiles.Rename(mover, null, "source.txt", RenameMode.Replace));

        foreach (var (shared, expected) in new[] { (Native.ShareRead, 0), (0u, unchecked((int)0x8007_0020)) })
        {
            ExpectError($"another program opens for writing, sharing {shared}", 0, Other.Open(file, Native.FileWriteData, shared, out var writer));
            using (writer)
            {
                var status = WindowsFiles.Open(held, "source.txt", Native.FileReadData, Native.ShareRead, out var refused);
                refused.Dispose();
                ExpectStatus($"hold of the file being written, writer shares {shared}", NtStatus.SharingViolation, status);
                // Decision 3: such a file may still be copied, without the hold.
                var result = Other.Copy(file, Path.Combine(work, $"copy {shared}.txt"));
                Expect($"CopyFile2 of the file being written, writer shares {shared}", Status((uint)expected), Status((uint)result), result == expected);
            }
        }
    }
}

using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Design 2.1: what holding a folder by handle protects, and what it does not.</summary>
[SupportedOSPlatform("windows")]
public sealed class HeldFolderFacts : WindowsFacts
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F01_HeldFolderAndItsAncestorsStay(bool share)
    {
        var (local, seen) = Place(share);
        var held = Box.Folder("work", "outer", "held");
        var outer = Path.GetDirectoryName(held)!;
        var handle = Hold(Path.Combine(seen, "outer", "held"));
        (string, string)[] ways = share ? [("on the server", local), ("through the share", seen)] : [("here", local)];
        foreach (var (who, root) in ways)
        {
            var folder = Path.Combine(root, "outer", "held");
            var above = Path.Combine(root, "outer");
            ExpectError($"rename of the held folder ({who})", 32, Other.Move(folder, folder + " moved"));
            ExpectError($"rename of its parent ({who})", 5, Other.Move(above, above + " moved"));
            ExpectError($"rename of its grandparent ({who})", 5, Other.Move(root, root + " moved"));
            ExpectError($"removal of the held empty folder ({who})", 32, Other.RemoveFolder(folder));
        }
        Expect("folder still there", "yes", Directory.Exists(held) ? "yes" : "no", Directory.Exists(held));

        handle.Dispose();
        // The same paths, with nothing holding the folder.
        foreach (var (who, root) in ways)
        {
            var folder = Path.Combine(root, "outer", "held");
            foreach (var (what, path) in new[] { ("the folder", folder), ("its parent", Path.Combine(root, "outer")), ("its grandparent", root) })
            {
                ExpectError($"control: rename of {what} ({who})", 0, Soon(() => Other.Move(path, path + " moved")));
                ExpectError($"control: and back ({who})", 0, Soon(() => Other.Move(path + " moved", path)));
            }
            ExpectError($"control: removal of the empty folder ({who})", 0, Soon(() => Other.RemoveFolder(folder)));
            Directory.CreateDirectory(held);
        }
    }

    // A share client may keep a folder open a little longer than the program did.
    private static int Soon(Func<int> action)
    {
        var error = action();
        for (var i = 0; i < 40 && error != 0; i++, error = action()) Thread.Sleep(500);
        return error;
    }

    [Fact]
    public void F02_AnAttributeOnlyHandleProtectsNothing()
    {
        var folder = Box.Folder("held");
        ExpectError("open with FILE_READ_ATTRIBUTES, share nothing", 0, Other.Open(folder, Native.FileReadAttributes, 0, out var handle));
        using (handle) ExpectError("rename while only that handle is open", 0, Other.Move(folder, folder + " moved"));
    }

    [Fact]
    public void F03_WriteMustStaySharedForARenameIntoTheFolder()
    {
        var target = Box.Folder("target");
        var first = Box.File(Box.Root, "first.txt");
        var second = Box.File(Box.Root, "second.txt");
        var handle = Hold(target);
        ExpectError("move into the folder held as designed (share read and write)", 0, Other.Move(first, Path.Combine(target, "first.txt")));
        handle.Dispose();
        ExpectError("hold that shares only reading", 0,
            Other.Open(target, Native.FileListDirectory | Native.FileTraverse, Native.ShareRead, out var strict));
        using (strict)
        {
            var error = Other.Move(second, Path.Combine(target, "second.txt"));
            Expect("move into the folder while writing is not shared", "refused (32)", $"error {error}", error == 32);
        }
    }

    [Fact]
    public void F04_ARetargetedJunctionAboveDoesNotMoveTheHandle()
    {
        Box.File(Box.Folder("first", "sub"), "file.txt", "first");
        Box.File(Box.Folder("second", "sub"), "file.txt", "second");
        var link = Path.Combine(Box.Root, "link");
        Other.Junction(link, Path.Combine(Box.Root, "first"));
        var held = Hold(Path.Combine(link, "sub"));
        ExpectError("removal of the junction above the held folder", 0, Other.RemoveFolder(link));
        Other.Junction(link, Path.Combine(Box.Root, "second"));
        var text = Text(held, "file.txt");
        Expect("child opened through the held handle", "first", text, text == "first");
        var path = FinalPath(held);
        Expect("final path of the handle", @"ends with \first\sub", path, path.EndsWith(@"\first\sub", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("write attributes", 0x100u)]
    [InlineData("write data", 0x2u)]
    public void F05_AnEmptyHeldFolderCanBecomeAJunctionAndItsTagShowsIt(string with, uint access)
    {
        var folder = Box.Folder("held");
        var elsewhere = Box.Folder("elsewhere");
        var held = Hold(folder);
        ExpectError($"junction set on the held empty folder with {with}", 0, Other.MakeJunction(folder, elsewhere, access));
        var stamp = Stamp(held);
        Expect("tag read again on the held handle", "mount point 0xA0000003", Status(stamp.ReparseTag),
            stamp.ReparseTag == 0xA000_0003 && stamp.IsLink);

        // What would happen to a temporary file made now; the design checks the tag and stops before.
        var status = WindowsFiles.Open(held, "later.tmp", Native.FileWriteData, Other.All, out var file, Native.FileCreate);
        file.Dispose();
        Note("create through the held handle after the change",
            $"status {Status(status)}, in the junction's target: {File.Exists(Path.Combine(elsewhere, "later.tmp"))}");
        var error = WindowsFiles.FinalPath(held, out var path);
        Note("final path after the change", $"error {error}, {path}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F06_ATemporaryFileInTheHeldFolderStopsTheJunction(bool share)
    {
        var (local, seen) = Place(share);
        var elsewhere = Box.Folder("elsewhere");
        var held = Hold(seen);
        Make(held, "~ff-test.tmp", "x");
        var error = Other.MakeJunction(local, elsewhere);
        Expect("junction set on the folder that holds the temporary file", "refused (145, not empty)", $"error {error}", error == 145);
        var tag = Stamp(held).ReparseTag;
        Expect("tag of the held folder", "0x00000000", Status(tag), tag == 0);
    }
}

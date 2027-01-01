using System.Runtime.Versioning;
using System.Text;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>What unpacking and packing an archive rely on: new items made only from held handles.</summary>
[SupportedOSPlatform("windows")]
public sealed class ArchiveFacts : WindowsFacts
{
    private readonly IFileSystem _files = new WindowsFileSystem();

    private IHeld Folder(string path)
    {
        var error = _files.HoldFolder(path, out var folder);
        Assert.True(error.Ok, $"Could not hold {path}: {error}");
        return Keep(folder!);
    }

    private IHeld MakeFolder(IHeld into, string name)
    {
        var error = _files.CreateFolder(into, name, out var made);
        Expect($"folder {name} made from a held handle", "None", $"{error.Kind} {error.Code}", error.Ok);
        Assert.True(error.Ok);
        return Keep(made!);
    }

    private IHeld MakeFile(IHeld into, string name)
    {
        var error = _files.CreateFile(into, name, out var made);
        Expect($"file {name} made from a held handle", "None", $"{error.Kind} {error.Code}", error.Ok);
        Assert.True(error.Ok);
        return Keep(made!);
    }

    private IHeld Opened(IHeld folder, string name, Use use)
    {
        var error = _files.Open(folder, name, use, out var item);
        Assert.True(error.Ok, $"Could not open {name}: {error}");
        return Keep(item!);
    }

    private void ExpectKind(string what, FsKind expected, FsError observed) =>
        Expect(what, $"{expected}", $"{observed.Kind} {observed.Code}", observed.Kind == expected);

    private void Put(IHeld file, long at, byte[] bytes) =>
        ExpectKind($"write of {bytes.Length} bytes at {at}", FsKind.None, _files.Write(file, at, bytes));

    private void Fill(IHeld into, string name, string content)
    {
        using var file = MakeFile(into, name);
        Put(file, 0, Encoding.UTF8.GetBytes(content));
    }

    private void ExpectText(string what, string path, string expected)
    {
        var text = File.ReadAllText(path);
        Expect(what, expected, text, text == expected);
    }

    private void ExpectRefused(string what, FsError error)
    {
        Expect(what, "AccessDenied 0xC0000022", $"{error.Kind} 0x{error.Code:X8}",
            error == new FsError(FsKind.AccessDenied, unchecked((int)NtStatus.AccessDenied)));
    }

    [Fact]
    public void F133_AFolderFilledThroughItsHandlesIsRenamedWhenAllInItIsClosed()
    {
        var work = Box.Folder("work");
        Box.File(Box.Folder("work", "taken"), "other.txt", "other");
        var parent = Folder(work);
        var name = $"~ff-{Guid.NewGuid():N}.tmp";
        var temporary = MakeFolder(parent, name);
        Fill(temporary, "a.txt", "first");
        using (var sub = MakeFolder(temporary, "sub")) Fill(sub, "b.txt", "second");

        ExpectKind("rename to a name that is taken", FsKind.NameTaken, _files.Rename(temporary, null, "taken"));
        var names = Names(work);
        Expect("both folders after the refusal", $"[taken][{name}]", names, names == $"[taken][{name}]");
        ExpectText("the folder with the name, unchanged", Path.Combine(work, "taken", "other.txt"), "other");
        ExpectText("the temporary folder, unchanged", Path.Combine(work, name, "a.txt"), "first");

        // Each of the two hindrances alone: all else in the folder is closed.
        using (new FileStream(Path.Combine(work, name, "sub", "b.txt"), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete))
            ExpectRefused("rename while another program has a file in it open", _files.Rename(temporary, null, "final"));
        ExpectKind("rename with only the temporary folder held", FsKind.None, _files.Rename(temporary, null, "final"));
        using (MakeFolder(temporary, "held"))
            ExpectRefused("rename while the handle of a subfolder is open", _files.Rename(temporary, null, "final 2"));
        ExpectKind("rename after that handle is closed", FsKind.None, _files.Rename(temporary, null, "final 2"));

        ExpectText("file in the renamed folder", Path.Combine(work, "final 2", "a.txt"), "first");
        ExpectText("file in its subfolder", Path.Combine(work, "final 2", "sub", "b.txt"), "second");
    }

    [Fact]
    public void F134_ANewFileIsWrittenMarkedAndTimedThroughItsHandle()
    {
        var work = Box.Folder("work");
        var path = Path.Combine(work, "made.bin");
        var folder = Folder(work);
        var file = MakeFile(folder, "made.bin");
        ExpectError("another program reads it", 0, Other.TryOpen(path, Native.FileReadData));
        ExpectError("another program opens it to write", 32, Other.TryOpen(path, Native.FileWriteData));
        ExpectError("another program deletes it", 32, Other.DeleteFile(path));

        const string stream = ":Zone.Identifier:$DATA", mark = "[ZoneTransfer]\r\nZoneId=3\r\n";
        ExpectKind("named stream written on the held file", FsKind.None,
            _files.WriteStream(file, stream, Encoding.ASCII.GetBytes(mark)));
        var listed = _files.Streams(file, out var streams);
        Expect("the stream is listed", stream, $"{listed.Kind} {string.Join(' ', streams.Select(s => s.Name))}",
            listed.Ok && streams.Any(s => s.Name == stream && s.Size == mark.Length));
        ExpectKind("the same stream made again", FsKind.NameTaken, _files.WriteStream(file, stream, "x"u8));

        var content = new byte[18 << 20];
        new Random(1).NextBytes(content);
        Put(file, 0, content[..(1 << 20)]);
        Put(file, 1 << 20, content[(1 << 20)..]);
        Assert.True(Assert.IsType<WindowsFileSystem.Held>(file).HeldFor(Use.Finish));
        // The end would exceed Int64. The whole write must be refused before the first byte.
        var overflow = _files.Write(file, long.MaxValue - 1, "ab"u8);
        Expect("write beyond the largest file", "DiskFull before Windows", $"{overflow.Kind} {overflow.Code}",
            overflow == new FsError(FsKind.DiskFull));

        var modified = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).Ticks;
        ExpectKind("modification time set", FsKind.None, _files.SetBasic(file, FileAttributes.Archive, modified));
        ExpectKind("new file flushed", FsKind.None, _files.Flush(file));
        var read = _files.Stamp(file, out var before);
        Assert.True(read.Ok, $"No stamp: {read}");
        Assert.Equal(content.LongLength, before!.Size);
        file.Dispose();

        using (var reader = Opened(folder, "made.bin", Use.Read))
        {
            Assert.True(Assert.IsType<WindowsFileSystem.Held>(reader).HeldFor(Use.Read));
            ExpectKind("empty write through a reader", FsKind.AccessDenied, _files.Write(reader, 0, []));
            ExpectKind("write through a reader", FsKind.AccessDenied, _files.Write(reader, 0, "x"u8));
        }
        read = _files.Stamp(Opened(folder, "made.bin", Use.Look), out var after);
        Assert.True(read.Ok, $"No stamp: {read}");
        Expect("modification time after closing", $"{modified}", $"{after!.Modified}", after.Modified == modified);
        Expect("archive attribute after closing", "set", $"{after.Attributes}", after.Attributes.HasFlag(FileAttributes.Archive));
        Note("change time before and after closing", before!.Changed == after.Changed ? "the same" : "not the same");
        var same = File.ReadAllBytes(path).AsSpan().SequenceEqual(content);
        Expect("content of the two writes", "as written", same ? "as written" : "different", same);
        ExpectText("content of the stream", path + ":Zone.Identifier", mark);
    }

    [Fact]
    public void F135_ANameThatIsThereIsNeverTaken()
    {
        var work = Box.Folder("work");
        Box.File(work, "file.txt", "kept");
        Box.File(Box.Folder("work", "dir"), "inside.txt", "inside");
        const string longName = "a rather long file name.txt";
        var shortName = Path.GetFileName(Other.ShortPath(Box.File(work, longName, "long")));
        if (shortName.Length == 0) Assert.Fail("GetShortPathNameW failed for the long file name.");
        var independent = shortName.Equals(longName, StringComparison.OrdinalIgnoreCase);
        if (independent)
        {
            Note("ZIP coverage gap: 8.3 alias creation", "no short alias; testing an independent name only");
            shortName = "SAMPLE~1.TXT";
            Box.File(work, shortName, "short");
        }
        var folder = Folder(work);
        var before = Names(work);

        string[] names = ["file.txt", "FILE.TXT", "dir", "Dir", shortName];
        foreach (var name in names)
        {
            var error = _files.CreateFile(folder, name, out var made);
            made?.Dispose();
            ExpectKind($"new file named {name}", FsKind.NameTaken, error);
        }
        foreach (var name in names)
        {
            var error = _files.CreateFolder(folder, name, out var made);
            made?.Dispose();
            ExpectKind($"new folder named {name}", FsKind.NameTaken, error);
        }
        var after = Names(work);
        Expect("names after the refusals", before, after, after == before);
        ExpectText("the file of the name", Path.Combine(work, "file.txt"), "kept");
        ExpectText("the file in the folder of the name", Path.Combine(work, "dir", "inside.txt"), "inside");
        ExpectText("the file of the long name", Path.Combine(work, longName), "long");
        ExpectText(independent ? "independent short name" : "8.3 alias of the long name",
            Path.Combine(work, shortName), independent ? "short" : "long");
    }

    [Fact]
    public void F136_TheFreeSpaceOfAHeldFolderIsThatOfTheDrive()
    {
        var work = Box.Folder("work");
        var error = _files.FreeSpace(Folder(work), out var bytes);
        var drive = new DriveInfo(Path.GetPathRoot(work)!).AvailableFreeSpace;
        ExpectKind("free space asked of a held folder", FsKind.None, error);
        Expect("some space", "more than 0", $"{bytes}", bytes > 0);
        Expect("near what the drive says", $"{drive} within 1 GB", $"{bytes}", Math.Abs(bytes - drive) <= 1L << 30);
    }

    [Fact]
    public void F137_AClosedFolderIsOpenedAgainAndEmptiedAndRemovedByHandles()
    {
        var work = Box.Folder("work");
        var parent = Folder(work);
        using (var made = MakeFolder(parent, "own")) Fill(made, "child.txt", "child");

        var folder = Opened(parent, "own", Use.ChangeFolder);
        var child = Opened(folder, "child.txt", Use.ChangeFile);
        ExpectKind("removal of the folder that holds a file", FsKind.NotEmpty, _files.Delete(folder));
        ExpectKind("removal of the file", FsKind.None, _files.Delete(child));
        child.Dispose();
        ExpectKind("removal of the empty folder", FsKind.None, _files.Delete(folder));
        folder.Dispose();
        var names = Names(work);
        Expect("nothing left", "[]", names, names == "[]");
    }
}

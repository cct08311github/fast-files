using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>The operations themselves on NTFS and through a share, from the listing to the result.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class OperationFacts : WindowsFacts
{
    private static readonly Answers Nothing = new(new Dictionary<int, ConflictChoice>());
    private readonly MemoryJournal _journal = new();
    private FileOperations? _operations;
    private FileOperations Operations => _operations ??= FileOperations.ForWindows(_journal);

    private static Selection Choose(string folder, params string[] names)
    {
        var listing = FolderReader.Read(folder, new SortOrder(SortColumn.Name, false), null, default);
        var indexes = names.Select(n => Enumerable.Range(0, listing.Count).First(i => listing[i].Name == n));
        var selection = Selection.From(listing, indexes, out var why);
        Assert.True(selection is not null, $"Nothing selected in {folder}: {why}, {listing.Problem}");
        return selection!;
    }

    private OperationPlan Plan(OperationRequest request) => Operations.Prepare(request, default);

    private OperationResult Do(OperationRequest request, Answers? answers = null) =>
        Operations.Execute(Plan(request), answers ?? Nothing, null, default);

    private static OperationRequest Renaming(string folder, string from, string to) =>
        new(OperationKind.Rename, Choose(folder, from), null, to);

    private ItemResult ExpectItem(string what, Outcome outcome, Reason reason, OperationResult result)
    {
        var item = result.Items[0];
        Expect(what, $"{outcome}, {reason}", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}",
            item.Outcome == outcome && item.Reason == reason);
        return item;
    }

    private void ExpectNames(string what, string folder, params string[] names)
    {
        var expected = "[" + string.Join("][", names.Order(StringComparer.Ordinal)) + "]";
        var observed = Names(folder);
        Expect(what, expected, observed, observed == expected);
    }

    private ItemResult ExpectUndo(string what, ItemResult done)
    {
        Expect($"{what}: undo offered", "yes", done.Undo is null ? "no" : "yes", done.Undo is not null);
        if (done.Undo is { } found)
        {
            // Both stamps, so that a refusal shows which part of the item changed since the operation.
            var error = new WindowsFileSystem().LookAt(WindowsFiles.Join(found.TargetFolder.FinalPath, found.TargetName), out var now);
            Note($"{what}: stamp in the undo record", $"{found.Result}");
            Note($"{what}: stamp before taking back", error.Ok ? $"{now}" : $"error {error.Code}");
        }
        Assert.NotNull(done.Undo);
        return ExpectItem($"{what}: taken back", Outcome.Done, Reason.None, Operations.Undo(done.Undo, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F33_RenameAndUndo(bool share)
    {
        var (local, seen) = Place(share);
        Box.File(local, "a.txt", "content");
        Box.File(local, "中文 名稱.txt", "中文");
        Directory.CreateDirectory(Path.Combine(local, "dir"));
        Box.File(Path.Combine(local, "dir"), "inside.txt");
        File.SetAttributes(Box.File(local, "locked.txt"), FileAttributes.ReadOnly);
        string[] all = ["a.txt", "中文 名稱.txt", "dir", "locked.txt"];

        foreach (var (from, to) in new[] { ("a.txt", "b.txt"), ("a.txt", "A.TXT"), ("中文 名稱.txt", "新名稱.txt"), ("dir", "目錄"), ("locked.txt", "still locked.txt") })
        {
            var done = ExpectItem($"rename {from} to {to}", Outcome.Done, Reason.None, Do(Renaming(seen, from, to)));
            ExpectNames($"after {from} to {to}", local, [.. all.Select(n => n == from ? to : n)]);
            ExpectUndo($"{from} to {to}", done);
            ExpectNames($"after taking back {to}", local, all);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F34_ANewFolderAndItsUndo(bool share)
    {
        var (local, seen) = Place(share);
        var request = new OperationRequest(OperationKind.CreateFolder, null, seen, "新資料夾");
        var made = ExpectItem("new folder", Outcome.Done, Reason.None, Do(request));
        Assert.NotNull(made.Undo);
        ExpectNames("after it", local, "新資料夾");
        ExpectItem("the same name again", Outcome.Refused, Reason.NameTaken, Do(request));
        var file = Box.File(Path.Combine(local, "新資料夾"), "late.txt");
        ExpectItem("undo of a folder that got a file", Outcome.Refused, Reason.SourceChanged, Operations.Undo(made.Undo!, default));
        File.Delete(file);
        Directory.Delete(Path.Combine(local, "新資料夾"));
        // A record that nothing has tried yet, so that only what happened to the folder can refuse it.
        var touched = ExpectItem("a folder to be touched", Outcome.Done, Reason.None, Do(request));
        Assert.NotNull(touched.Undo);
        // Long enough for the times of the folder to differ from those in the record.
        Thread.Sleep(100);
        File.Delete(Box.File(Path.Combine(local, "新資料夾"), "late.txt"));
        ExpectItem("undo of a folder that something happened to", Outcome.Refused, Reason.SourceChanged,
            Operations.Undo(touched.Undo, default));
        Directory.Delete(Path.Combine(local, "新資料夾"));
        var fresh = ExpectItem("another new folder", Outcome.Done, Reason.None, Do(request));
        var taken = ExpectUndo("new folder", fresh);
        var saved = taken.Retention;
        Assert.NotNull(saved?.Restore);
        var reserved = saved.Restore.TargetName;
        Assert.NotEqual("新資料夾", reserved);
        Assert.Equal(WindowsFiles.Join(fresh.Undo!.TargetFolder.FinalPath, reserved), saved.Location);
        ExpectNames("after the undo", local, reserved);
        Assert.False(Directory.Exists(Path.Combine(local, "新資料夾")));
        Assert.True(Files.LookAt(saved.Location!, out var retained).Ok && retained!.Id.IsSameAs(fresh.Undo.Result.Id));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(local, reserved)));

        // A folder can have a data stream of its own without having a single child.
        var kept = ExpectItem("folder for a named stream", Outcome.Done, Reason.None, Do(request));
        Assert.NotNull(kept.Undo);
        ExpectItem("restore with original name occupied", Outcome.Refused, Reason.NameTaken, Operations.Undo(saved.Restore, default));
        ExpectNames("after refusing to overwrite the new owner", local, reserved, "新資料夾");
        var parent = HeldFolder(seen);
        using (var empty = Item(parent, "新資料夾", Use.ChangeFolder))
        {
            var error = Files.Streams(empty, out var found);
            Expect("streams of an empty folder", "none", $"error {error.Code}, {found.Count} streams",
                error.Ok && found.Count == 0);
        }
        var path = Path.Combine(local, "新資料夾") + ":note";
        byte[] content = [2, 5, 7];
        File.WriteAllBytes(path, content);
        using (var folder = Item(parent, "新資料夾", Use.ChangeFolder))
        {
            var error = Files.Streams(folder, out var found);
            Expect("data stream of a folder", "note, 3 bytes", $"error {error.Code}, {string.Join(", ", found)}",
                error.Ok && found is [{ Name: ":note:$DATA", Size: 3 }]);
        }
        ExpectItem("undo with a folder stream", Outcome.Refused, Reason.SourceChanged, Operations.Undo(kept.Undo, default));
        Assert.Equal(content, File.ReadAllBytes(path));

        // Observe stream sharing independently of the normal create and undo above.
        var sample = Directory.CreateDirectory(Path.Combine(local, "sharing")).FullName;
        foreach (var write in new[] { false, true })
        {
            var shareMode = Native.ShareRead | (write ? Native.ShareWrite : 0u);
            using var held = Child(((WindowsFileSystem.Held)parent).Handle, "sharing", ForChange, shareMode);
            var stream = sample + (write ? ":second" : ":first");
            try
            {
                using (var opened = new FileStream(stream, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    opened.Write(content);
                Note($"folder shares writes: {write}, creating a separate stream", "allowed");
            }
            catch (IOException e)
            {
                Note($"folder shares writes: {write}, creating a separate stream", $"error {e.HResult & 0xffff}");
            }
        }
    }

    [Fact]
    public void F46_TheAccessListOfALinkIsItsOwn()
    {
        var local = Box.Folder("links");
        var target = Box.Folder("pointed at");
        Other.Junction(Path.Combine(local, "link"), target);
        // Everyone may only read the folder that the link points at; the link keeps what it was made with.
        Run.PowerShell("icacls $env:FF_PATH /inheritance:r /grant '*S-1-1-0:(OI)(CI)(RX)' /grant '*S-1-5-32-544:(OI)(CI)(F)' | Out-Null",
            ("FF_PATH", target));
        var files = new WindowsFileSystem();
        Assert.True(files.HoldFolder(local, out var folder).Ok);
        using (folder)
        {
            Assert.True(files.Open(folder!, "link", Use.Look, out var link).Ok);
            using (link)
            {
                Assert.True(files.Open(folder!, "link", Use.ChangeFile, out var own).Ok);
                using (own)
                {
                    var (seen, expected) = (files.ReadAccess(link!), files.ReadAccess(own!));
                    var text = (AccessList? list) => list is null ? "none" : string.Join(" ", list.Aces);
                    Expect("list read through a handle without the right to read it", text(expected), text(seen),
                        seen is not null && expected is not null && text(seen) == text(expected));
                    using var held = new WindowsFileSystem.Held(Hold(target));
                    var pointed = files.ReadAccess(held);
                    Expect("and it is not that of the folder it points at", "both read, different", $"{text(seen)} / {text(pointed)}",
                        seen is not null && pointed is not null && text(seen) != text(pointed));
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F35_RenameRefusesWhatIsNotAsSeen(bool share)
    {
        var (local, seen) = Place(share);
        var file = Box.File(local, "a.txt", "first");
        var plan = Plan(Renaming(seen, "a.txt", "b.txt"));
        File.Delete(file);
        Box.File(local, "a.txt", "another, longer");
        ExpectItem("a file replaced after the listing", Outcome.Refused, Reason.SourceChanged, Operations.Execute(plan, Nothing, null, default));
        ExpectNames("nothing renamed", local, "a.txt");

        var request = Renaming(seen, "a.txt", "b.txt");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            ExpectItem("a file that is open for writing", Outcome.Refused, Reason.InUse, Do(request));
        ExpectNames("still not renamed", local, "a.txt");

        var held = Hold(seen);
        Make(held, "taken.txt", "x");
        ExpectItem("onto a name that is taken", Outcome.Refused, Reason.NameTaken, Do(Renaming(seen, "a.txt", "taken.txt")));

        var deep = Box.Root;
        for (var i = 0; i < 6; i++) deep = Path.Combine(deep, new string('長', 50) + i);
        Directory.CreateDirectory(deep);
        Box.File(deep, "深.txt");
        var deepSeen = share ? Share(Box.Root).Of(deep) : deep;
        var done = ExpectItem("rename below a path of over 260 characters", Outcome.Done, Reason.None, Do(Renaming(deepSeen, "深.txt", "深2.txt")));
        ExpectNames("after it", deep, "深2.txt");
        ExpectUndo("deep", done);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F36_AFolderSwappedForAJunctionGetsNothing(bool share)
    {
        var (local, seen) = Place(share);
        var elsewhere = Box.Folder("elsewhere");
        var target = Directory.CreateDirectory(Path.Combine(local, "empty")).FullName;
        var plan = Plan(new(OperationKind.CreateFolder, null, Path.Combine(seen, "empty"), "new"));
        Directory.Delete(target);
        Other.Junction(target, elsewhere);
        var result = Operations.Execute(plan, Nothing, null, default).Items[0];
        // A server resolves the junction itself; either way nothing may be made elsewhere.
        Expect("new folder in a folder swapped for a junction", "not done", $"{result.Outcome}, {result.Reason}", result.Outcome != Outcome.Done);
        ExpectNames("the junction's target", elsewhere);
    }
}

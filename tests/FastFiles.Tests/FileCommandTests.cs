using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class FileCommandTests
{
    private static readonly FileEntry First = new FileEntry("oak.bin", 3, 7, FileAttributes.Normal) { Created = 5 };
    private static readonly FileEntry Second = new FileEntry("fir.bin", 4, 8, FileAttributes.Normal) { Created = 6 };

    private static Listing Rows(params FileEntry[] entries) =>
        Listing.Create(entries, new(SortColumn.Unsorted, false), true, folder: @"C:\forest");

    [Theory]
    [InlineData("file.copy", "F5", false)]
    [InlineData("file.move", "F6", false)]
    [InlineData("file.newfolder", "F7", false)]
    [InlineData("file.rename", "F2", false)]
    [InlineData("file.rename", "Shift+F6", false)]
    [InlineData("file.batchrename", "Ctrl+M", false)]
    [InlineData("folder.compare", "Shift+F2", false)]
    [InlineData("folder.sync", null, false)]
    [InlineData("zip.open", null, false)]
    [InlineData("zip.create", null, false)]
    [InlineData("file.undo", "Ctrl+Z", true)]
    [InlineData("file.clipcopy", "Ctrl+C", true)]
    [InlineData("file.cut", "Ctrl+X", true)]
    [InlineData("file.paste", "Ctrl+V", true)]
    [InlineData("file.restore", null, false)]
    public void ActionsAreDistinctAndEditingKeysStillBelongToTheFilter(string id, string? key, bool edits)
    {
        var command = Assert.Single(Commands.All, c => c.Id == id);
        Assert.False(command.NotYet);
        if (key is not null)
        {
            Assert.Equal(id, Assert.Single(Commands.All, item => item.Keys.Contains(key)).Id);
            Assert.Equal(edits, KeyChord.Parse(key)!.Value.GivesWayToText);
        }
        Assert.True(Launching.IsFileAction(id));
        if (key is null) Assert.Empty(command.Keys);
        foreach (var file in new[] { false, true })
        {
            Assert.Equal(Launching.RaisedReason, Launching.Refusal(true, id, file));
            Assert.Null(Launching.Refusal(false, id, file));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AKeyHeldAcrossWindowsCannotTriggerAnotherFileAction(bool downBefore, bool downNow)
    {
        var key = new HeldKey();
        if (downBefore) Assert.False(key.Down(new object()));
        key.OnActivation(downNow);
        var press = new object();
        Assert.Equal(downNow, key.Down(press));
        Assert.Equal(downNow, key.Down(press));
        Assert.True(key.Down(new object()));
        key.Up();
        Assert.False(key.Down(new object()));
    }

    [Theory]
    [InlineData("seed.lnk", "seed.txt", false, true)]
    [InlineData("seed.txt", "seed.SCR", false, true)]
    [InlineData("seed.msi", "seed.bat", false, true)]
    [InlineData("seed.txt", "seed.exe", false, true)]
    [InlineData("seed", "seed.cmd", false, true)]
    [InlineData("seed.docx", "seed.docx.ps1", false, true)]
    [InlineData("seed.pdf.exe", "seed.pdf", false, true)]
    [InlineData("seed.cmd", "seed.js", false, true)]
    [InlineData("seed.exe", "SEED.EXE", false, false)]
    [InlineData("seed.txt", "seed.md", false, false)]
    [InlineData("seed", "seed.exe", true, false)]
    public void AProgramExtensionChangeNeedsAnExtraConfirmation(string source, string target, bool folder, bool warn) =>
        Assert.Equal(warn, OperationText.ChangesProgramEnding(source, target, folder));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneSelectionChecksTheEntireListingWithoutIndexingEveryName(bool fromChoice)
    {
        var rows = new FileEntry[50_001];
        for (var i = 1; i < rows.Length - 1; i++) rows[i] = Second with { Name = $"fir{i}.bin" };
        rows[0] = First;
        rows[^1] = First with { Name = "OAK.bin" };
        var listing = Rows(rows);
        var choice = new Choice([First], 1);
        Selection? Pick() => fromChoice ? Selection.FromChoice(listing, choice, out _)
            : Selection.From(listing, [0, 0], out _);
        Assert.NotNull(Pick());
        var before = GC.GetAllocatedBytesForCurrentThread();
        var selected = Pick();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Current.TestOutputHelper?.WriteLine($"50,001 rows, from choice {fromChoice}, allocated {allocated} bytes");
        Assert.NotNull(selected);
        var item = Assert.Single(selected.Items);
        Assert.Equal(First.Name, item.Name);
        Assert.True(item.HasCaseTwin);
        Assert.Equal(fromChoice ? choice.SaysLeftOut : null, selected.SaysLeftOut);
        Assert.InRange(allocated, 0, 64 * 1024 - 1);
    }

    [Fact]
    public void CaseTwinsCountEvenBeforeTheChosenRowAndRegardlessOfChoiceOrder()
    {
        var twin = First with { Name = "OAK.bin" };
        var listing = Rows(First, Second, twin);
        var later = Selection.FromChoice(listing, new([twin], 0), out _);
        Assert.True(Assert.Single(later!.Items).HasCaseTwin);
        var both = Selection.FromChoice(listing, new([twin, Second, First], 0), out _);
        Assert.Equal([twin.Name, Second.Name, First.Name], both!.Items.Select(i => i.Name));
        Assert.Equal([true, false, true], both.Items.Select(i => i.HasCaseTwin));
        Assert.True(Assert.Single(Selection.From(Rows(First, First), [0], out _)!.Items).HasCaseTwin);
        Assert.False(Assert.Single(Selection.From(listing, [1, 1], out _)!.Items).HasCaseTwin);
    }

    [Fact]
    public void SelectionPreservesOrderAndCaseAndReportsHiddenMarks()
    {
        var twin = First with { Name = "OAK.bin" };
        var listing = Rows(First, Second, twin);
        var choice = new Choice([Second, First], 1);
        var answer = Selection.FromChoice(listing, choice, out var reason);
        Assert.Equal(Reason.None, reason);
        Assert.NotNull(answer);
        choice.Items[1] = twin;
        Assert.Equal(@"C:\forest", answer.Folder);
        Assert.Collection(answer.Items, row =>
        {
            Assert.Equal(Second.Name, row.Name);
            Assert.False(row.HasCaseTwin);
        }, row =>
        {
            Assert.Equal(First.Name, row.Name);
            Assert.Equal(First.Created, row.Created);
            Assert.True(row.HasCaseTwin);
        });
        Assert.Contains("1 個", choice.SaysLeftOut);
        Assert.Equal(choice.SaysLeftOut, answer.SaysLeftOut);
        Assert.Null(Selection.From(listing, [0], out _)!.SaysLeftOut);
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("ambiguous")]
    [InlineData("duplicate")]
    [InlineData("renamed")]
    [InlineData("created")]
    [InlineData("modified")]
    [InlineData("size")]
    [InlineData("folder")]
    [InlineData("different case")]
    [InlineData("invalid count")]
    [InlineData("too many hidden")]
    public void StaleOrAmbiguousVisibleRowsCannotStartAnOperation(string change)
    {
        var row = change switch
        {
            "renamed" => First with { Name = "pine.bin" },
            "created" => First with { Created = 6 },
            "modified" => First with { Modified = 8 },
            "size" => First with { Size = 8 },
            "folder" => First with { Attributes = FileAttributes.Directory },
            "different case" => First with { Name = "OAK.bin" },
            _ => First
        };
        var listing = change == "ambiguous" ? Rows(First, First) :
            change == "gone" ? Rows(Second) : Rows(row, Second);
        var choice = new Choice(change == "duplicate" ? [First, First] : [First], change switch
        {
            "invalid count" => -1, "too many hidden" => int.MaxValue, _ => 0,
        });
        Assert.Null(Selection.FromChoice(listing, choice, out var reason));
        Assert.Equal(Reason.SourceChanged, reason);
    }

    [Fact]
    public void TheCursorCannotReplaceMarksThatAreAllHidden()
    {
        var listing = Rows(First, Second);
        Assert.Null(Selection.FromChoice(listing, new([], 2), out var none));
        Assert.Equal(Reason.NothingSelected, none);
        Assert.Null(Selection.FromChoice(listing.AsEarlier(), new([First], 0), out var earlier));
        Assert.Equal(Reason.IncompleteListing, earlier);
    }
}

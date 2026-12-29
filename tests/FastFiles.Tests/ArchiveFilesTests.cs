using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>That the files in memory make and write as the archive work expects of Windows.</summary>
public sealed class ArchiveFilesTests
{
    private readonly FakeFiles _files = new();
    private readonly FakeFiles.Node _work;

    public ArchiveFilesTests() => _work = _files.AddFolder(@"C:\", "work");

    private IHeld Held()
    {
        Assert.True(_files.HoldFolder(_work.Path, out var folder).Ok);
        return folder!;
    }

    private IHeld Made(IHeld folder, string name)
    {
        Assert.True(_files.CreateFile(folder, name, out var made).Ok);
        return made!;
    }

    [Fact]
    public void ANewFileIsSharedForReadingOnly()
    {
        using var folder = Held();
        using (var file = Made(folder, "new.txt"))
        {
            Assert.True(file.KeepsWritersOut);
            Assert.False(_files.MayWrite(_work.Path + @"\new.txt"));
            var node = _files.Find(_work.Path + @"\new.txt")!;
            Assert.True(FakeFiles.Allows(node, FakeFiles.Right.Read));
            Assert.False(FakeFiles.Allows(node, FakeFiles.Right.Delete));
            Assert.Equal(FsKind.InUse, _files.Open(folder, "new.txt", Use.ChangeFile, out _).Kind);
            Assert.True(_files.Flush(file).Ok);
            Assert.True(_files.Rename(file, null, "renamed.txt").Ok);
            Assert.True(_files.Delete(file).Ok);
        }
        Assert.Empty(_work.Children);
        Assert.Equal(1, _files.OpenHandles);
    }

    [Fact]
    public void ANewFileNeverTakesAName()
    {
        _files.AddFile(_work.Path, "a.txt", "kept");
        _files.AddFolder(_work.Path, "dir");
        _files.AddFile(_work.Path, "long file name.txt", "long").ShortName = "LONGFI~1.TXT";
        using var folder = Held();
        foreach (var name in new[] { "a.txt", "A.TXT", "Dir", "longfi~1.txt" })
        {
            Assert.Equal(FsKind.NameTaken, _files.CreateFile(folder, name, out var made).Kind);
            Assert.Null(made);
        }
        Assert.Equal(FsKind.NameTaken, _files.CreateFolder(folder, "LONGFI~1.TXT", out _).Kind);
        Assert.Equal(3, _work.Children.Count);
    }

    [Fact]
    public void ANewFileIsRefusedWhereFilesAreNotAllowed()
    {
        using var folder = Held();
        _work.Volume.Refused = ["refused.txt"];
        Assert.Equal(FsKind.AccessDenied, _files.CreateFile(folder, "refused.txt", out _).Kind);
        _files.NoFiles = _work;
        Assert.Equal(FsKind.AccessDenied, _files.CreateFile(folder, "a.txt", out _).Kind);
        folder.Dispose();
        Assert.Equal(FsKind.Other, _files.CreateFile(folder, "a.txt", out _).Kind);
        Assert.Empty(_work.Children);
    }

    [Fact]
    public void AFileCannotBeUsedAsTheParent()
    {
        using var folder = Held();
        using var file = Made(folder, "new.txt");
        Assert.Equal(FsKind.AccessDenied, _files.CreateFile(file, "child", out var child).Kind);
        Assert.Null(child);
        Assert.Empty(Assert.Single(_work.Children).Children);
    }

    [Fact]
    public void WritingPutsBytesAtTheirPlaceAndTheTimeOnClosing()
    {
        using var folder = Held();
        var file = Made(folder, "a.txt");
        var node = _files.Find(_work.Path + @"\a.txt")!;
        var made = node.Modified;
        Assert.True(_files.Write(file, 0, "abcd"u8).Ok);
        Assert.True(_files.Write(file, 2, "XYZ"u8).Ok);
        Assert.Equal("abXYZ", _files.Text(node));
        Assert.Equal(made, node.Modified);
        file.Dispose();
        Assert.True(node.Modified > made);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATimeThatWasSetStaysWhenTheWriterCloses(bool setFirst)
    {
        using var folder = Held();
        var file = Made(folder, "a.txt");
        if (setFirst) Assert.True(_files.SetBasic(file, FileAttributes.Archive, 1000).Ok);
        Assert.True(_files.Write(file, 0, "abc"u8).Ok);
        if (!setFirst) Assert.True(_files.SetBasic(file, FileAttributes.Archive, 1000).Ok);
        file.Dispose();
        Assert.Equal(1000, _files.Find(_work.Path + @"\a.txt")!.Modified);
    }

    [Fact]
    public void WritingNeedsTheRightAndTheSpace()
    {
        _files.AddFile(_work.Path, "there.txt", "there");
        using var folder = Held();
        Assert.True(_files.Open(folder, "there.txt", Use.Read, out var reading).Ok);
        using (reading)
        {
            Assert.Equal(FsKind.AccessDenied, _files.Write(reading!, 0, []).Kind);
            Assert.Equal(FsKind.AccessDenied, _files.Write(reading!, 0, "x"u8).Kind);
            Assert.Equal(FsKind.AccessDenied, _files.WriteStream(reading!, ":zone:$DATA", "x"u8).Kind);
            Assert.Empty(_files.Find(_work.Path + @"\there.txt")!.Streams);
        }
        using var file = Made(folder, "a.txt");
        _work.Volume.Free = 4;
        Assert.True(_files.FreeSpace(folder, out var free).Ok);
        Assert.Equal(4, free);
        Assert.True(_files.Write(file, 0, "1234"u8).Ok);
        Assert.Equal(FsKind.DiskFull, _files.Write(file, 4, "5"u8).Kind);
        Assert.Equal(FsKind.DiskFull, _files.Write(file, long.MaxValue, "5"u8).Kind);
        Assert.Equal(FsKind.DiskFull, _files.Write(file, long.MaxValue - 1, "56"u8).Kind);
        Assert.True(_files.Write(file, long.MaxValue, []).Ok);
        Assert.Equal("1234", _files.Text(_files.Find(_work.Path + @"\a.txt")!));
        file.Dispose();
        Assert.False(_files.Write(file, 0, []).Ok);
    }

    [Fact]
    public void WritesShareFreeSpaceAndOnlyTheLastNameReleasesTheGrowth()
    {
        using var folder = Held();
        _work.Volume.Free = 5;
        var first = _files.AddFile(_work.Path, "first", "a");
        Assert.True(_files.Open(folder, first.Name, Use.Finish, out var writer).Ok);
        using var second = Made(folder, "second");
        using (writer)
        {
            Assert.True(_files.Write(writer!, 1, "bc"u8).Ok);
            Assert.Equal(3, _work.Volume.Free);
            Assert.Equal(FsKind.DiskFull, _files.Write(second, 0, "1234"u8).Kind);
            Assert.True(_files.Write(second, 0, "123"u8).Ok);
            Assert.True(_files.FreeSpace(folder, out var free).Ok);
            Assert.Equal(0, free);
            Assert.True(_files.Write(writer!, 0, "xyz"u8).Ok);
            Assert.Equal(FsKind.DiskFull, _files.Write(writer!, 2, "45"u8).Kind);
            Assert.Equal("xyz", _files.Text(first));
            Assert.Equal(0, _work.Volume.Free);
        }
        var link = _files.HardLink(_work.Path, "alias", first);
        FakeFiles.Remove(first);
        Assert.Equal(0, _work.Volume.Free);
        Assert.Equal("xyz", _files.Text(link));
        FakeFiles.Remove(link);
        Assert.Equal(2, _work.Volume.Free);
        Assert.True(_files.Write(second, 4, "5"u8).Ok);
        Assert.Equal(0, _work.Volume.Free);
        Assert.True(_files.Rename(second, null, "renamed").Ok);
        Assert.True(_files.FreeSpace(folder, out var afterRename).Ok);
        Assert.Equal(0, afterRename);
        Assert.True(_files.Delete(second).Ok);
        Assert.Equal(5, _work.Volume.Free);
    }

    [Fact]
    public void EvenAnEmptyListingChecksCancellation()
    {
        using var folder = Held();
        Assert.True(_files.Reopen(folder, Use.ListFolder, out var listing).Ok);
        using (listing)
        {
            Assert.True(_files.CheckNames(listing!, [], default).Ok);
            Assert.Equal(FsKind.Cancelled, _files.CheckNames(listing!, [], new CancellationToken(true)).Kind);
        }
    }

    [Fact]
    public void ADirectoryHandleThatNoLongerAnswersIsDifferentFromOneWithoutListAccess()
    {
        using var folder = Held();
        Assert.Equal(FsKind.AccessDenied, _files.CheckNames(folder, [], default).Kind);
        Assert.True(_files.Reopen(folder, Use.ListFolder, out var listing).Ok);
        using (listing)
        {
            Assert.IsType<FakeFiles.Handle>(listing).Dead = true;
            Assert.Equal(FsKind.Other, _files.CheckNames(listing!, [], default).Kind);
        }
    }

    [Fact]
    public void ANamedStreamIsMadeOnce()
    {
        const string stream = ":Zone.Identifier:$DATA";
        using var folder = Held();
        using var file = Made(folder, "a.txt");
        Assert.True(_files.WriteStream(file, stream, "mark"u8).Ok);
        Assert.Equal(FsKind.NameTaken, _files.WriteStream(file, stream, "other"u8).Kind);
        Assert.True(_files.Streams(file, out var streams).Ok);
        Assert.Equal(new NamedStream(stream, 4), Assert.Single(streams));
        Assert.Throws<ArgumentException>(() => _files.WriteStream(file, "", "x"u8));
        _work.Volume.KeepsStreams = false;
        Assert.Equal(FsKind.NameInvalid, _files.WriteStream(file, ":other:$DATA", "x"u8).Kind);
    }

    [Fact]
    public void TheMarkAndContentUseTheSameSpaceUntilTheFileIsRemoved()
    {
        const string stream = ":Zone.Identifier:$DATA";
        using var folder = Held();
        using var file = Made(folder, "new.txt");
        var node = Assert.Single(_work.Children);
        var before = node.Changed;
        _work.Volume.Free = 5;
        Assert.True(_files.Write(file, 0, "x"u8).Ok);
        Assert.Equal(FsKind.DiskFull, _files.WriteStream(file, stream, "large"u8).Kind);
        Assert.Equal(4, _work.Volume.Free);
        Assert.Empty(node.Streams);
        Assert.Equal(before, node.Changed);
        Assert.True(_files.WriteStream(file, stream, "mark"u8).Ok);
        var changed = node.Changed;
        Assert.True(changed > before);
        Assert.Equal(0, _work.Volume.Free);
        Assert.Equal(FsKind.NameTaken, _files.WriteStream(file, stream, "other"u8).Kind);
        Assert.Equal(FsKind.DiskFull, _files.Write(file, 1, "y"u8).Kind);
        Assert.Equal(0, _work.Volume.Free);
        Assert.Equal(changed, node.Changed);
        Assert.Equal("mark"u8.ToArray(), node.Streams[stream]);
        Assert.True(_files.Delete(file).Ok);
        Assert.Equal(5, _work.Volume.Free);
    }

    [Fact]
    public void EveryCallIsCountedAndCanFail()
    {
        var counted = new Faulty(_files, new MemoryJournal());
        Assert.True(counted.HoldFolder(_work.Path, out var folder).Ok);
        Assert.True(counted.CreateFile(folder!, "a.txt", out var file).Ok);
        Assert.True(counted.Write(file!, 0, "a"u8).Ok);
        Assert.True(counted.Write(file!, 1, "b"u8).Ok);
        Assert.True(counted.WriteStream(file!, ":s:$DATA", "c"u8).Ok);
        Assert.True(counted.FreeSpace(folder!, out _).Ok);
        Assert.Equal(["HoldFolder", "CreateFile", "Write", "Write", "WriteStream", "FreeSpace"], counted.Names);
        file!.Dispose();
        folder!.Dispose();

        var full = new Faulty(_files, new MemoryJournal(), 3, Fault.DiskFull);
        Assert.True(full.HoldFolder(_work.Path, out folder).Ok);
        Assert.True(full.CreateFile(folder!, "b.txt", out file).Ok);
        Assert.Equal(FsKind.DiskFull, full.Write(file!, 0, "x"u8).Kind);
        Assert.Empty(_files.Find(_work.Path + @"\b.txt")!.Data);
        file!.Dispose();
        folder!.Dispose();

        // The file is made, the answer is lost and the handle is not left open.
        var lost = new Faulty(_files, new MemoryJournal(), 2, Fault.LostAfter);
        Assert.True(lost.HoldFolder(_work.Path, out folder).Ok);
        Assert.Equal(FsKind.ConnectionLost, lost.CreateFile(folder!, "c.txt", out file).Kind);
        Assert.Null(file);
        folder!.Dispose();
        Assert.NotNull(_files.Find(_work.Path + @"\c.txt"));
        Assert.Equal(0, _files.OpenHandles);
    }

    [Theory]
    [InlineData(100, 8, 512, 409_600)]
    [InlineData(-1, 8, 512, 0)]
    [InlineData(long.MaxValue, 2, 1, long.MaxValue)]
    [InlineData(long.MaxValue, uint.MaxValue, uint.MaxValue, long.MaxValue)]
    public void TheFreeBytesStayWithinANumber(long units, uint sectors, uint bytes, long expected) => Assert.Equal(expected,
        new Native.FullSizeInformation
        {
            CallerAvailableAllocationUnits = units, SectorsPerAllocationUnit = sectors, BytesPerSector = bytes,
        }.CallerAvailableBytes);
}

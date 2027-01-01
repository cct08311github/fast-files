using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests;

public sealed class CopyOperationTests
{
    private const string From = @"C:\from", To = @"C:\to";
    private const string Mark = ":Zone.Identifier:$DATA";
    private static readonly Answers Nothing = new(new Dictionary<int, ConflictChoice>());

    private static FakeFiles Disk()
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "from");
        disk.AddFolder(@"C:\", "to");
        disk.AddFile(From, "a.txt", "the whole content").Streams[Mark] = [1, 2, 3];
        disk.AddFile(From, "b.txt", "second");
        disk.AddFolder(From, "dir");
        disk.AddFile(To, "other.txt", "other");
        return disk;
    }

    private static FileOperations Over(FakeFiles disk) => new(disk, new MemoryJournal());

    private static OperationRequest Copying(FakeFiles disk, params string[] names) =>
        new(OperationKind.Copy, disk.Choose(From, names), To, null);

    private static OperationResult Do(FileOperations operations, OperationRequest request, Answers? answers = null,
        CancellationToken stop = default, IProgress<OperationProgress>? progress = null) =>
        operations.Execute(operations.Prepare(request, default), answers ?? Nothing, progress, stop);

    private static string[] In(FakeFiles disk, string folder) =>
        [.. disk.Find(folder)!.Children.Select(c => c.Name).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelWithAnExtraStreamLeavesTheCopyAndItsAttributesAlone(bool numbered)
    {
        var disk = Disk();
        disk.Find(To)!.Volume.GivesIds = numbered;
        var journal = new MemoryJournal();
        var calls = new Faulty(disk, journal);
        var engine = new FileOperations(calls, calls);
        var plan = engine.Prepare(Copying(disk, "b.txt"), default);
        using var stop = new CancellationTokenSource();
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] != "Journal TempComplete") return;
            var temp = disk.Find(To + @"\" + journal.Records[0].TempName)!;
            temp.Streams[Mark] = [7, 8];
            temp.Attributes |= FileAttributes.ReadOnly;
            stop.Cancel();
        };
        var result = Assert.Single(engine.Execute(plan, Nothing, null, stop.Token).Items);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(Outcome.Cancelled, result.Outcome);
        Assert.NotNull(result.TempLeft);
        Assert.Equal(journal.Records[0].TempName, result.TempLeft);
        Assert.Equal(JournalStep.TempComplete, journal.Records[^1].Step);
        var left = disk.Find(To + @"\" + result.TempLeft);
        Assert.NotNull(left);
        Assert.True(left.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(new byte[] { 7, 8 }, left.Streams[Mark]);
        Assert.Null(disk.Find(To + @"\b.txt"));
        Assert.Equal("second", disk.Text(disk.Find(From + @"\b.txt")!));
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(false, false, "another")]
    [InlineData(false, true, "another")]
    [InlineData(false, false, "second")]
    [InlineData(false, false, "other!")]
    [InlineData(true, true, "second")]
    [InlineData(true, false, "other!")]
    public void AnotherFileWithTheTemporaryNameIsNeverTouched(bool numbered, bool readOnly, string content)
    {
        var disk = Disk();
        var folder = disk.Find(To)!;
        folder.Volume.GivesIds = numbered;
        var files = new Faulty(disk, new MemoryJournal());
        var attributes = readOnly ? FileAttributes.ReadOnly : FileAttributes.Hidden;
        FakeFiles.Node? other = null;
        var name = "";
        files.Meanwhile = _ =>
        {
            if (other is not null || !files.Names.Contains("Copy progress") ||
                files.Names[^1] == "Copy progress") return;
            var made = folder.Children.Single(c => c.Name.EndsWith(".tmp", StringComparison.Ordinal));
            name = made.Name;
            made.Name = "aside.txt";
            other = disk.AddFile(To, name, content);
            other.Attributes = attributes;
        };
        var result = Do(new FileOperations(files, files), Copying(disk, "b.txt")).Items[0];
        Assert.NotNull(other);
        Assert.Same(other, disk.Find(To + @"\" + name));
        Assert.Equal((name, attributes, content), (other.Name, other.Attributes, disk.Text(other)));
        Assert.Equal(name, result.TempLeft);
        Assert.NotEqual(Outcome.Done, result.Outcome);
        Assert.Null(disk.Find(To + @"\b.txt"));
        Assert.Equal("second", disk.Text(disk.Find(To + @"\aside.txt")!));
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void TheMissingOriginalDoesNotProveTheTemporaryNameIsFree()
    {
        var disk = Disk();
        var folder = disk.Find(To)!;
        folder.Volume.GivesIds = false;
        var files = new Faulty(disk, new MemoryJournal());
        FakeFiles.Node? other = null;
        files.Meanwhile = _ =>
        {
            if (other is not null || files.Names[^1] != "Reopen Finish") return;
            var made = folder.Children.Single(c => c.Name.EndsWith(".tmp", StringComparison.Ordinal));
            FakeFiles.Remove(made);
            other = disk.AddFile(To, made.Name, "kept");
        };
        var result = Do(new FileOperations(files, files), Copying(disk, "b.txt")).Items[0];
        Assert.NotNull(other);
        Assert.NotEqual(Outcome.Done, result.Outcome);
        Assert.Same(other, disk.Find(To + @"\" + other.Name));
        Assert.Equal("kept", disk.Text(other));
        Assert.Equal(other.Name, result.TempLeft);
        Assert.DoesNotContain("Delete", files.Names);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void OpenHandlesCountEachObjectOnceEvenWhenItsLastNameIsGone()
    {
        var disk = Disk();
        var first = disk.Find(From + @"\b.txt")!;
        var second = disk.HardLink(To, "same.txt", first);
        var handle = new FakeFiles.Handle(first, FakeFiles.Right.Read, FakeFiles.Right.All);
        Assert.Equal(1, disk.OpenHandles);
        FakeFiles.Remove(first);
        FakeFiles.Remove(second);
        Assert.Equal(1, disk.OpenHandles);
        handle.Dispose();
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void AnUnnumberedCopyUsesTheObjectThroughoutEvenForAReadOnlySource()
    {
        var disk = Disk();
        disk.Find(To)!.Volume.GivesIds = false;
        disk.Find(From + @"\b.txt")!.Attributes = FileAttributes.ReadOnly;
        var files = new Faulty(disk, new MemoryJournal());
        var result = Do(new FileOperations(files, files), Copying(disk, "b.txt")).Items[0];
        Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
        Assert.Equal(["Reopen Look", "Reopen TempAttributes", "Reopen Finish"],
            files.Names.Where(n => n.StartsWith("Reopen ", StringComparison.Ordinal)));
        var copy = disk.Find(To + @"\b.txt")!;
        Assert.Equal("second", disk.Text(copy));
        Assert.True(copy.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.Null(result.Undo);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LosingTheFirstHandleOfAnUnnumberedCopyNeverFallsBackToItsName(bool readOnly)
    {
        var disk = Disk();
        var folder = disk.Find(To)!;
        folder.Volume.GivesIds = false;
        var attributes = readOnly ? FileAttributes.ReadOnly : FileAttributes.Hidden;
        disk.Find(From + @"\b.txt")!.Attributes = attributes;
        var files = new Faulty(disk, new MemoryJournal());
        files.Meanwhile = _ =>
        {
            if (files.Names[^1] != "Copy progress") return;
            var file = folder.Children.Single(c => c.Name.EndsWith(".tmp", StringComparison.Ordinal));
            file.Open.Single(h => h.Use == Use.Look).Dead = true;
        };
        var result = Do(new FileOperations(files, files), Copying(disk, "b.txt")).Items[0];
        Assert.NotEqual(Outcome.Done, result.Outcome);
        Assert.NotNull(result.TempLeft);
        var left = disk.Find(To + @"\" + result.TempLeft)!;
        Assert.Equal(("second", attributes), (disk.Text(left), left.Attributes));
        Assert.DoesNotContain("SetBasic", files.Names);
        Assert.DoesNotContain("Delete", files.Names);
        Assert.DoesNotContain("Rename", files.Names);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedFlushNeverTouchesTheNewHolderOfTheTemporaryName(bool numbered)
    {
        var first = Disk();
        first.Find(To)!.Volume.GivesIds = numbered;
        var trace = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(trace, trace), Copying(first, "b.txt"));
        var flush = trace.Names.IndexOf("Flush") + 1;
        Assert.True(flush > 0);

        var disk = Disk();
        var folder = disk.Find(To)!;
        folder.Volume.GivesIds = numbered;
        var files = new Faulty(disk, new MemoryJournal(), flush, Fault.DiskFull);
        files.Meanwhile = at =>
        {
            if (at != flush + 1) return;
            var file = folder.Children.Single(c => c.Name.EndsWith(".tmp", StringComparison.Ordinal));
            var name = file.Name;
            Assert.DoesNotContain(file.Open, h => h.Use == Use.Finish);
            file.Name = "aside.txt";
            disk.AddFile(To, name, "kept").Attributes = FileAttributes.ReadOnly;
        };
        var item = Do(new FileOperations(files, files), Copying(disk, "b.txt")).Items[0];
        Assert.Equal((Outcome.Failed, Reason.DiskFull), (item.Outcome, item.Reason));
        Assert.NotNull(item.TempLeft);
        var other = disk.Find(To + @"\" + item.TempLeft)!;
        Assert.Equal(("kept", FileAttributes.ReadOnly), (disk.Text(other), other.Attributes));
        Assert.Equal("second", disk.Text(disk.Find(To + @"\aside.txt")!));
        Assert.DoesNotContain("Delete", files.Names);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void AnUnexpectedNewStreamCannotBeLostDuringTheCopy()
    {
        var disk = Disk();
        disk.AddVolume(@"U:\", 5).Volume.KeepsStreams = false;
        var source = disk.Find(From + @"\b.txt")!;
        disk.WhileCopying = () => source.Streams[Mark] = [1, 2];
        var request = Copying(disk, "b.txt") with { TargetFolder = @"U:\" };
        var result = Assert.Single(Do(Over(disk), request).Items);
        Assert.Equal((Outcome.Failed, Reason.SourceChanged), (result.Outcome, result.Reason));
        Assert.NotNull(result.TempLeft);
        Assert.Equal([result.TempLeft], In(disk, @"U:\"));
        Assert.Equal("second", disk.Text(disk.Find(@"U:\" + result.TempLeft)!));
        Assert.Equal([1, 2], source.Streams[Mark]);
    }

    [Theory]
    [InlineData(true, Reason.SourceChanged)]
    [InlineData(false, Reason.CannotKeepStreams)]
    public void FlushPrecedesTheFinalChecksOfBothStreamLists(bool source, Reason why)
    {
        var disk = Disk();
        var files = new Faulty(disk, new MemoryJournal());
        files.Meanwhile = _ =>
        {
            if (files.Names[^1] != "Flush") return;
            var node = source ? disk.Find(From + @"\a.txt")!
                : disk.Find(To)!.Children.Single(n => n.Name.EndsWith(".tmp", StringComparison.Ordinal));
            node.Streams[Mark] = [5, 6];
        };
        var item = Assert.Single(Do(new FileOperations(files, files), Copying(disk, "a.txt")).Items);
        Assert.Equal((Outcome.Failed, why), (item.Outcome, item.Reason));
        Assert.NotNull(item.TempLeft);
        Assert.Equal(["other.txt", item.TempLeft], In(disk, To));
        Assert.DoesNotContain("Delete", files.Names);
        if (source)
        {
            Assert.Equal(new byte[] { 1, 2, 3 }, disk.Find(To + @"\" + item.TempLeft)!.Streams[Mark]);
            Assert.Equal(new byte[] { 5, 6 }, disk.Find(From + @"\a.txt")!.Streams[Mark]);
        }
        else
        {
            Assert.Equal(new byte[] { 5, 6 }, disk.Find(To + @"\" + item.TempLeft)!.Streams[Mark]);
            Assert.Equal(new byte[] { 1, 2, 3 }, disk.Find(From + @"\a.txt")!.Streams[Mark]);
        }
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void CopiedWholeWithItsMarkTimeAndAttributes()
    {
        var disk = Disk();
        var source = disk.Find(From + @"\a.txt")!;
        source.Attributes = FileAttributes.ReadOnly | FileAttributes.Hidden;
        var journal = new MemoryJournal();
        var item = Do(new FileOperations(disk, journal), Copying(disk, "a.txt")).Items[0];
        Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
        Assert.Null(item.Undo);
        var copy = disk.Find(To + @"\a.txt")!;
        // The rename to its name marks the copy for backup, as it does on NTFS.
        Assert.Equal((disk.Text(source), source.Modified, source.Attributes | FileAttributes.Archive), (disk.Text(copy), copy.Modified, copy.Attributes));
        Assert.Equal(source.Streams[Mark], copy.Streams[Mark]);
        Assert.Equal(["a.txt", "other.txt"], In(disk, To));
        Assert.Equal([JournalStep.Intended, JournalStep.TempComplete, JournalStep.Committed, JournalStep.Finished],
            journal.Records.Select(r => r.Step));
        Assert.StartsWith("~ff-", journal.Records[0].TempName);
    }

    [Fact]
    public void FoldersLinksAndFilesOnlyOnlineAreNotCopied()
    {
        var disk = Disk();
        disk.Find(From + @"\b.txt")!.Attributes = FileAttributes.Offline;
        var link = disk.AddFile(From, "link", "");
        (link.Tag, link.Attributes) = (0xA000_000C, FileAttributes.ReparsePoint);
        var operations = Over(disk);
        var plan = operations.Prepare(Copying(disk, "dir", "b.txt", "link"), default);
        Assert.Equal([Reason.NotSupported, Reason.OnlineOnly, Reason.UnsupportedLink], plan.Items.Select(i => i.Refused));
        Assert.Equal(WarningKind.LinkSkipped, Assert.Single(plan.Warnings).Kind);
        var before = disk.Snapshot();
        Assert.All(operations.Execute(plan, Nothing, null, default).Items, i => Assert.Equal(Outcome.Refused, i.Outcome));
        Assert.Equal(before, disk.Snapshot());
    }

    [Fact]
    public void AFileThatWentOnlineOnlyAfterTheListingIsNotRead()
    {
        var disk = Disk();
        var request = Copying(disk, "a.txt");
        disk.Find(From + @"\a.txt")!.Attributes |= FileAttributes.Offline;
        var operations = Over(disk);
        var plan = operations.Prepare(request, default);
        Assert.Equal(Reason.OnlineOnly, plan.Items[0].Refused);
        Assert.Equal(Outcome.Refused, operations.Execute(plan, Nothing, null, default).Items[0].Outcome);
        Assert.Equal(["other.txt"], In(disk, To));
    }

    [Fact]
    public void AVolumeThatCannotSayWhetherItKeepsStreamsIsNotTakenToHaveLostThem()
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        var operations = new FileOperations(counting, counting);
        var plan = operations.Prepare(Copying(first, "a.txt"), default);
        var before = counting.Calls;
        operations.Execute(plan, Nothing, null, default);
        var asked = counting.Names.FindIndex(before, n => n == "KeepsStreams") + 1;
        Assert.True(asked > before);
        var disk = Disk();
        var faulty = new Faulty(disk, new MemoryJournal(), asked, Fault.Refused);
        var confirmed = Nothing with { Confirmed = Confirmed.LosesStreams };
        var item = Do(new FileOperations(faulty, faulty), Copying(disk, "a.txt"), confirmed).Items[0];
        Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
        Assert.True(disk.Find(To + @"\a.txt")!.Streams.ContainsKey(Mark));
    }

    [Theory]
    [InlineData("a.txt", false, false)]
    [InlineData("a.txt", true, false)]
    [InlineData("b.txt", true, false)]
    [InlineData("a.txt", null, true)]
    public void AnUnknownVolumeMayKeepAllOrLoseAllWithConsentButNothingElse(string name, bool? extra, bool done)
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        var operations = new FileOperations(counting, counting);
        var plan = operations.Prepare(Copying(first, name), default);
        var before = counting.Calls;
        operations.Execute(plan, Nothing, null, default);
        var asked = counting.Names.FindIndex(before, n => n == "KeepsStreams") + 1;
        Assert.True(asked > before);
        var disk = Disk();
        var files = new Faulty(disk, new MemoryJournal(), asked, Fault.Refused);
        files.Meanwhile = _ =>
        {
            if (files.Names[^1] != "Flush") return;
            var temp = disk.Find(To)!.Children.Single(e => e.Name.EndsWith(".tmp", StringComparison.Ordinal));
            if (extra is null) temp.Streams.Clear();
            else temp.Streams[extra.Value ? ":extra:$DATA" : Mark] = [9];
        };
        var answers = name == "a.txt" ? Nothing with { Confirmed = Confirmed.LosesStreams } : Nothing;
        var result = Assert.Single(Do(new FileOperations(files, files), Copying(disk, name), answers).Items);
        Assert.Equal(done ? (Outcome.Done, Reason.None) : (Outcome.Failed, Reason.CannotKeepStreams),
            (result.Outcome, result.Reason));
        Assert.Equal(done, In(disk, To).Contains(name));
        Assert.NotNull(disk.Find(From + @"\" + name));
        Assert.Equal(0, disk.OpenHandles);
    }

    private static byte[] Entry(int next, string name, long size)
    {
        var bytes = new byte[24 + name.Length * 2];
        BitConverter.GetBytes(next).CopyTo(bytes, 0);
        BitConverter.GetBytes(name.Length * 2).CopyTo(bytes, 4);
        BitConverter.GetBytes(size).CopyTo(bytes, 8);
        Encoding.Unicode.GetBytes(name).CopyTo(bytes, 24);
        return bytes;
    }

    [Fact]
    public void AListOfStreamsIsReadOnlyInsideItsBuffer()
    {
        List<NamedStream> found = [];
        byte[] first = [.. Entry(40, "::$DATA", 7), .. new byte[2]], second = Entry(0, Mark, 3);
        Assert.True(StreamList.Read((byte[])[.. first, .. second], found));
        Assert.Equal(new NamedStream(Mark, 3), Assert.Single(found));
        foreach (var bad in new byte[][]
        {
            new byte[10],                                   // Shorter than one entry.
            [.. Entry(0, Mark, 3).Take(30)],                // A name longer than what is there.
            [.. Entry(4000, "::$DATA", 1), .. second],      // The next entry outside.
            [.. Entry(8, "::$DATA", 1), .. second],         // The next entry inside this one.
        })
            Assert.False(StreamList.Read(bad, []));
    }

    [Fact]
    public void LosingTheMarkNeedsAConfirmation()
    {
        var disk = Disk();
        disk.AddVolume(@"U:\", 7).Volume.KeepsStreams = false;
        var operations = Over(disk);
        var plan = operations.Prepare(Copying(disk, "a.txt", "b.txt") with { TargetFolder = @"U:\" }, default);
        Assert.Equal(new Warning(WarningKind.LosesStreams, 0), Assert.Single(plan.Warnings));
        var items = operations.Execute(plan, Nothing, null, default).Items;
        Assert.Equal((Reason.NotConfirmed, Outcome.Done), (items[0].Reason, items[1].Outcome));
        Assert.Null(disk.Find(@"U:\a.txt"));
        var confirmed = Nothing with { Confirmed = Confirmed.LosesStreams };
        Assert.Equal(Outcome.Done, operations.Execute(plan, confirmed, null, default).Items[0].Outcome);
        Assert.Empty(disk.Find(@"U:\a.txt")!.Streams);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFileOpenElsewhereIsCopiedOnlyIfItStaysAsItWas(bool changes)
    {
        var disk = Disk();
        var source = disk.Find(From + @"\a.txt")!;
        var request = Copying(disk, "a.txt");
        using var writer = new FakeFiles.Handle(source, FakeFiles.Right.Write, FakeFiles.Right.All);
        if (changes) disk.WhileCopying = () => (source.Data, source.Changed) = ([9, 9], disk.Now());
        var item = Do(Over(disk), request).Items[0];
        if (changes)
        {
            Assert.Equal((Outcome.Failed, Reason.SourceChanged), (item.Outcome, item.Reason));
            Assert.NotNull(item.TempLeft);
            Assert.Equal(["other.txt", item.TempLeft], In(disk, To));
            Assert.Equal(new byte[] { 9, 9 }, source.Data);
        }
        else Assert.Equal((Outcome.Done, Reason.CopiedWhileOpen), (item.Outcome, item.Reason));
    }

    [Fact]
    public void AWriteInPlaceThatNoTimeShowsIsNeverAPlainDone()
    {
        var disk = Disk();
        var source = disk.Find(From + @"\a.txt")!;
        var request = Copying(disk, "a.txt");
        using var writer = new FakeFiles.Handle(source, FakeFiles.Right.Write, FakeFiles.Right.All);
        var after = Encoding.UTF8.GetBytes("THE WHOLE CONTENT");
        disk.WhileCopying = () => disk.WriteInPlace(writer, after);
        var operations = Over(disk);
        var plan = operations.Prepare(request, default);
        Assert.Equal(new Warning(WarningKind.OpenElsewhere, 0), Assert.Single(plan.Warnings));
        var item = operations.Execute(plan, Nothing, null, default).Items[0];
        // The copy is half old and half new, and nothing but the open handle told.
        Assert.Equal("the wholE CONTENT", disk.Text(disk.Find(To + @"\a.txt")!));
        Assert.Equal((Outcome.Done, Reason.CopiedWhileOpen), (item.Outcome, item.Reason));
    }

    private static IHeld Held(FakeFiles disk, string folder, string name)
    {
        disk.HoldFolder(folder, out var held);
        using (held)
        {
            disk.Open(held!, name, Use.Read, out var item);
            return item!;
        }
    }

    private static FakeFiles OnAServer()
    {
        var disk = Disk();
        var server = disk.AddVolume(@"S:\", 9).Volume;
        server.OnServer = true;
        disk.AddFolder(@"S:\", "from");
        disk.AddFile(@"S:\from", "a.txt", "one");
        disk.AddFile(@"S:\from", "b.txt", "two");
        return disk;
    }

    [Fact]
    public void ACopyFromAServerIsDoneAndSaysOnceForTheBatchThatChangesCannotBeExcluded()
    {
        var disk = OnAServer();
        var request = new OperationRequest(OperationKind.Copy, disk.Choose(@"S:\from", "a.txt", "b.txt"), To, null);
        var result = Do(Over(disk), request);
        Assert.All(result.Items, i => Assert.Equal((Outcome.Done, Reason.None), (i.Outcome, i.Reason)));
        Assert.True(result.ServerChangesNotExcluded);
        var local = Disk();
        Assert.False(Do(Over(local), Copying(local, "a.txt")).ServerChangesNotExcluded);
    }

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(false, 87, false)]
    [InlineData(false, 50, true)]
    [InlineData(false, 1, true)]
    [InlineData(false, 0, true)]
    public void OnlyAClearAnswerMakesAFileOneOfThisComputer(bool answered, int error, bool server) =>
        Assert.Equal(server, FileIdentity.IsServerAnswer(answered, error));

    [Theory]
    [InlineData(Reason.CopiedWhileOpen)]
    public void ACopyInDoubtReplacesNothingAndIsNoMove(Reason doubt)
    {
        var (open, alone) = (FileOperations.Writers.From(new(FsKind.InUse)), FileOperations.Writers.From(default));
        Assert.Equal((doubt, Reason.None), (open.Doubt, alone.Doubt));
        var disk = Disk();
        var copied = disk.AddFile(To, "a.txt");
        copied.Data = [.. disk.Find(From + @"\a.txt")!.Data];
        copied.Streams[Mark] = [1, 2, 3];
        var (source, copy) = (Held(disk, From, "a.txt"), Held(disk, To, "a.txt"));
        using var _ = source;
        using var __ = copy;
        disk.Stamp(source, out var stamp);
        using var proof = RemovalProof.Compare(disk, source, stamp!, copy, true, default, null, default).Proof!;
        Assert.Equal(ConflictChoice.KeepBoth, FileOperations.BeforeReplacing(ConflictChoice.Overwrite, open, proof, source, copy));
        Assert.Equal(ConflictChoice.Skip, FileOperations.BeforeReplacing(ConflictChoice.Skip, open, proof, source, copy));
        Assert.Equal(ConflictChoice.Overwrite, FileOperations.BeforeReplacing(ConflictChoice.Overwrite, alone, proof, source, copy));
        Assert.False(FileOperations.MayRemoveSourceAfterCopy(open, proof, source, copy));
        Assert.True(FileOperations.MayRemoveSourceAfterCopy(alone, proof, source, copy));
        // A proof is for its own source and copy and for nothing else.
        foreach (var (source1, copy1) in new[] { (copy, source), (source, source), (copy, copy) })
        {
            Assert.Equal(ConflictChoice.KeepBoth, FileOperations.BeforeReplacing(ConflictChoice.Overwrite, alone, proof, source1, copy1));
            Assert.False(FileOperations.MayRemoveSourceAfterCopy(alone, proof, source1, copy1));
        }
    }

    [Fact]
    public void ACopyInDoubtThatIsNotRecordedSaysBothAndStopsTheRest()
    {
        var disk = Disk();
        using var writer = new FakeFiles.Handle(disk.Find(From + @"\a.txt")!, FakeFiles.Right.Write, FakeFiles.Right.All);
        var operations = new FileOperations(disk, new FailingAt(JournalStep.Committed));
        var items = Do(operations, Copying(disk, "a.txt", "b.txt")).Items;
        Assert.Equal((Outcome.Done, Reason.CopiedWhileOpen, true), (items[0].Outcome, items[0].Reason, items[0].NotRecorded));
        Assert.Equal((Outcome.Failed, Reason.JournalFailed), (items[1].Outcome, items[1].Reason));
    }

    private sealed class FailingAt(JournalStep step) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            if (record.Step == step) throw new IOException("Full.");
        }
    }

    [Fact]
    public void AFullDiskLeavesNothingAndTheNextFileIsStillTried()
    {
        var disk = Disk();
        disk.Find(@"C:\")!.Volume.Free = 8;
        var items = Do(Over(disk), Copying(disk, "a.txt", "b.txt")).Items;
        Assert.Equal((Outcome.Failed, Reason.DiskFull), (items[0].Outcome, items[0].Reason));
        Assert.Equal(Outcome.Done, items[1].Outcome);
        Assert.Equal(["b.txt", "other.txt"], In(disk, To));
    }

    [Fact]
    public void WhatIsAlreadyThereIsNeverReplaced()
    {
        var disk = Disk();
        disk.AddFile(To, "a.txt", "theirs");
        var operations = Over(disk);
        var plan = operations.Prepare(Copying(disk, "a.txt"), default);
        var choice = new Answers(new Dictionary<int, ConflictChoice> { [0] = ConflictChoice.Overwrite });
        Assert.Equal(Outcome.Refused, operations.Execute(plan, choice, null, default).Items[0].Outcome);
        Assert.Equal("theirs", disk.Text(disk.Find(To + @"\a.txt")!));
        Assert.Equal(Reason.SameFile, Do(operations, Copying(disk, "b.txt") with { TargetFolder = From }).Items[0].Reason);
    }

    [Fact]
    public void ADeviceNameThatTheServerRefusesIsSaidSo()
    {
        var disk = Disk();
        var server = disk.AddVolume(@"S:\", 9).Volume;
        (server.OnServer, server.Refused) = (true, ["NUL"]);
        disk.AddFile(From, "NUL", "x");
        var request = Copying(disk, "NUL") with { TargetFolder = @"S:\" };
        Assert.Equal(Reason.NameRefusedByServer, Do(Over(disk), request).Items[0].Reason);
    }

    [Fact]
    public void WhenTheTemporaryFileCannotBeRemovedItIsSaidAndLeft()
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(counting, counting), Copying(first, "a.txt"));
        var flush = counting.Names.IndexOf("Flush") + 1;
        var disk = Disk();
        var request = Copying(disk, "a.txt");
        var faulty = new Faulty(disk, new MemoryJournal(), flush, Fault.Lost);
        // From the failed flush on, the temporary file is held by somebody else.
        faulty.Meanwhile = call =>
        {
            if (call == flush + 1)
                new FakeFiles.Handle(disk.Find(To)!.Children.Single(c => c.Name.StartsWith("~ff-", StringComparison.Ordinal)),
                    FakeFiles.Right.Read, FakeFiles.Right.Read);
        };
        var item = Do(new FileOperations(faulty, faulty), request).Items[0];
        Assert.Equal(Outcome.Failed, item.Outcome);
        Assert.NotNull(item.TempLeft);
        Assert.NotNull(disk.Find(To + @"\" + item.TempLeft));
        Assert.Null(disk.Find(To + @"\a.txt"));
    }

    private sealed class Stopping(CancellationTokenSource source) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => source.Cancel();
    }

    [Theory]
    [InlineData("Copy progress", false)]
    [InlineData("Journal TempComplete", false)]
    [InlineData("Journal TempComplete", true)]
    public void OnceWritingStartsCancelKeepsThePartialFileAndReportsIt(string when, bool change)
    {
        var disk = Disk();
        var log = new MemoryJournal();
        var calls = new Faulty(disk, log);
        using var stop = new CancellationTokenSource();
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] != when || stop.IsCancellationRequested) return;
            if (change)
            {
                var temp = disk.Find(To + @"\" + log.Records[0].TempName)!;
                temp.Data[0] ^= 1;
                temp.Streams[Mark][1] = 8;
                temp.Attributes |= FileAttributes.ReadOnly;
            }
            stop.Cancel();
        };
        var report = Do(new FileOperations(calls, calls), Copying(disk, "a.txt", "b.txt"), stop: stop.Token);
        var item = report.Items[0];
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal((Outcome.Cancelled, Reason.Cancelled), (item.Outcome, item.Reason));
        var name = log.Records[0].TempName;
        Assert.NotNull(name);
        Assert.Equal(name, item.TempLeft);
        Assert.Equal(["other.txt", name], In(disk, To));
        var kept = disk.Find(To + @"\" + name)!;
        var first = when == "Copy progress";
        Assert.Equal(first ? "the whol" : change ? "uhe whole content" : "the whole content", disk.Text(kept));
        if (first) Assert.Empty(kept.Streams);
        else Assert.Equal(new byte[] { 1, change ? (byte)8 : (byte)2, 3 }, kept.Streams[Mark]);
        Assert.Equal(change, kept.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.Equal(first ? JournalStep.Intended : JournalStep.TempComplete, log.Records[^1].Step);
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.Equal("the whole content", disk.Text(disk.Find(From + @"\a.txt")!));
        Assert.Equal("second", disk.Text(disk.Find(From + @"\b.txt")!));
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void CancelBeforeWritingLeavesNoTemporaryFile()
    {
        var disk = Disk();
        using var stop = new CancellationTokenSource();
        var files = new Faulty(disk, new MemoryJournal());
        var items = Do(new FileOperations(files, files), Copying(disk, "a.txt", "b.txt"), stop: stop.Token, progress: new Stopping(stop)).Items;
        Assert.All(items, i => Assert.Equal((Outcome.Cancelled, (string?)null), (i.Outcome, i.TempLeft)));
        Assert.DoesNotContain("Copy", files.Names);
        Assert.Equal(["other.txt"], In(disk, To));
    }

    [Theory]
    [InlineData(nameof(Fault.Lost), Outcome.Failed, Reason.ConnectionLost, true)]
    [InlineData(nameof(Fault.FilesLostFrom), Outcome.Failed, Reason.ConnectionLost, true)]
    [InlineData(nameof(Fault.DiskFull), Outcome.Failed, Reason.DiskFull, false)]
    [InlineData(nameof(Fault.InUse), Outcome.Refused, Reason.InUse, false)]
    public void AFaultWhileCopyingIsNotTakenForACancel(string fault, Outcome outcome, Reason reason, bool partStays)
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(counting, counting), Copying(first, "a.txt"));
        var at = counting.Names.IndexOf("Copy progress") + 1;
        Assert.True(at > 0);
        var disk = Disk();
        var files = new Faulty(disk, new MemoryJournal(), at, Enum.Parse<Fault>(fault));
        var item = Do(new FileOperations(files, files), Copying(disk, "a.txt")).Items[0];
        Assert.Equal((outcome, reason), (item.Outcome, item.Reason));
        Assert.Equal("the whole content", disk.Text(disk.Find(From + @"\a.txt")!));
        Assert.Null(disk.Find(To + @"\a.txt"));
        // A part that nobody could remove any more is told by its name.
        Assert.Equal(partStays, item.TempLeft is not null);
        Assert.Equal(partStays ? [item.TempLeft!, "other.txt"] : ["other.txt"],
            In(disk, To).OrderByDescending(n => n == item.TempLeft));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void AFailedCopyIsNeverReopenedForWritingRegardlessOfAvailability(int held)
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(counting, counting), Copying(first, "a.txt"));
        // Fail after writing so there is something to preserve.
        var at = counting.Names.IndexOf("Flush") + 1;
        Assert.True(at > 0);
        var disk = Disk();
        var tried = 0;
        var files = new Faulty(disk, new MemoryJournal(), at, Fault.DiskFull)
        {
            Busy = name => name == $"Open {Use.TempAttributes}" && ++tried <= held,
        };
        var item = Do(new FileOperations(files, files), Copying(disk, "a.txt")).Items[0];
        Assert.Equal((Outcome.Failed, Reason.DiskFull), (item.Outcome, item.Reason));
        Assert.Equal(0, tried);
        Assert.NotNull(item.TempLeft);
        Assert.Equal(["other.txt", item.TempLeft], In(disk, To));
        Assert.Equal("the whole content", disk.Text(disk.Find(To + @"\" + item.TempLeft)!));
        Assert.DoesNotContain("Delete", files.Names);
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void CancelAtAnyMomentPublishesOnlyAWholeFileAndReportsAnyRemainder()
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(counting, counting), Copying(first, "a.txt"));
        for (var at = 1; at <= counting.Calls; at++)
        {
            var disk = Disk();
            using var stop = new CancellationTokenSource();
            var log = new MemoryJournal();
            var faulty = new Faulty(disk, log);
            var moment = at;
            faulty.Meanwhile = call => { if (call == moment) stop.Cancel(); };
            var operations = new FileOperations(faulty, faulty);
            var plan = operations.Prepare(Copying(disk, "a.txt"), default);
            var item = operations.Execute(plan, Nothing, null, stop.Token).Items[0];
            var done = item.Outcome == Outcome.Done;
            Assert.Equal(done ? (Outcome.Done, Reason.None) : (Outcome.Cancelled, Reason.Cancelled), (item.Outcome, item.Reason));
            var left = !done && faulty.Names.Contains("Copy") ? log.Records[0].TempName : null;
            Assert.Equal(left, item.TempLeft);
            Assert.Equal(done ? ["a.txt", "other.txt"] : left is null ? ["other.txt"] : ["other.txt", left], In(disk, To));
            Assert.DoesNotContain("Delete", faulty.Names);
            Assert.Equal("the whole content", disk.Text(disk.Find(From + @"\a.txt")!));
            if (done)
            {
                var copy = disk.Find(To + @"\a.txt")!;
                Assert.Equal("the whole content", disk.Text(copy));
                Assert.Equal(new byte[] { 1, 2, 3 }, copy.Streams[Mark]);
            }
            Assert.Equal(0, disk.OpenHandles);
        }
    }

    [Fact]
    public void NobodyElseCanMoveOrDeleteTheAnchorOfARunningCopy()
    {
        var disk = Disk();
        var resisted = 0;
        disk.WhileCopying = () =>
        {
            var anchor = disk.Find(To)!.Children.Single(c => c.Name.EndsWith(".hold", StringComparison.Ordinal));
            if (!FakeFiles.Allows(anchor, FakeFiles.Right.Delete)) resisted++;
        };
        Assert.Equal(Outcome.Done, Do(Over(disk), Copying(disk, "a.txt")).Items[0].Outcome);
        Assert.Equal(1, resisted);
    }

    [Fact]
    public void ACopyThatGoesElsewhereIsStoppedAndItsPlaceTold()
    {
        var disk = Disk();
        disk.AddFolder(@"C:\", "elsewhere");
        var request = Copying(disk, "a.txt");
        disk.Diverted = disk.Find(@"C:\elsewhere");
        var item = Do(Over(disk), request).Items[0];
        Assert.Equal((Outcome.Refused, Reason.TargetChanged), (item.Outcome, item.Reason));
        Assert.StartsWith(@"C:\elsewhere\~ff-", item.TempLeft);
        var name = Assert.Single(In(disk, @"C:\elsewhere"));
        Assert.Equal(@"C:\elsewhere\" + name, item.TempLeft);
        Assert.Empty(disk.Find(item.TempLeft!)!.Data);
        Assert.Equal(["other.txt"], In(disk, To));
    }

    [Fact]
    public void ANamedStreamWhoseHandleSaysNothingIsStillCopied()
    {
        var disk = Disk();
        disk.NamedStreamsUnreadable = true;
        Assert.Equal(Outcome.Done, Do(Over(disk), Copying(disk, "a.txt")).Items[0].Outcome);
        Assert.True(disk.Find(To + @"\a.txt")!.Streams.ContainsKey(Mark));
    }

    private sealed class Recording(List<OperationProgress> reports, bool throws) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            reports.Add(value);
            if (throws) throw new InvalidOperationException("The window is gone.");
        }
    }

    [Fact]
    public void AProgressReceiverThatThrowsLosesNothing()
    {
        var disk = Disk();
        var journal = new MemoryJournal();
        List<OperationProgress> reports = [];
        var items = Do(new FileOperations(disk, journal), Copying(disk, "a.txt", "b.txt"), progress: new Recording(reports, true)).Items;
        Assert.All(items, i => Assert.Equal((Outcome.Done, (string?)null), (i.Outcome, i.TempLeft)));
        Assert.Equal(["a.txt", "b.txt", "other.txt"], In(disk, To));
        Assert.Equal(2, journal.Records.Count(r => r.Step == JournalStep.Committed));
        // Each report says which item it is about.
        Assert.Equal([0, 1], reports.Select(r => r.Number).Distinct());
        Assert.Equal((23, 2), (reports[^1].Bytes, reports[^1].Files));
    }

    [Fact]
    public void AnUnexpectedFaultReportsItsRemainderAndKeepsTheOthers()
    {
        var disk = Disk();
        var journal = new MemoryJournal();
        var calls = 0;
        disk.WhileCopying = () => { if (++calls == 2) throw new InvalidOperationException("Unforeseen."); };
        var items = Do(new FileOperations(disk, journal), Copying(disk, "a.txt", "b.txt")).Items;
        Assert.Equal(Outcome.Done, items[0].Outcome);
        Assert.Equal((Outcome.Failed, Reason.SystemError), (items[1].Outcome, items[1].Reason));
        Assert.NotNull(items[1].TempLeft);
        Assert.Equal(["a.txt", "other.txt", items[1].TempLeft], In(disk, To));
        Assert.Equal("sec", disk.Text(disk.Find(To + @"\" + items[1].TempLeft)!));
        Assert.Equal(JournalStep.Intended, journal.Records[^1].Step);
        Assert.Equal(journal.Records[^1].TempName, items[1].TempLeft);
    }

    private static void SourceWholeAndNoPartUnderTheName(Matrix.Run run, SortedDictionary<string, string> before,
        bool openElsewhere)
    {
        var after = run.Disk.Snapshot();
        foreach (var (path, content) in before) Assert.Equal(content, after[path]);
        var made = after.Keys.Except(before.Keys).ToList();
        var whole = made.Remove(To + @"\a.txt");
        if (whole)
        {
            Assert.Equal(before[From + @"\a.txt"], after[To + @"\a.txt"]);
            Assert.True(run.Disk.Find(To + @"\a.txt")!.Streams.ContainsKey(Mark));
        }
        // Anything else is a temporary file, never the file that keeps the folder from becoming a junction.
        Assert.All(made, path => Assert.Matches(@"^C:\\to\\~ff-[0-9a-f]{32}\.tmp$", path));
        if (made.Count > 0)
        {
            // Its name was on record before it was there.
            var intended = Assert.Single(run.Journal.Records, r => r.Step == JournalStep.Intended);
            Assert.EndsWith(intended.TempName!, Assert.Single(made));
        }
        if (run.Result?.Items[0] is not { } item) return;
        switch (item.Outcome)
        {
            case Outcome.Done: Assert.True(whole); break;
            case Outcome.Refused or Outcome.Failed or Outcome.Cancelled: Assert.False(whole); break;
        }
        // A file that another program writes to is never plainly done. One that was only found "in use" is taken so too.
        if (item.Outcome == Outcome.Done)
        {
            if (openElsewhere) Assert.Equal(Reason.CopiedWhileOpen, item.Reason);
            else if (run.Fault != Fault.InUse) Assert.NotEqual(Reason.CopiedWhileOpen, item.Reason);
        }
        // A temporary file that stays is always told.
        if (made.Count > 0) Assert.EndsWith(item.TempLeft!, made[0]);
    }

    [Fact]
    public void ACopyBrokenAtAnyCallNeverHarmsTheSourceNorNamesAPart()
    {
        var before = Disk().Snapshot();
        Matrix.Every("copy", Disk, (disk, operations) => Do(operations, Copying(disk, "a.txt")),
            run => SourceWholeAndNoPartUnderTheName(run, before, openElsewhere: false));
    }

    [Fact]
    public void ACopyOfAFileOpenElsewhereBrokenAtAnyCall()
    {
        FakeFiles.Handle? writer = null;
        FakeFiles Open()
        {
            var disk = Disk();
            writer = new FakeFiles.Handle(disk.Find(From + @"\a.txt")!, FakeFiles.Right.Write, FakeFiles.Right.All);
            return disk;
        }
        var before = Disk().Snapshot();
        Matrix.Every("copy of an open file", Open, (disk, operations) =>
        {
            try { return Do(operations, Copying(disk, "a.txt")); }
            finally { writer!.Dispose(); }
        }, run => SourceWholeAndNoPartUnderTheName(run, before, openElsewhere: true));
    }

    [Fact]
    public void ACopyThatNeverCalledBackIsNotTakenAndWhatIsThereIsTold()
    {
        var disk = Disk();
        disk.Silent = true;
        var item = Do(Over(disk), Copying(disk, "a.txt")).Items[0];
        Assert.Equal((Outcome.Failed, Reason.SystemError), (item.Outcome, item.Reason));
        Assert.Equal([item.TempLeft!, "other.txt"], In(disk, To).OrderByDescending(n => n == item.TempLeft));
    }

    [Fact]
    public void AReadOnlyTemporaryFileIsReportedWithoutClearingReadOnly()
    {
        var first = Disk();
        first.Find(From + @"\a.txt")!.Attributes = FileAttributes.ReadOnly;
        var counting = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(counting, counting), Copying(first, "a.txt"));
        // The flush comes after the attributes of the source, read-only among them, are on the temporary file.
        var disk = Disk();
        disk.Find(From + @"\a.txt")!.Attributes = FileAttributes.ReadOnly;
        var faulty = new Faulty(disk, new MemoryJournal(), counting.Names.IndexOf("Flush") + 1, Fault.Refused);
        var item = Do(new FileOperations(faulty, faulty), Copying(disk, "a.txt")).Items[0];
        Assert.Equal(Outcome.Failed, item.Outcome);
        Assert.NotNull(item.TempLeft);
        Assert.Equal(["other.txt", item.TempLeft], In(disk, To));
        Assert.True(disk.Find(To + @"\" + item.TempLeft)!.Attributes.HasFlag(FileAttributes.ReadOnly));
        Assert.DoesNotContain("Delete", faulty.Names);
    }

    [Fact]
    public void AFileThatGoesOfflineAfterThePlanIsNotRead()
    {
        var disk = Disk();
        var operations = Over(disk);
        var plan = operations.Prepare(Copying(disk, "a.txt"), default);
        disk.Find(From + @"\a.txt")!.Attributes |= FileAttributes.Offline;
        var item = operations.Execute(plan, Nothing, null, default).Items[0];
        Assert.Equal((Outcome.Refused, Reason.OnlineOnly), (item.Outcome, item.Reason));
        Assert.Equal(["other.txt"], In(disk, To));
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void OnAServerTheAnchorIsThereForEveryItemOfARun(OperationKind kind)
    {
        var disk = Disk();
        disk.AddFile(From, "c.txt", "three");
        disk.MakeServer();
        var faulty = new Faulty(disk, new MemoryJournal());
        var seen = new List<bool>();
        faulty.Meanwhile = call =>
        {
            if (faulty.Names[call - 1] == (kind == OperationKind.Copy ? "Copy" : "Rename"))
                seen.Add(disk.Find(To)!.Children.Count(c => c.Name.EndsWith(".hold", StringComparison.Ordinal)) == 1);
        };
        var operations = new FileOperations(faulty, faulty);
        var plan = operations.Prepare(new(kind, disk.Choose(From, "a.txt", "b.txt", "c.txt"), To, null), default);
        Assert.All(operations.Execute(plan, Nothing, null, default).Items, i => Assert.Equal(Outcome.Done, i.Outcome));
        Assert.Equal([true, true, true], seen);
        Assert.Equal(1, faulty.Names.Count(n => n == "CreateAnchor"));
        Assert.DoesNotContain(In(disk, To), n => n.EndsWith(".hold", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".hold")]
    [InlineData("to")]
    public void OnAServerAHandleThatIsLostIsNotTrustedByItsName(string lost)
    {
        var disk = Disk();
        disk.MakeServer();
        var faulty = new Faulty(disk, new MemoryJournal());
        var done = false;
        faulty.Meanwhile = call =>
        {
            // The anchor between two items, or the target folder during the first copy. The names still answer.
            if (done || faulty.Names[call - 1] != "Copy") return;
            var target = disk.Find(To)!;
            var handles = lost == "to" ? target.Open
                : target.Children.Single(c => c.Name.EndsWith(".hold", StringComparison.Ordinal)).Open;
            foreach (var handle in handles) handle.Dead = true;
            done = true;
        };
        var operations = new FileOperations(faulty, faulty);
        var plan = operations.Prepare(new(OperationKind.Copy, disk.Choose(From, "a.txt", "b.txt"), To, null), default);
        var held = faulty.Names.Count(n => n == "HoldFolder");
        var result = operations.Execute(plan, Nothing, null, default);
        Assert.Equal((Outcome.Done, Reason.None), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.Equal(lost == "to" ? Outcome.Failed : Outcome.Done, result.Items[0].Outcome);
        // Held twice for the source and the target, and once more for a folder that was not found to be itself.
        Assert.Equal(lost == "to" ? 3 : 2, faulty.Names.Count(n => n == "HoldFolder") - held);
        Assert.Equal(2, faulty.Names.Count(n => n == "CreateAnchor"));
        Assert.DoesNotContain(In(disk, To), n => n.EndsWith(".hold", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(OperationKind.Copy, false, false)]
    [InlineData(OperationKind.Move, false, false)]
    [InlineData(OperationKind.Copy, true, false)]
    [InlineData(OperationKind.Copy, false, true)]
    [InlineData(OperationKind.Copy, true, true)]
    [InlineData(OperationKind.Move, true, false)]
    [InlineData(OperationKind.Move, false, true)]
    [InlineData(OperationKind.Move, true, true)]
    public void AServerFolderIsCheckedBeforeReuseAndHeldAgainIfLost(OperationKind kind, bool source, bool target)
    {
        var disk = Disk();
        disk.MakeServer();
        var files = new Faulty(disk, new MemoryJournal());
        var operations = new FileOperations(files, files);
        var plan = operations.Prepare(new(kind, disk.Choose(From, "a.txt", "b.txt"), To, null), default);
        var before = files.Calls;
        var between = 0;
        var result = operations.Execute(plan, Nothing, new Listening(p =>
        {
            if (p.Phase != OperationPhase.Working || p.Number != 0) return;
            between = files.Calls;
            if (source) foreach (var h in disk.Find(From)!.Open) h.Dead = true;
            if (target) foreach (var h in disk.Find(To)!.Open) h.Dead = true;
        }), default);
        Assert.All(result.Items, i => Assert.Equal(Outcome.Done, i.Outcome));
        Assert.True(between > before);
        Assert.Equal("Stamp", files.Names[between]);
        if (!source) Assert.Equal("Stamp", files.Names[between + 1]);
        Assert.Equal(2 + (source ? 1 : 0) + (target ? 1 : 0), files.Names.Skip(before).Count(n => n == "HoldFolder"));
        Assert.Equal(target ? 2 : 1, files.Names.Count(n => n == "CreateAnchor"));
        Assert.Equal(["a.txt", "b.txt", "other.txt"], In(disk, To));
        Assert.Equal(0, disk.OpenHandles);
    }

    [Theory]
    [InlineData(OperationKind.Copy, From, Reason.SourceChanged)]
    [InlineData(OperationKind.Copy, To, Reason.TargetChanged)]
    [InlineData(OperationKind.Move, From, Reason.SourceChanged)]
    [InlineData(OperationKind.Move, To, Reason.TargetChanged)]
    public void AReplacementAtTheSameNameOnTheServerIsRefused(OperationKind kind, string path, Reason why)
    {
        foreach (bool lost in new[] { false, true })
        {
            var disk = Disk();
            disk.MakeServer();
            var files = new Faulty(disk, new MemoryJournal());
            var operations = new FileOperations(files, files);
            var plan = operations.Prepare(new(kind, disk.Choose(From, "a.txt", "b.txt"), To, null), default);
            var after = 0;
            var result = operations.Execute(plan, Nothing, new Listening(p =>
            {
                if (p.Phase != OperationPhase.Working || p.Number != 0) return;
                after = files.Calls;
                var node = disk.Find(path)!;
                if (lost) foreach (var handle in node.Open) handle.Dead = true;
                node.Id += 1000;
            }), default);
            Assert.Equal(Outcome.Done, result.Items[0].Outcome);
            Assert.Equal((Outcome.Refused, why), (result.Items[1].Outcome, result.Items[1].Reason));
            Assert.DoesNotContain(files.Names.Skip(after), n => n is "Copy" or "Rename" or "CreateAnchor");
            Assert.Equal("second", disk.Text(disk.Find(From + @"\b.txt")!));
            Assert.Equal(["a.txt", "other.txt"], In(disk, To));
            Assert.Equal(0, disk.OpenHandles);
        }
    }

    [Theory]
    [InlineData(OperationKind.Copy)]
    [InlineData(OperationKind.Move)]
    public void AFailedFolderProbeRequiresASuccessfulReopenBeforeAnyChange(OperationKind kind)
    {
        var at = 0;
        foreach (var fault in new[] { Fault.Lost, Fault.LostFrom })
        {
            foreach (var probe in new[] { 0, 1, 2 })
            {
                var disk = Disk();
                disk.MakeServer();
                var files = new Faulty(disk, new MemoryJournal(), probe == 0 ? 0 : at + probe, fault);
                var operations = new FileOperations(files, files);
                var plan = operations.Prepare(new(kind, disk.Choose(From, "a.txt", "b.txt"), To, null), default);
                var result = operations.Execute(plan, Nothing, new Listening(p =>
                {
                    if (probe == 0 && p.Phase == OperationPhase.Working && p.Number == 0) at = files.Calls;
                }), default);
                Assert.True(at > 0);
                Assert.Equal(Outcome.Done, result.Items[0].Outcome);
                Assert.Equal("Stamp", files.Names[at]);
                if (probe != 1) Assert.Equal("Stamp", files.Names[at + 1]);
                if (probe != 0) Assert.Equal("HoldFolder", files.Names[at + probe]);
                if (probe == 0 || fault == Fault.Lost) Assert.Equal(Outcome.Done, result.Items[1].Outcome);
                else
                {
                    Assert.Equal(Reason.ConnectionLost, result.Items[1].Reason);
                    Assert.DoesNotContain(files.Names.Skip(at), n => n is "Copy" or "Rename" or "CreateAnchor");
                    Assert.Equal("second", disk.Text(disk.Find(From + @"\b.txt")!));
                    Assert.Null(disk.Find(To + @"\b.txt"));
                }
                Assert.Equal(0, disk.OpenHandles);
            }
        }
    }

    [Fact]
    public void WhenTheSessionIsLostTheNewTargetIsAskedAboutStreamsToo()
    {
        var disk = Disk();
        disk.MakeServer(To);
        var result = Do(Over(disk), Copying(disk, "b.txt", "a.txt"), progress: new Listening(p =>
        {
            if (p.Phase != OperationPhase.Working || p.Number != 0) return;
            var target = disk.Find(To)!;
            foreach (var h in target.Open) h.Dead = true;
            target.Volume.KeepsStreams = false;
        }));
        Assert.Equal(Outcome.Done, result.Items[0].Outcome);
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.Equal(["b.txt", "other.txt"], In(disk, To));
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void ADeadHandleCannotAnswerOrChangeAnythingEvenWhenTheNameStillWorks()
    {
        var disk = Disk();
        disk.MakeServer();
        Assert.True(disk.HoldFolder(From, out var source).Ok);
        Assert.True(disk.HoldFolder(To, out var target).Ok);
        using var from = source!;
        using var to = target!;
        Assert.True(disk.Open(from, "a.txt", Use.Finish, out var file).Ok);
        using var held = file!;
        Assert.True(disk.OpenContent(held, Mark, false, true, out var stream).Ok);
        using var content = stream!;
        foreach (var h in disk.Find(From + @"\a.txt")!.Open) h.Dead = true;
        ((FakeFiles.Handle)from).Dead = true;
        Assert.False(held.KeepsWritersOut);
        Assert.False(disk.Open(from, "a.txt", Use.Read, out _).Ok);
        Assert.False(disk.CreateFolder(from, "new", out _).Ok);
        Assert.False(disk.Stamp(held, out _).Ok);
        Assert.False(disk.FinalPath(held, out _).Ok);
        Assert.False(disk.Rename(held, to, "new.txt").Ok);
        Assert.False(disk.Delete(held).Ok);
        Assert.Null(disk.ReadAccess(held));
        Assert.False(disk.CreateAnchor(from, "new.hold", out _).Ok);
        Assert.False(disk.Copy(from, "a.txt", to, "new.txt", null!).Ok);
        Assert.False(disk.Copy(to, "other.txt", from, "new.txt", null!).Ok);
        Assert.False(disk.OpenContent(held, Mark, false, true, out _).Ok);
        Assert.False(content.Read(0, new byte[8], out _).Ok);
        Assert.False(disk.FileSystem(held, out _).Ok);
        Assert.False(disk.Streams(held, out _).Ok);
        Assert.False(disk.KeepsStreams(from, out _).Ok);
        Assert.False(disk.SetBasic(held, FileAttributes.Hidden, 1).Ok);
        Assert.False(disk.Flush(held).Ok);
        Assert.True(disk.Open(to, "other.txt", Use.ChangeFile, out var other).Ok);
        using (other) Assert.False(disk.Rename(other!, from, "moved.txt").Ok);
        using var again = Held(disk, From, "a.txt");
        Assert.True(disk.Stamp(again, out _).Ok);
        Assert.Equal(["a.txt", "b.txt", "dir"], In(disk, From));
        Assert.Equal(["other.txt"], In(disk, To));
    }

    [Theory]
    [InlineData(From, Reason.SourceChanged)]
    [InlineData(To, Reason.TargetChanged)]
    public void ANameCannotIdentifyAnUnnumberedFolderAfterTheServerLostIt(string path, Reason why)
    {
        var disk = Disk();
        disk.MakeServer();
        disk.Find(path)!.Volume.GivesIds = false;
        var result = Do(Over(disk), Copying(disk, "a.txt", "b.txt"), progress: new Listening(p =>
        {
            if (p.Phase == OperationPhase.Working && p.Number == 0)
                foreach (var handle in disk.Find(path)!.Open) handle.Dead = true;
        }));
        Assert.Equal(Outcome.Done, result.Items[0].Outcome);
        Assert.Equal((Outcome.Refused, why), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.Equal(["a.txt", "other.txt"], In(disk, To));
        Assert.Equal(0, disk.OpenHandles);
    }

    [Fact]
    public void WhetherTheTargetKeepsStreamsIsAskedAgainWhileItHasNotSaid()
    {
        var disk = Disk();
        var faulty = new Faulty(disk, new MemoryJournal());
        var operations = new FileOperations(faulty, faulty);
        var plan = operations.Prepare(Copying(disk, "a.txt", "b.txt"), default);
        var before = faulty.Calls;
        Assert.All(operations.Execute(plan, Nothing, null, default).Items, i => Assert.Equal(Outcome.Done, i.Outcome));
        Assert.Equal(1, faulty.Names.Skip(before).Count(n => n == "KeepsStreams"));
        var at = faulty.Names.FindIndex(before, n => n == "KeepsStreams") + 1;

        var again = Disk();
        var failing = new Faulty(again, new MemoryJournal(), at, Fault.Refused);
        var other = new FileOperations(failing, failing);
        var second = other.Prepare(Copying(again, "a.txt", "b.txt"), default);
        var result = other.Execute(second, Nothing, null, default);
        // The first item has to ask the user, because it has a stream and nothing is known; the second asks the volume.
        Assert.Equal([Outcome.Refused, Outcome.Done], result.Items.Select(i => i.Outcome));
        Assert.Equal(2, failing.Names.Skip(before).Count(n => n == "KeepsStreams"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASourceWhoseTimeOfWritingIsNoDateIsNotCopied(bool zeroFileTime)
    {
        var disk = Disk();
        var missing = zeroFileTime ? ItemStamp.Ticks(0) : 0;
        disk.Find(From + @"\a.txt")!.Modified = missing;
        var operations = Over(disk);
        var plan = operations.Prepare(Copying(disk, "a.txt"), default);
        Assert.Equal(Reason.NoValidTime, plan.Items[0].Refused);
        var later = operations.Prepare(Copying(disk, "b.txt"), default);
        disk.Find(From + @"\b.txt")!.Modified = missing;
        var item = Assert.Single(operations.Execute(later, Nothing, null, default).Items);
        Assert.Equal((Outcome.Refused, Reason.SourceChanged), (item.Outcome, item.Reason));
        Assert.Equal(["other.txt"], In(disk, To));
        disk.Find(From + @"\b.txt")!.Modified = ItemStamp.Ticks(1);
        Assert.Equal(Reason.None, operations.Prepare(Copying(disk, "b.txt"), default).Items[0].Refused);
    }

    private sealed class Ticking : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => ++Now;
    }

    private sealed class Listening(Action<OperationProgress> heard) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => heard(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACopyIsToldAsItStartsAndACancelAsSoonAsItIsAsked(bool silent)
    {
        var disk = Disk();
        disk.Silent = silent;
        var clock = new Ticking();
        var faulty = new Faulty(disk, new MemoryJournal());
        var operations = new FileOperations(faulty, faulty, clock);
        var plan = operations.Prepare(Copying(disk, "a.txt"), default);
        var heard = new List<OperationProgress>();
        using var stop = new CancellationTokenSource();
        var told = false;
        faulty.Meanwhile = call =>
        {
            if (faulty.Names[call - 1] != "Copy") return;
            Assert.Equal(OperationPhase.Copying, heard[^1].Phase);
            stop.Cancel();
            // Before the copy has returned, or said anything.
            told = heard[^1].Phase == OperationPhase.Cancelling;
        };
        operations.Execute(plan, Nothing, new Listening(heard.Add), stop.Token);
        Assert.True(told);
        Assert.Equal(heard.Select(h => h.HeardAt).Order(), heard.Select(h => h.HeardAt));
        Assert.All(heard, h => Assert.True(h.HeardAt > 0));
        // No later phase can replace the cancellation, even at the end of the run.
        var after = heard.SkipWhile(h => h.Phase != OperationPhase.Cancelling).ToList();
        Assert.DoesNotContain(after, h => h.Phase == OperationPhase.Copying);
        Assert.Equal(OperationPhase.Cancelling, Assert.Single(after).Phase);
        Assert.Equal(OperationPhase.Cancelling, heard[^1].Phase);
    }

    [Theory]
    [InlineData("Streams")]
    [InlineData("SetBasic")]
    [InlineData("Flush")]
    [InlineData("Stamp")]
    [InlineData("Journal TempComplete")]
    public void CancellationIsReportedInsideTheCheckBeforeItReturns(string step)
    {
        var disk = Disk();
        using var stop = new CancellationTokenSource();
        var files = new Faulty(disk, new MemoryJournal());
        var operations = new FileOperations(files, files);
        var plan = operations.Prepare(Copying(disk, "a.txt", "b.txt"), default);
        var heard = new List<OperationProgress>();
        var inside = false;
        files.Meanwhile = call =>
        {
            if (stop.IsCancellationRequested || files.Names[call - 1] != step) return;
            if (!files.Names.Contains(step == "Stamp" ? "Flush" : "Open Finish")) return;
            stop.Cancel();
            inside = heard[^1].Phase == OperationPhase.Cancelling;
        };
        var result = operations.Execute(plan, Nothing, new Listening(heard.Add), stop.Token);
        Assert.True(inside);
        Assert.All(result.Items, i => Assert.Equal(Outcome.Cancelled, i.Outcome));
        Assert.DoesNotContain("Rename", files.Names);
        Assert.Equal(["a.txt", "b.txt", "dir"], In(disk, From));
        Assert.NotNull(result.Items[0].TempLeft);
        Assert.Equal(["other.txt", result.Items[0].TempLeft], In(disk, To));
        Assert.All(result.Items.Skip(1), item => Assert.Null(item.TempLeft));
        var last = Assert.Single(heard, h => h.Phase == OperationPhase.Cancelling);
        Assert.Equal(last, heard[^1]);
        Assert.Equal(heard[^2].Bytes, last.Bytes);
        Assert.Equal(0, last.Number);
    }

    [Fact]
    public void CancellingFromInsideAReportCannotDeliverACopyReportAfterIt()
    {
        var disk = Disk();
        var heard = new List<OperationProgress>();
        using var stop = new CancellationTokenSource();
        var result = Do(Over(disk), Copying(disk, "a.txt", "b.txt"), stop: stop.Token, progress: new Listening(p =>
        {
            if (p.Phase == OperationPhase.Copying && p.Bytes > 0) stop.Cancel();
            // A nested cancellation callback would be seen before the copy report here.
            heard.Add(p);
        }));
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(OperationPhase.Cancelling, heard[^1].Phase);
        Assert.Single(heard, h => h.Phase == OperationPhase.Cancelling);
        Assert.True(heard[^1].Bytes > 0);
        Assert.All(result.Items, i => Assert.Equal(Outcome.Cancelled, i.Outcome));
        Assert.NotNull(result.Items[0].TempLeft);
        Assert.Equal(["other.txt", result.Items[0].TempLeft], In(disk, To));
        Assert.All(result.Items.Skip(1), item => Assert.Null(item.TempLeft));
    }

    [Fact]
    public async Task CancellationFromAnotherThreadIsNotDeliveredInParallelWithProgress()
    {
        var disk = Disk();
        using var stop = new CancellationTokenSource();
        var heard = new System.Collections.Concurrent.ConcurrentQueue<OperationProgress>();
        var active = 0;
        var overlap = false;
        Task? cancelling = null;
        var result = Do(Over(disk), Copying(disk, "a.txt"), stop: stop.Token, progress: new Listening(p =>
        {
            if (Interlocked.Increment(ref active) != 1) overlap = true;
            if (p.Phase == OperationPhase.Copying && p.Bytes > 0) cancelling ??= stop.CancelAsync();
            heard.Enqueue(p);
            Interlocked.Decrement(ref active);
        }));
        Assert.NotNull(cancelling);
        await cancelling;
        Assert.False(overlap);
        Assert.Equal(OperationPhase.Cancelling, heard.Last().Phase);
        Assert.Single(heard, h => h.Phase == OperationPhase.Cancelling);
        Assert.Equal(Outcome.Cancelled, Assert.Single(result.Items).Outcome);
        Assert.NotNull(result.Items[0].TempLeft);
        Assert.Equal(["other.txt", result.Items[0].TempLeft], In(disk, To));
        Assert.All(result.Items.Skip(1), item => Assert.Null(item.TempLeft));
    }

    [Fact]
    public void TheThreadAskingToStopDoesNotWaitForAListenerThatIsWaitingForIt()
    {
        using var stop = new CancellationTokenSource();
        var returned = false;
        var heard = new List<OperationPhase>();
        Thread? other = null;
        using var reports = new OperationReports(new Listening(p =>
        {
            if (p.Phase == OperationPhase.Copying)
            {
                other = new Thread(stop.Cancel);
                other.Start();
                returned = other.Join(TimeSpan.FromSeconds(3));
            }
            heard.Add(p.Phase);
        }), TimeProvider.System, stop.Token);
        reports.Report(new OperationProgress(1, 0, 0) { Phase = OperationPhase.Copying });
        Assert.NotNull(other);
        Assert.True(other.Join(TimeSpan.FromSeconds(3)));
        Assert.True(returned);
        Assert.Equal([OperationPhase.Copying, OperationPhase.Cancelling], heard);
    }

    [Fact]
    public void AnAnchorThatAServerDroppedIsMadeAnew()
    {
        var disk = Disk();
        disk.MakeServer();
        var faulty = new Faulty(disk, new MemoryJournal());
        var dropped = false;
        faulty.Meanwhile = call =>
        {
            // Before the second item looks for the anchor of the first, as after a session that was lost.
            if (dropped || faulty.Names[call - 1] != "Open Look" || !faulty.Names.Contains("Rename")) return;
            var anchor = disk.Find(To)!.Children.SingleOrDefault(c => c.Name.EndsWith(".hold", StringComparison.Ordinal));
            if (anchor is null) return;
            FakeFiles.Remove(anchor);
            dropped = true;
        };
        var operations = new FileOperations(faulty, faulty);
        var plan = operations.Prepare(new(OperationKind.Copy, disk.Choose(From, "a.txt", "b.txt"), To, null), default);
        Assert.All(operations.Execute(plan, Nothing, null, default).Items, i => Assert.Equal(Outcome.Done, i.Outcome));
        Assert.Equal((true, 2), (dropped, faulty.Names.Count(n => n == "CreateAnchor")));
        Assert.Equal(["a.txt", "b.txt", "other.txt"], In(disk, To));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedDiagnosticCannotChangeTheResultOrTheRemainingJobs(bool journalFails)
    {
        var disk = Disk();
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new DiagnosticEvents(() =>
        {
            attempted.TrySetResult();
            throw new IOException("diagnostic unavailable");
        });
        IOperationJournal journal = journalFails ? new FailingAt(JournalStep.Intended) : new MemoryJournal();
        var operations = new FileOperations(disk, journal, reports: reports);
        if (!journalFails) disk.Find(@"C:\")!.Volume.Free = 8;
        var before = disk.Snapshot();
        var items = Do(operations, Copying(disk, "a.txt", "b.txt")).Items;
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(Outcome.Failed, items[0].Outcome);
        Assert.Equal(journalFails, items[0].NotRecorded);
        Assert.Equal(journalFails ? Reason.JournalFailed : Reason.DiskFull, items[0].Reason);
        if (journalFails)
        {
            Assert.Equal((Outcome.Failed, Reason.JournalFailed), (items[1].Outcome, items[1].Reason));
            Assert.Equal(before, disk.Snapshot());
        }
        else
        {
            Assert.Equal(Outcome.Done, items[1].Outcome);
            Assert.Equal(["b.txt", "other.txt"], In(disk, To));
            Assert.Equal("second", Encoding.UTF8.GetString(disk.Find(To + @"\b.txt")!.Data));
        }
        Assert.Equal("the whole content", Encoding.UTF8.GetString(disk.Find(From + @"\a.txt")!.Data));
        Assert.Equal("second", Encoding.UTF8.GetString(disk.Find(From + @"\b.txt")!.Data));
    }
}

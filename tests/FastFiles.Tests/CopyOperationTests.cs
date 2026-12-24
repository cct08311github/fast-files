using System.Text;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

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
        var disk = Disk();
        var faulty = new Faulty(disk, new MemoryJournal(), asked, Fault.Refused);
        var confirmed = Nothing with { Confirmed = Confirmed.LosesStreams };
        var item = Do(new FileOperations(faulty, faulty), Copying(disk, "a.txt"), confirmed).Items[0];
        Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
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
            Assert.Equal(["other.txt"], In(disk, To));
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

    private static FakeFiles OnAServer(bool enforces)
    {
        var disk = Disk();
        var server = disk.AddVolume(@"S:\", 9).Volume;
        (server.OnServer, server.EnforcesSharing) = (true, enforces);
        disk.AddFolder(@"S:\", "from");
        disk.AddFile(@"S:\from", "a.txt", "one");
        disk.AddFile(@"S:\from", "b.txt", "two");
        return disk;
    }

    [Theory]
    [InlineData(true, Reason.None)]
    [InlineData(false, Reason.WriterUnknown)]
    public void AServerHasToShowOnceThatItEnforcesSharing(bool enforces, Reason expected)
    {
        var disk = OnAServer(enforces);
        var faulty = new Faulty(disk, new MemoryJournal());
        var operations = new FileOperations(faulty, faulty);
        var request = new OperationRequest(OperationKind.Copy, disk.Choose(@"S:\from", "a.txt", "b.txt"), To, null);
        var plan = operations.Prepare(request, default);
        Assert.Equal(enforces ? 0 : 2, plan.Warnings.Count(w => w.Kind == WarningKind.WriterUnknown));
        var before = faulty.Names.Count(n => n == "Open ProbeRead");
        var items = operations.Execute(plan, Nothing, null, default).Items;
        Assert.All(items, i => Assert.Equal((Outcome.Done, expected), (i.Outcome, i.Reason)));
        Assert.Equal((1, 2), (before, faulty.Names.Count(n => n == "Open ProbeRead")));
    }

    [Fact]
    public void AnyOtherAnswerToTheProbeIsUnknownToo()
    {
        var disk = OnAServer(true);
        var request = new OperationRequest(OperationKind.Copy, disk.Choose(@"S:\from", "a.txt"), To, null);
        // The number of the probe of the run, found on a disk of its own.
        var first = OnAServer(true);
        var counting = new Faulty(first, new MemoryJournal());
        var probing = new FileOperations(counting, counting);
        var planned = probing.Prepare(request with { Items = first.Choose(@"S:\from", "a.txt") }, default);
        var mark = counting.Calls;
        probing.Execute(planned, Nothing, null, default);
        var probe = counting.Names.FindIndex(mark, n => n == "Open ProbeRead") + 1;
        var faulty = new Faulty(disk, new MemoryJournal(), probe, Fault.Refused);
        var item = Do(new FileOperations(faulty, faulty), request).Items[0];
        Assert.Equal((Outcome.Done, Reason.WriterUnknown), (item.Outcome, item.Reason));
    }

    [Theory]
    [InlineData(Reason.CopiedWhileOpen)]
    [InlineData(Reason.WriterUnknown)]
    public void ACopyInDoubtReplacesNothingAndIsNoMove(Reason doubt)
    {
        Assert.Equal(ConflictChoice.KeepBoth, FileOperations.BeforeReplacing(ConflictChoice.Overwrite, doubt));
        Assert.Equal(ConflictChoice.Skip, FileOperations.BeforeReplacing(ConflictChoice.Skip, doubt));
        Assert.Equal(ConflictChoice.Overwrite, FileOperations.BeforeReplacing(ConflictChoice.Overwrite, Reason.None));
        Assert.False(FileOperations.MayMoveAcross(doubt));
        Assert.True(FileOperations.MayMoveAcross(Reason.None));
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

    [Fact]
    public void CancelInsideAFileLeavesNoTemporaryFile()
    {
        var disk = Disk();
        using var stop = new CancellationTokenSource();
        var items = Do(Over(disk), Copying(disk, "a.txt", "b.txt"), stop: stop.Token, progress: new Stopping(stop)).Items;
        Assert.All(items, i => Assert.Equal((Outcome.Cancelled, (string?)null), (i.Outcome, i.TempLeft)));
        Assert.Equal(["other.txt"], In(disk, To));
    }

    [Fact]
    public void CancelAtAnyMomentLeavesAWholeFileOrNone()
    {
        var first = Disk();
        var counting = new Faulty(first, new MemoryJournal());
        Do(new FileOperations(counting, counting), Copying(first, "a.txt"));
        for (var at = 1; at <= counting.Calls; at++)
        {
            var disk = Disk();
            using var stop = new CancellationTokenSource();
            var faulty = new Faulty(disk, new MemoryJournal());
            var moment = at;
            faulty.Meanwhile = call => { if (call == moment) stop.Cancel(); };
            var operations = new FileOperations(faulty, faulty);
            var plan = operations.Prepare(Copying(disk, "a.txt"), default);
            var item = operations.Execute(plan, Nothing, null, stop.Token).Items[0];
            var done = item.Outcome == Outcome.Done;
            Assert.Equal(done ? ["a.txt", "other.txt"] : ["other.txt"], In(disk, To));
            if (done) Assert.Equal("the whole content", disk.Text(disk.Find(To + @"\a.txt")!));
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

    [Theory]
    [InlineData(true, Outcome.Done, Reason.None)]
    [InlineData(false, Outcome.Refused, Reason.CannotHoldTarget)]
    public void AServerWhoseAnchorDoesNotResistGetsNothing(bool enforces, Outcome outcome, Reason reason)
    {
        var disk = OnAServer(enforces);
        disk.AddFile(From, "c.txt", "new");
        var item = Do(Over(disk), Copying(disk, "c.txt") with { TargetFolder = @"S:\from" }).Items[0];
        Assert.Equal((outcome, reason, (string?)null), (item.Outcome, item.Reason, item.TempLeft));
        Assert.Equal(enforces ? ["a.txt", "b.txt", "c.txt"] : ["a.txt", "b.txt"], In(disk, @"S:\from"));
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
        Assert.Empty(In(disk, @"C:\elsewhere"));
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
    public void AnUnexpectedFaultEndsItsItemCleansUpAndKeepsTheOthers()
    {
        var disk = Disk();
        var journal = new MemoryJournal();
        var calls = 0;
        disk.WhileCopying = () => { if (++calls == 2) throw new InvalidOperationException("Unforeseen."); };
        var items = Do(new FileOperations(disk, journal), Copying(disk, "a.txt", "b.txt")).Items;
        Assert.Equal(Outcome.Done, items[0].Outcome);
        Assert.Equal((Outcome.Failed, Reason.SystemError), (items[1].Outcome, items[1].Reason));
        // The fake leaves what it had made, as CopyFile2 would not have to: it is removed or told.
        Assert.Equal(["a.txt", "other.txt"], In(disk, To).Where(n => n != items[1].TempLeft));
        Assert.Equal(JournalStep.Failed, journal.Records[^1].Step);
    }

    private static void SourceWholeAndNoPartUnderTheName(Matrix.Run run, SortedDictionary<string, string> before)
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
        // A temporary file that stays is always told.
        if (made.Count > 0) Assert.EndsWith(item.TempLeft!, made[0]);
    }

    [Fact]
    public void ACopyBrokenAtAnyCallNeverHarmsTheSourceNorNamesAPart()
    {
        var before = Disk().Snapshot();
        Matrix.Every("copy", Disk, (disk, operations) => Do(operations, Copying(disk, "a.txt")),
            run => SourceWholeAndNoPartUnderTheName(run, before));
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
        }, run => SourceWholeAndNoPartUnderTheName(run, before));
    }
}

using System.Buffers.Binary;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class FileJournalTests : IDisposable
{
    private readonly Sandbox _box = Sandbox.Create();
    private string Data => _box.Root;
    private string Settings => Path.Combine(Data, "FastFiles");

    public FileJournalTests() => CreateSettings(Data);

    public void Dispose() => _box.Dispose();

    // The CI workspace may be shared. Give only a brand new synthetic folder its own access list.
    internal static string CreateSettings(string data, bool extraGrant = false)
    {
        var folder = new DirectoryInfo(Path.Combine(data, "FastFiles"));
        if (OperatingSystem.IsWindows())
        {
            using var me = WindowsIdentity.GetCurrent();
            var access = new DirectorySecurity();
            access.SetAccessRuleProtection(true, false);
            access.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.FullControl,
                InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
            if (extraGrant)
                access.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-21-32-43-54-40001"),
                    FileSystemRights.ReadAttributes, AccessControlType.Allow));
            folder.Create(access);
        }
        else folder.Create();
        return folder.FullName;
    }

    [Fact]
    public void NoPublicEntryPointAcceptsADestination()
    {
        // The whole public surface, so that a new way in under any name is noticed.
        var members = typeof(FileJournal).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static
                | BindingFlags.DeclaredOnly)
            .Select(member => member is MethodBase method
                ? $"{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})"
                : member.Name);
        Assert.Equal([".ctor()", "Dispose()", "Id", "Read(Guid, CancellationToken)", "ReadPages(Guid, CancellationToken)",
            "Write(JournalRecord)", "get_Id()"], members.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void UnknownOwnersAndAdditionalGrantsAreRefusedEvenWhenInherited()
    {
        const string user = "sample", system = "010100000000000512000000", admins = "01020000000000052000000020020000";
        var allowed = new AccessList(user, [new(false, 0, 1, user), new(false, 0, 1, system),
            new(false, AccessList.Inherited, 1, admins), new(true, 0, 1, "other")]);
        Assert.True(LocalStateFiles.Private(allowed, user));
        Assert.True(LocalStateFiles.Private(allowed with { Owner = system }, user));
        Assert.True(LocalStateFiles.Private(allowed with { Owner = admins }, user));
        Assert.False(LocalStateFiles.Private(null, user));
        Assert.False(LocalStateFiles.Private(allowed with { Owner = "other" }, user));
        Assert.False(LocalStateFiles.Private(allowed with { Aces = [.. allowed.Aces, new(false, 0, 1, "other")] }, user));
        Assert.False(LocalStateFiles.Private(allowed with
        {
            Aces = [.. allowed.Aces, new(false, AccessList.Inherited | AccessList.InheritOnly, 1, "other")]
        }, user));
    }

    private static JournalRecord Entry()
    {
        var remote = new FileIdentity(ulong.MaxValue, new UInt128(7, 8)) { OnServer = true };
        var local = new FileIdentity(2, UInt128.MaxValue);
        var stamp = new ItemStamp(remote, 5, 6, 7, FileAttributes.ReadOnly | FileAttributes.Hidden, 0x9000001A, 3)
        { Created = 123456789012345 };
        return new(Guid.NewGuid(), 0, JournalStep.Intended, new DateTime(638000000000000123, DateTimeKind.Utc),
            new(@"\\?\UNC\server\share\甲", remote), new(@"\\?\C:\乙", local), "old\uD800.txt", "new\uDFFF. ", "~ff-🌱.tmp",
            stamp, stamp with { Id = local, Links = 1 }, stamp with { Size = 87 }, true, false);
    }

    [Fact]
    public void ReadsAnExactSnapshotAfterEachWriteIncludingUnpairedUtf16Units()
    {
        using var journal = new FileJournal(Data);
        var first = Entry();
        journal.Write(first);
        var history = FileJournal.Read(Data, journal.Id);
        Assert.Equal(JournalProblem.None, history.Problem);
        var read = Assert.Single(history.Records);
        Assert.Equal(first, read);
        // FileIdentity equality deliberately excludes OnServer, and DateTime equality excludes Kind.
        Assert.True(read.SourceFolder.Id.OnServer);
        Assert.False(read.TargetFolder.Id.OnServer);
        Assert.True(read.Source.Id.OnServer);
        Assert.False(read.Replaced!.Id.OnServer);
        Assert.True(read.Result!.Id.OnServer);
        Assert.Equal(DateTimeKind.Utc, read.Utc.Kind);
        Assert.Equal(first, Assert.Single(history.Unfinished));
        var last = first with
        {
            Step = JournalStep.Finished, Replaced = null, TempName = null, Result = null,
            SameVolume = true, DidReplace = false, RetainsFolder = true
        };
        journal.Write(last);
        var updated = FileJournal.Read(Data, journal.Id);
        Assert.Equal(JournalProblem.None, updated.Problem);
        Assert.Equal([first, last], updated.Records);
        Assert.Empty(updated.Unfinished);
        Assert.Single(history.Records);
    }

    [Fact]
    public void OnlyTheLastStepPerOperationAndItemCanCloseAnIntent()
    {
        using var journal = new FileJournal(Data);
        var first = Entry();
        var second = Entry() with { RetainsFolder = true };
        var more = first with { Number = 1 };
        var kept = second with { Step = JournalStep.Retaining };
        var committed = first with { Step = JournalStep.Committed };
        var removed = first with { Number = 2, Step = JournalStep.SourceRemoved };
        foreach (var entry in new[] { first, more, second, more with { Step = JournalStep.TempComplete },
                 committed, kept, more with { Step = JournalStep.Failed }, removed })
            journal.Write(entry);
        Assert.Equal([committed, kept, removed], FileJournal.Read(Data, journal.Id).Unfinished);
        journal.Write(kept with { Step = JournalStep.Retained });
        journal.Write(removed with { Step = JournalStep.Finished });
        Assert.Equal(committed, Assert.Single(FileJournal.Read(Data, journal.Id).Unfinished));
    }

    [Fact]
    public void EmptyRunIsDifferentFromALostHeaderOrAFileCopiedUnderAnotherId()
    {
        Guid id;
        using (var journal = new FileJournal(Data)) id = journal.Id;
        var path = Assert.Single(Directory.GetFiles(Settings));
        var history = FileJournal.Read(Data, id);
        Assert.Equal(JournalProblem.None, history.Problem);
        Assert.Empty(history.Records);
        var bytes = File.ReadAllBytes(path);
        using var wrongId = new MemoryStream(bytes);
        Assert.Equal(JournalProblem.Damaged, FileJournal.Read(wrongId, Guid.NewGuid()).Problem);
        for (var cut = 0; cut < bytes.Length; cut++)
        {
            using var partial = new MemoryStream(bytes, 0, cut);
            Assert.Equal(JournalProblem.Damaged, FileJournal.Read(partial, id).Problem);
        }
        File.WriteAllBytes(path, Array.Empty<byte>());
        Assert.Equal(JournalProblem.Damaged, FileJournal.Read(Data, id).Problem);
    }

    private (Guid Id, string Path, byte[] Bytes, int FirstEnd) TwoSteps(JournalRecord first)
    {
        using var journal = new FileJournal(Data);
        journal.Write(first);
        var path = Assert.Single(Directory.GetFiles(Settings));
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int firstEnd = (int)file.Length;
        journal.Write(first with { Step = JournalStep.Finished });
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return (journal.Id, path, bytes, firstEnd);
    }

    [Fact]
    public void EveryShortFrameIsReportedWithoutGuessingOrRepairingAnything()
    {
        var first = Entry();
        var (id, path, bytes, end) = TwoSteps(first);
        for (int cut = end + 1; cut < bytes.Length; cut++)
        {
            using var stream = new MemoryStream(bytes, 0, cut);
            var read = FileJournal.Read(stream, id);
            Assert.Equal(JournalProblem.Damaged, read.Problem);
            Assert.Equal(first, Assert.Single(read.Records));
            Assert.Equal(first, Assert.Single(read.Unfinished));
        }
        File.WriteAllBytes(path, bytes[..^1]);
        var history = FileJournal.Read(Data, id);
        Assert.Equal(JournalProblem.Damaged, history.Problem);
        Assert.Equal(first, Assert.Single(history.Unfinished));
        Assert.Equal(bytes[..^1], File.ReadAllBytes(path));
    }

    [Fact]
    public void ACorruptHeaderRecordOrChecksumStopsBeforeLaterValidData()
    {
        var first = Entry();
        var (id, _, bytes, end) = TwoSteps(first);
        for (int i = 0; i < end; i++)
        {
            bytes[i] ^= 1;
            using var stream = new MemoryStream(bytes);
            var read = FileJournal.Read(stream, id);
            Assert.Equal(JournalProblem.Damaged, read.Problem);
            Assert.Empty(read.Records);
            bytes[i] ^= 1;
        }
        // A valid first frame cannot be replayed as the second one.
        var repeat = (byte[])bytes.Clone();
        int frameSize = bytes.Length - end;
        repeat.AsSpan(end - frameSize, frameSize).CopyTo(repeat.AsSpan(end));
        using var repeated = new MemoryStream(repeat);
        var history = FileJournal.Read(repeated, id);
        Assert.Equal(JournalProblem.Damaged, history.Problem);
        Assert.Equal(first, Assert.Single(history.Records));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(end), int.MaxValue);
        using var huge = new MemoryStream(bytes);
        Assert.Equal(JournalProblem.Damaged, FileJournal.Read(huge, id).Problem);
    }

    [Fact]
    public void ReadingIsBoundedByBytesAndCountAndCanBeCancelled()
    {
        var first = Entry();
        var (id, _, bytes, _) = TwoSteps(first);
        using var input = new MemoryStream(bytes);
        var byCount = FileJournal.Read(input, id, maxRecords: 1);
        Assert.Equal(JournalProblem.LimitReached, byCount.Problem);
        Assert.Equal(first, Assert.Single(byCount.Unfinished));
        input.Position = 0;
        var byBytes = FileJournal.Read(input, id, maxBytes: bytes.Length - 1);
        Assert.Equal(JournalProblem.LimitReached, byBytes.Problem);
        Assert.Equal(first, Assert.Single(byBytes.Unfinished));
        input.Position = 0;
        Assert.Equal(JournalProblem.None, FileJournal.Read(input, id, maxBytes: bytes.Length, maxRecords: 2).Problem);
        Assert.Throws<OperationCanceledException>(() => FileJournal.Read(Data, id, new CancellationToken(true)));
    }

    [Theory]
    [InlineData(JournalStep.Failed)]
    [InlineData(JournalStep.Finished)]
    public void AnotherIntentCannotEraseAnEarlierUncertainCopy(JournalStep end)
    {
        var first = Entry() with { TempName = "~ff-first.tmp" };
        var next = first with { TempName = "~ff-next.tmp" };
        Guid id;
        using (var journal = new FileJournal(Data))
        {
            id = journal.Id;
            journal.Write(first);
            journal.Write(next);
            journal.Write(next with { Step = end });
        }
        Assert.Equal(first, Assert.Single(FileJournal.Read(Data, id).Unfinished));
        using var input = File.OpenRead(Assert.Single(Directory.GetFiles(Settings)));
        var pages = FileJournal.ReadPages(input, id, maxRecords: 1).ToArray();
        Assert.Equal([first, next], pages[1].Unfinished);
        Assert.Equal(first, Assert.Single(pages[2].Unfinished));
        Assert.Equal(JournalProblem.None, pages[2].Problem);
        Assert.False(pages[2].EarlierUnfinished);
        input.Position = 0;
        var bounded = FileJournal.ReadPages(input, id, maxRecords: 1, maxPending: 1).Last();
        Assert.Empty(bounded.Unfinished);
        Assert.True(bounded.EarlierUnfinished);
    }

    [Fact]
    public void ARecordAcrossTheByteBoundaryCanCloseAnEarlierPage()
    {
        var first = Entry();
        var (id, _, bytes, end) = TwoSteps(first);
        // Enough room to see the next length but not the whole frame.
        using var input = new MemoryStream(bytes);
        var pages = FileJournal.ReadPages(input, id, maxBytes: end + 4).ToArray();
        Assert.Equal([JournalProblem.LimitReached, JournalProblem.None], pages.Select(p => p.Problem));
        Assert.Equal(first, Assert.Single(pages[0].Unfinished));
        Assert.Equal(first with { Step = JournalStep.Finished }, Assert.Single(pages[1].Records));
        Assert.Empty(pages[1].Unfinished);
        Assert.False(pages[1].EarlierUnfinished);
    }

    [Fact]
    public void AnUnfinishedTailIsVisibleAndDamageOnALaterPageStopsThere()
    {
        var first = Entry();
        var last = Entry();
        Guid id;
        using (var journal = new FileJournal(Data))
        {
            id = journal.Id;
            journal.Write(first);
            journal.Write(first with { Step = JournalStep.Finished });
            journal.Write(last);
        }
        var bytes = File.ReadAllBytes(Assert.Single(Directory.GetFiles(Settings)));
        using var input = new MemoryStream(bytes);
        var tail = FileJournal.ReadPages(input, id, maxRecords: 2).Last();
        Assert.Equal(JournalProblem.None, tail.Problem);
        Assert.Equal(last, Assert.Single(tail.Unfinished));
        Assert.Equal(last, Assert.Single(tail.Records));
        bytes[^1] ^= 1;
        input.Position = 0;
        var damaged = FileJournal.ReadPages(input, id, maxRecords: 2).Last();
        Assert.Equal(JournalProblem.Damaged, damaged.Problem);
        Assert.Empty(damaged.Records);
    }

    [Fact]
    public void PagesStopAtTheOriginalEndEvenIfMoreRecordsArrive()
    {
        using var journal = new FileJournal(Data);
        var first = Entry();
        var second = Entry();
        journal.Write(first);
        journal.Write(second);
        using var input = new FileStream(Assert.Single(Directory.GetFiles(Settings)), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var pages = FileJournal.ReadPages(input, journal.Id, maxRecords: 1).GetEnumerator();
        Assert.True(pages.MoveNext());
        Assert.Equal(JournalProblem.LimitReached, pages.Current.Problem);
        journal.Write(first with { Step = JournalStep.Finished });
        Assert.True(pages.MoveNext());
        Assert.Equal([first, second], pages.Current.Unfinished);
        Assert.Equal(JournalProblem.None, pages.Current.Problem);
        Assert.False(pages.MoveNext());
        Assert.Equal(second, Assert.Single(FileJournal.ReadPages(Data, journal.Id).Last().Unfinished));
    }

    private sealed class InterruptedRead(byte[] bytes, int end, Action interrupt) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> buffer)
        {
            int read = base.Read(buffer);
            if (Position > end) interrupt();
            return read;
        }
    }

    [Fact]
    public void AnErrorLeavesTheGoodPrefixAndCancellationStopsTheRead()
    {
        var first = Entry();
        var (id, _, bytes, end) = TwoSteps(first);
        using var broken = new InterruptedRead(bytes, end, () => throw new IOException());
        var history = FileJournal.Read(broken, id);
        Assert.Equal(JournalProblem.Unavailable, history.Problem);
        Assert.Equal(first, Assert.Single(history.Unfinished));
        using var stop = new CancellationTokenSource();
        using var cancelled = new InterruptedRead(bytes, end - 1, stop.Cancel);
        Assert.Throws<OperationCanceledException>(() => FileJournal.Read(cancelled, id, stop: stop.Token));
        Assert.Equal(end, cancelled.Position);
    }

    [Fact]
    public void DoesNotFollowAReplacementAtTheWritersName()
    {
        using var journal = new FileJournal(Data);
        var first = Entry();
        journal.Write(first);
        var current = Assert.Single(Directory.GetFiles(Settings));
        var moved = Path.Combine(Data, "kept");
        if (OperatingSystem.IsWindows())
        {
            Assert.ThrowsAny<IOException>(() => File.Move(current, moved));
            journal.Write(first with { Step = JournalStep.Finished });
            Assert.Empty(FileJournal.Read(Data, journal.Id).Unfinished);
            return;
        }
        File.Move(current, moved);
        File.WriteAllText(current, "keep");
        journal.Write(first with { Step = JournalStep.Finished });
        Assert.Equal("keep", File.ReadAllText(current));
        using var original = new FileStream(moved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var history = FileJournal.Read(original, journal.Id);
        Assert.Equal(JournalProblem.None, history.Problem);
        Assert.Equal([JournalStep.Intended, JournalStep.Finished], history.Records.Select(record => record.Step));
    }

    [Fact]
    public void ANewRunNeverAppendsToAnOldFileEvenWhenTheNameIsTaken()
    {
        using var first = new FileJournal(Data);
        using var second = new FileJournal(Data);
        Assert.NotEqual(first.Id, second.Id);
        var original = Entry();
        first.Write(original);
        second.Write(Entry());
        first.Dispose();
        Assert.Throws<IOException>(() => new FileJournal(Data, first.Id));
        Assert.Throws<ObjectDisposedException>(() => first.Write(Entry()));
        Assert.Equal(original, Assert.Single(FileJournal.Read(Data, first.Id).Records));
        Assert.Equal(2, Directory.GetFiles(Settings).Length);
        Assert.Equal(JournalProblem.Unavailable, FileJournal.Read(Data, Guid.NewGuid()).Problem);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("relative")]
    [InlineData(@"\\server\share\data")]
    [InlineData(@"\\?\C:\data")]
    [InlineData("//server/share/data")]
    public void NeverFallsBackToAnotherFolder(string data)
    {
        Assert.Throws<IOException>(() => new FileJournal(data));
        Assert.Equal(JournalProblem.Unavailable, FileJournal.Read(data, Guid.NewGuid()).Problem);
    }

    [Fact]
    public void RequiresAnExistingFolder()
    {
        var root = _box.Folder("other");
        Assert.ThrowsAny<IOException>(() => new FileJournal(root));
        Assert.False(Directory.Exists(Path.Combine(root, "FastFiles")));
    }

    [Fact]
    public void RefusesLinksForTheFolderOrFile()
    {
        var root = _box.Folder("other");
        var folder = Path.Combine(root, "FastFiles");
        Guid id;
        using (var journal = new FileJournal(Data))
        {
            id = journal.Id;
            journal.Write(Entry());
        }
        var original = Assert.Single(Directory.GetFiles(Settings));
        Links.Folder(folder, Settings);
        Assert.ThrowsAny<IOException>(() => new FileJournal(root));
        Assert.Equal(JournalProblem.Unavailable, FileJournal.Read(root, id).Problem);
        var elsewhere = _box.Folder("third");
        var link = Path.Combine(CreateSettings(elsewhere), Path.GetFileName(original));
        Links.File(link, original);
        Assert.Equal(JournalProblem.Unavailable, FileJournal.Read(elsewhere, id).Problem);
        Assert.ThrowsAny<IOException>(() => new FileJournal(elsewhere, id));
        Assert.Single(Directory.GetFiles(Settings));
        Assert.Single(FileJournal.Read(Data, id).Records);
    }

    [Fact]
    public void ValidationFailureAlsoStopsLaterWrites()
    {
        using var journal = new FileJournal(Data);
        var good = Entry() with { SourceName = new string('a', 32_767) };
        journal.Write(good);
        Assert.Throws<InvalidDataException>(() => journal.Write(good with { TargetName = new string('b', 32_768) }));
        Assert.Throws<IOException>(() => journal.Write(Entry()));
        Assert.Equal(good, Assert.Single(FileJournal.Read(Data, journal.Id).Records));
    }

    [Fact]
    public void ReadingBackSuccessfulStepsDoesNotIssueAnUndo()
    {
        using var journal = new FileJournal(Data);
        const string folder = @"C:\from";
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "from");
        disk.AddFile(folder, "a.txt", "example");
        var operations = new FileOperations(disk, journal);
        var request = new OperationRequest(OperationKind.Rename, disk.Choose(folder, "a.txt"), null, "b.txt");
        var result = operations.Execute(operations.Prepare(request, default),
            new Answers(new Dictionary<int, ConflictChoice>()), null, default);
        var original = Assert.Single(result.Items).Undo!;
        var history = FileJournal.Read(Data, journal.Id);
        Assert.Equal(JournalProblem.None, history.Problem);
        Assert.Empty(history.Unfinished);
        var last = history.Records[^1];
        Assert.Equal(JournalStep.Finished, last.Step);
        var rebuilt = new UndoRecord(OperationKind.Rename, last.SourceFolder, last.TargetFolder,
            last.SourceName, last.TargetName, last.Result!);
        var after = disk.Snapshot();
        Assert.Equal(Outcome.Refused, Assert.Single(operations.Undo(rebuilt, default).Items).Outcome);
        Assert.Equal(after, disk.Snapshot());
        Assert.Equal(Outcome.Done, Assert.Single(operations.Undo(original, default).Items).Outcome);
    }

    [Fact]
    public void WritesFromMultipleCallersAreWholeAndUnique()
    {
        using var journal = new FileJournal(Data);
        var sample = Entry();
        Parallel.For(0, 32, i => journal.Write(sample with { Number = i }));
        var history = FileJournal.Read(Data, journal.Id);
        Assert.Equal(JournalProblem.None, history.Problem);
        Assert.Equal(Enumerable.Range(0, 32), history.Records.Select(x => x.Number).Order());
        Assert.Equal(history.Records, history.Unfinished);
    }

    private sealed class FlushProbe(string file) : FileStream(file, FileMode.CreateNew, FileAccess.Write)
    {
        public int Calls { get; private set; }
        public bool Fail { get; set; }

        public override void Flush(bool flushToDisk)
        {
            if (flushToDisk)
            {
                Calls++;
                if (Fail) throw new IOException();
            }
            base.Flush(flushToDisk);
        }
    }

    [Fact]
    public void WaitsForEveryDiskFlushAndStopsTheEngineAfterOneFails()
    {
        using var output = new FlushProbe(Path.Combine(Settings, "probe"));
        using var journal = new FileJournal(Guid.NewGuid(), output);
        var before = output.Calls;
        journal.Write(Entry());
        Assert.Equal(before + 1, output.Calls);
        const string folder = @"C:\from";
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "from");
        disk.AddFile(folder, "a.txt", "data");
        var original = disk.Snapshot();
        var engine = new FileOperations(disk, journal);
        var request = new OperationRequest(OperationKind.Rename, disk.Choose(folder, "a.txt"), null, "b.txt");
        output.Fail = true;
        var result = engine.Execute(engine.Prepare(request, default), new Answers(new Dictionary<int, ConflictChoice>()), null, default);
        var item = Assert.Single(result.Items);
        Assert.Equal((Outcome.Failed, Reason.JournalFailed, true), (item.Outcome, item.Reason, item.NotRecorded));
        Assert.Equal(original, disk.Snapshot());
        output.Fail = false;
        var length = output.Length;
        Assert.Throws<IOException>(() => journal.Write(Entry()));
        Assert.Equal(before + 2, output.Calls);
        Assert.Equal(length, output.Length);
    }

    [Fact]
    public void TwoInterleavedAttemptsWithoutTemporaryFilesAreDistinguished()
    {
        using var file = new FileJournal(Data);
        var first = Entry() with { Attempt = Guid.NewGuid(), TempName = null };
        var second = first with { Attempt = Guid.NewGuid() };
        file.Write(first);
        file.Write(second);
        file.Write(first with { Step = JournalStep.Finished });
        Assert.Equal(second, Assert.Single(FileJournal.Read(Data, file.Id).Unfinished));
        file.Write(second with { Step = JournalStep.Failed });
        Assert.Empty(FileJournal.Read(Data, file.Id).Unfinished);
    }

    [Fact]
    public void AFirstAttemptCannotCloseAnInterleavedRetry()
    {
        using var file = new FileJournal(Data);
        var first = Entry();
        var second = first with { TempName = "later.tmp" };
        file.Write(first);
        file.Write(second);
        file.Write(first with { Step = JournalStep.Failed });
        var read = FileJournal.Read(Data, file.Id);
        Assert.Equal(JournalProblem.None, read.Problem);
        Assert.Equal(second, Assert.Single(read.Unfinished));
        file.Write(second with { Step = JournalStep.Finished });
        Assert.Empty(FileJournal.Read(Data, file.Id).Unfinished);
    }

    [Fact]
    public void AStepWithoutANameMustNotCloseAnAmbiguousAttempt()
    {
        using var journal = new FileJournal(Data);
        var first = Entry();
        var later = first with { TempName = "second.tmp" };
        journal.Write(first);
        journal.Write(later);
        journal.Write(first with { TempName = null, Step = JournalStep.Finished });
        Assert.Equal([first, later], FileJournal.Read(Data, journal.Id).Unfinished);
        journal.Write(later with { Step = JournalStep.Failed });
        var next = first with { TempName = null, Step = JournalStep.Committed };
        journal.Write(next);
        Assert.Equal(next, Assert.Single(FileJournal.Read(Data, journal.Id).Unfinished));
        journal.Write(next with { Step = JournalStep.Finished });
        Assert.Empty(FileJournal.Read(Data, journal.Id).Unfinished);
    }

    [Fact]
    public void TheEngineGivesEachAttemptOneDistinctNonEmptyId()
    {
        using var journal = new FileJournal(Data);
        const string folder = @"C:\sample";
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "sample");
        disk.AddFile(folder, "fir.txt", "green");
        var operations = new FileOperations(disk, journal);
        var request = new OperationRequest(OperationKind.Rename, disk.Choose(folder, "fir.txt"), null, "oak.txt");
        var plan = operations.Prepare(request, default);
        var answer = new Answers(new Dictionary<int, ConflictChoice>());
        var done = Assert.Single(operations.Execute(plan, answer, null, default).Items);
        Assert.Equal(Outcome.Done, done.Outcome);
        var first = FileJournal.Read(Data, journal.Id);
        Assert.Empty(first.Unfinished);
        Assert.True(first.Records.Count >= 2);
        var attempt = Assert.Single(first.Records.Select(item => item.Attempt).Distinct());
        Assert.NotEqual(Guid.Empty, attempt);
        Assert.Equal(Outcome.Done, Assert.Single(operations.Undo(done.Undo!, default).Items).Outcome);
        var both = FileJournal.Read(Data, journal.Id);
        Assert.Empty(both.Unfinished);
        var second = Assert.Single(both.Records.Skip(first.Records.Count).Select(item => item.Attempt).Distinct());
        Assert.NotEqual(Guid.Empty, second);
        Assert.NotEqual(attempt, second);
    }

    [Theory]
    [InlineData(JournalStep.Finished)]
    [InlineData(JournalStep.Failed)]
    [InlineData(JournalStep.Retained)]
    [InlineData(JournalStep.Committed)]
    public void AnUnnamedAttemptDoesNotDisambiguateALaterUnnamedStep(JournalStep step)
    {
        using var journal = new FileJournal(Data);
        var first = Entry() with { TempName = null };
        var later = first with { TempName = "second.tmp" };
        journal.Write(first);
        journal.Write(later);
        journal.Write(later with { TempName = null, Step = step });
        Assert.Equal([first, later], FileJournal.Read(Data, journal.Id).Unfinished);
        using var stream = new FileStream(Assert.Single(Directory.GetFiles(Settings)), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite);
        var pages = FileJournal.ReadPages(stream, journal.Id, maxRecords: 1).ToList();
        Assert.Equal(3, pages.Count);
        Assert.Equal([first, later], pages[^1].Unfinished);
        Assert.False(pages[^1].EarlierUnfinished);
    }

    [Fact]
    public void AnIntermediateStepWithoutANameDoesNotChangeTheAttemptKey()
    {
        using var journal = new FileJournal(Data);
        var first = Entry();
        var middle = first with { Step = JournalStep.Committed, TempName = null };
        journal.Write(first);
        journal.Write(middle);
        Assert.Equal(middle, Assert.Single(FileJournal.Read(Data, journal.Id).Unfinished));
        journal.Write(first with { Step = JournalStep.Finished });
        using var input = new FileStream(Assert.Single(Directory.GetFiles(Settings)), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite);
        var pages = FileJournal.ReadPages(input, journal.Id, maxRecords: 1).ToArray();
        Assert.Equal(middle, Assert.Single(pages[1].Unfinished));
        Assert.Empty(pages[2].Unfinished);
    }

    [Fact]
    public void EarlierAttemptsDiscardedForSpaceDoNotMakeAnUnnamedEndingUnambiguous()
    {
        using var journal = new FileJournal(Data);
        var first = Entry();
        var later = first with { TempName = "second.tmp" };
        journal.Write(first);
        journal.Write(later);
        journal.Write(first with { TempName = null, Step = JournalStep.Finished });
        using var input = new FileStream(Assert.Single(Directory.GetFiles(Settings)), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite);
        var pages = FileJournal.ReadPages(input, journal.Id, maxRecords: 1, maxPending: 1).ToArray();
        Assert.True(pages[^1].EarlierUnfinished);
        Assert.Equal(later, Assert.Single(pages[^1].Unfinished));
    }

    [Theory]
    [InlineData(JournalStep.Committed)]
    [InlineData(JournalStep.SourceKept)]
    public void AVerificationFlagRequiresBothAKeptSourceAndAResult(JournalStep step)
    {
        using var journal = new FileJournal(Data);
        var row = Entry() with { Step = step, ContentsVerified = true };
        if (step == JournalStep.SourceKept) row = row with { Result = null };
        Assert.Throws<InvalidDataException>(() => journal.Write(row));
        Assert.Empty(FileJournal.Read(Data, journal.Id).Records);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AKeptSourceWithoutAVerificationFlagIsPendingAndABadFlagIsDamage(bool legacy)
    {
        var entry = Entry() with { Step = JournalStep.SourceKept, Attempt = Guid.NewGuid() };
        Guid id;
        using (var journal = new FileJournal(Data))
        {
            id = journal.Id;
            journal.Write(entry);
        }

        // Build a single version-one record with either the old layout or an invalid flag.
        var bytes = File.ReadAllBytes(Assert.Single(Directory.GetFiles(Settings)));
        const int header = 20, checksum = 32;
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(header));
        Assert.Equal(bytes.Length, header + length + checksum);
        Assert.Equal(0, bytes[header + length - 1]);
        if (legacy)
        {
            length--;
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(header), length);
        }
        else bytes[header + length - 1] = 2;
        System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(header, length), bytes.AsSpan(header + length, checksum));
        using var stream = new MemoryStream(bytes, 0, header + length + checksum);
        var history = FileJournal.Read(stream, id);
        if (legacy)
        {
            Assert.Equal(JournalProblem.None, history.Problem);
            Assert.Equal(entry, Assert.Single(history.Unfinished));
            Assert.False(Assert.Single(history.Records).ContentsVerified);
        }
        else
        {
            Assert.Equal(JournalProblem.Damaged, history.Problem);
            Assert.Empty(history.Records);
        }
    }

    [Fact]
    public void AValidFrameCannotClaimVerificationWithoutAnObservedResult()
    {
        Guid id;
        using (var journal = new FileJournal(Data))
        {
            id = journal.Id;
            journal.Write(Entry() with { Step = JournalStep.SourceKept, Result = null });
        }

        var bytes = File.ReadAllBytes(Assert.Single(Directory.GetFiles(Settings)));
        const int header = 20, checksum = 32;
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(header));
        Assert.Equal(bytes.Length, header + length + checksum);
        Assert.Equal(0, bytes[header + length - 1]);
        using (var original = new MemoryStream(bytes))
        {
            var previous = FileJournal.Read(original, id);
            Assert.Equal(JournalProblem.None, previous.Problem);
            Assert.Null(Assert.Single(previous.Records).Result);
            Assert.False(Assert.Single(previous.Unfinished).ContentsVerified);
        }
        bytes[header + length - 1] = 1;
        System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(header, length), bytes.AsSpan(header + length, checksum));
        using var stream = new MemoryStream(bytes);
        var history = FileJournal.Read(stream, id);
        Assert.Equal(JournalProblem.Damaged, history.Problem);
        Assert.Empty(history.Records);
    }
}

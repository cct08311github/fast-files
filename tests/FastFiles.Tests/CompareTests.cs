using System.Collections.Concurrent;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests;

/// <summary>Reading a source a second time and comparing it with its copy, before anything is removed or replaced.</summary>
public sealed class CompareTests : IDisposable
{
    // A failed assertion while a pair is disposed would replace the failure of the test itself. So what is still open
    // then is counted, and judged after the test.
    private static readonly ConcurrentDictionary<string, int> Left = new();

    public void Dispose()
    {
        if (Left.TryRemove(TestContext.Current.Test!.UniqueID, out var open)) Assert.Equal(0, open);
    }

    private const string From = @"C:\from", To = @"C:\to", Mark = ":Zone.Identifier:$DATA";

    private sealed class Pair : IDisposable
    {
        public readonly FakeFiles Disk = new();
        public readonly IHeld Source, Copy;
        public readonly ItemStamp Before, Made;
        public FakeFiles.Node From => Disk.Find(CompareTests.From + @"\a")!;
        public FakeFiles.Node To => Disk.Find(CompareTests.To + @"\a")!;

        public Pair(int length, bool server = false) : this(length, server, server) { }

        public Pair(int length, bool sourceThere, bool copyThere)
        {
            Disk.AddFolder(@"C:\", "from");
            Disk.AddFolder(@"C:\", "to");
            var content = new byte[length];
            new Random(length).NextBytes(content);
            foreach (var folder in new[] { CompareTests.From, CompareTests.To })
            {
                var file = Disk.AddFile(folder, "a");
                file.Data = [.. content];
                file.Streams[Mark] = [1, 2, 3];
            }
            if (sourceThere) Disk.MakeServer(CompareTests.From);
            if (copyThere) Disk.MakeServer(CompareTests.To);
            Source = Open(CompareTests.From, Use.Read);
            Copy = Open(CompareTests.To, Use.Finish);
            Disk.Stamp(Source, out var stamp);
            Before = stamp!;
            Disk.Stamp(Copy, out var made);
            Made = made!;
        }

        public IHeld Open(string folder, Use use)
        {
            Disk.HoldFolder(folder, out var held);
            using (held)
            {
                Assert.True(Disk.Open(held!, "a", use, out var item).Ok);
                return item!;
            }
        }

        // Proofs hold streams open, so they are all let go of before the handles are counted.
        private readonly List<IDisposable> _proofs = [];

        public (RemovalProof? Proof, Reason Why) Compare(IFileSystem? files = null, bool streamsKept = true,
            IProgress<OperationProgress>? progress = null, CancellationToken stop = default)
        {
            var result = RemovalProof.Compare(files ?? Disk, Source, Before, Copy, streamsKept, new(100, 2, 7), progress, stop);
            if (result.Proof is not null) _proofs.Add(result.Proof);
            return result;
        }

        public void Dispose()
        {
            foreach (var proof in _proofs) proof.Dispose();
            Source.Dispose();
            Copy.Dispose();
            var open = Disk.OpenHandles;
            if (open != 0) Left.AddOrUpdate(TestContext.Current.Test!.UniqueID, open, (_, before) => before + open);
        }
    }

    private static void Flip(FakeFiles.Node node, int at)
    {
        byte[] data = [.. node.Data];
        data[at] ^= 1;
        node.Data = data;
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(4095, true)]
    [InlineData(4096, true)]
    [InlineData(4097, true)]
    [InlineData((3 << 20) + 5, true)]
    [InlineData((3 << 20) + 5, false)]
    public void EqualFilesOfAnyLengthAreProvenAlsoWhenReadInParts(int length, bool server)
    {
        foreach (var most in new[] { int.MaxValue, 8192 })
        {
            using var pair = new Pair(length, server);
            pair.Disk.ReadsAtMost = most;
            var (proof, why) = pair.Compare();
            Assert.Equal((true, Reason.None), (proof is not null, why));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1 << 20)]
    [InlineData((2 << 20) + 9)]
    public void OneByteThatDiffersGivesNoProof(int at)
    {
        using var pair = new Pair((2 << 20) + 10);
        Flip(pair.To, at);
        Assert.Equal((null, Reason.ContentsDiffer), pair.Compare());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void AShorterOrLongerCopyGivesNoProof(int by)
    {
        using var pair = new Pair(5000);
        pair.To.Data = by < 0 ? pair.To.Data[..^1] : [.. pair.To.Data, 0];
        Assert.Equal((null, Reason.ContentsDiffer), pair.Compare());
    }

    [Fact]
    public void NamedStreamsAreComparedToo()
    {
        using var pair = new Pair(10);
        pair.To.Streams[Mark] = [1, 2, 4];
        Assert.Equal((null, Reason.ContentsDiffer), pair.Compare());
        pair.To.Streams.Remove(Mark);
        Assert.Equal((null, Reason.ContentsDiffer), pair.Compare());
        // Agreeing to a plain copy without streams cannot authorise losing them in a move.
        Assert.Equal((null, Reason.CannotKeepStreams), pair.Compare(streamsKept: false));
        pair.From.Streams.Clear();
        Assert.Equal(Reason.None, pair.Compare(streamsKept: false).Why);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AFileOnAServerIsReadPastTheCacheAndOneHereThroughIt(bool sourceThere, bool copyThere)
    {
        using var pair = new Pair(5000, sourceThere, copyThere);
        var faulty = new Faulty(pair.Disk, new MemoryJournal());
        Assert.Equal(Reason.None, pair.Compare(faulty).Why);
        // The source and then its copy, for the content and for the stream.
        var opened = faulty.Names.Where(n => n.StartsWith("OpenContent", StringComparison.Ordinal));
        string source = sourceThere ? "OpenContent past cache" : "OpenContent", copy = copyThere ? "OpenContent past cache" : "OpenContent";
        Assert.Equal([source, copy, source, copy], opened);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangeThatOnlyTheCacheDoesNotShowIsFoundOnAServer(bool inTheCopy)
    {
        using var pair = new Pair(5000, !inTheCopy, inTheCopy);
        var changed = inTheCopy ? pair.To : pair.From;
        // The cache still holds what was read or written the first time.
        pair.Disk.Cached[changed] = [.. changed.Data];
        Flip(changed, 17);
        Assert.Equal((null, Reason.ContentsDiffer), pair.Compare());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsThatGiveLessThanAskedAreJoinedAtWholeSectors(bool server)
    {
        foreach (var most in new[] { 4096, 4097, 5000, 12_345 })
        {
            using var pair = new Pair((1 << 20) + 4097, server);
            pair.Disk.ReadsAtMost = most;
            Assert.Equal(Reason.None, pair.Compare().Why);
            using var changed = new Pair((1 << 20) + 4097, server);
            changed.Disk.ReadsAtMost = most;
            Flip(changed.To, (1 << 20) + 4096);
            Assert.Equal((null, Reason.ContentsDiffer), changed.Compare());
        }
        // Less than a sector at a time cannot be read on past the cache, and then there is no proof.
        using var short_ = new Pair(5000, server);
        short_.Disk.ReadsAtMost = 100;
        Assert.Equal(server ? Reason.ContentsDiffer : Reason.None, short_.Compare().Why);
    }

    [Fact]
    public void AFileNumberAloneCannotAuthoriseAReplacementOrRemoval()
    {
        foreach (var (from, to) in new[] { (0UL, 1UL), (1UL, 0UL), (0UL, 0UL) })
        {
            using var pair = new Pair(10);
            pair.From.Body.Volume = new FakeFiles.Volume(@"C:\", from);
            pair.To.Body.Volume = new FakeFiles.Volume(@"C:\", to);
            Assert.True(pair.Disk.Stamp(pair.Source, out var source).Ok);
            Assert.True(pair.Disk.Stamp(pair.Copy, out var copy).Ok);
            Assert.NotEqual(source!.Id.File, copy!.Id.File);
            using var weak = ReplaceProof.WithoutComparing(pair.Disk, pair.Source, source, pair.Copy, default);
            Assert.Null(weak);
            var (proof, why) = RemovalProof.Compare(pair.Disk, pair.Source, source, pair.Copy, true, default, null, default);
            using (proof) Assert.Equal((null, Reason.UnknownIdentity), (proof, why));
            Assert.Equal(2, pair.Disk.OpenHandles);
        }
    }

    [Fact]
    public void AFileIsNotComparedWithItself()
    {
        using var pair = new Pair(10);
        var (proof, why) = RemovalProof.Compare(pair.Disk, pair.Source, pair.Before, pair.Source, true, default, null, default);
        Assert.Equal((null, Reason.SameFile), (proof, why));
        foreach (var root in new[] { pair.From.Volume }) root.GivesIds = false;
        pair.Disk.Stamp(pair.Source, out var unknown);
        Assert.Equal(Reason.UnknownIdentity,
            RemovalProof.Compare(pair.Disk, pair.Source, unknown!, pair.Copy, true, default, null, default).Why);
    }

    [Fact]
    public void AProofKeepsWritersOfTheStreamsOutUntilItIsDisposed()
    {
        using var pair = new Pair(10);
        var (source, copy) = (CompareTests.From + @"\a", CompareTests.To + @"\a");
        Assert.True(pair.Disk.MayWrite(source, Mark));
        using (var proof = pair.Compare().Proof!)
        {
            Assert.False(pair.Disk.MayWrite(source));
            Assert.False(pair.Disk.MayWrite(source, Mark));
            Assert.False(pair.Disk.MayWrite(copy, Mark));
        }
        Assert.True(pair.Disk.MayWrite(source, Mark));
        Assert.True(pair.Disk.MayWrite(copy, Mark));
    }

    [Theory]
    [InlineData(":new:$DATA")]
    [InlineData(Mark)]
    public void AStreamThatAppearsOrGrowsWhileItIsComparedGivesNoProof(string stream)
    {
        using var pair = new Pair(3 << 20);
        // Held streams refuse a writer through their own handles; a new one, or a mapping, is seen in the list.
        var (proof, why) = pair.Compare(progress: new Heard(h =>
        {
            // After the last byte was compared.
            if (h.Bytes == 100 + (3 << 20) + 3) pair.From.Streams[stream] = [1, 2, 3, 4];
        }));
        Assert.Null(proof);
        // A stream that grew says so through its held handle, before the list is read; a new one is only listed.
        Assert.Equal(stream == Mark ? Reason.ContentsDiffer : Reason.SourceChanged, why);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProofIsOnlyForTheTwoObjectsThatWereHeld(bool compare)
    {
        using var pair = new Pair(20);
        using var other = new Pair(20);
        using var sourceAgain = pair.Open(From, Use.Read);
        using var copyAgain = pair.Open(To, Use.Look);
        Assert.Equal(pair.Before, other.Before);
        Assert.Equal(pair.Made, other.Made);
        using var proof = compare ? pair.Compare().Proof
            : ReplaceProof.WithoutComparing(pair.Disk, pair.Source, pair.Before, pair.Copy, default);
        Assert.NotNull(proof);
        var alone = FileOperations.Writers.From(default);
        Assert.True(proof.IsFor(pair.Source, pair.Copy));
        Assert.Equal(ConflictChoice.Overwrite, FileOperations.BeforeReplacing(ConflictChoice.Overwrite, alone, proof, pair.Source, pair.Copy));
        if (compare) Assert.True(FileOperations.MayRemoveSourceAfterCopy(alone, Assert.IsType<RemovalProof>(proof), pair.Source, pair.Copy));
        foreach (var (source, copy) in new[]
        {
            (sourceAgain, pair.Copy), (pair.Source, copyAgain), (pair.Copy, pair.Source),
            (other.Source, pair.Copy), (pair.Source, other.Copy), (other.Source, other.Copy),
        })
        {
            Assert.False(proof.IsFor(source, copy));
            Assert.Equal(ConflictChoice.KeepBoth, FileOperations.BeforeReplacing(ConflictChoice.Overwrite, alone, proof, source, copy));
            if (compare) Assert.False(FileOperations.MayRemoveSourceAfterCopy(alone, Assert.IsType<RemovalProof>(proof), source, copy));
        }
    }

    private static ReplaceProof? Prove(Pair pair, bool compare, IFileSystem? files = null) =>
        compare ? pair.Compare(files).Proof
            : ReplaceProof.WithoutComparing(files ?? pair.Disk, pair.Source, pair.Before, pair.Copy, default);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AProofNeedsBothStreamHandlesEvenWhenTheListIsUnchanged(bool compare, bool source)
    {
        using var pair = new Pair(8, server: compare);
        using var proof = Prove(pair, compare);
        Assert.NotNull(proof);
        Assert.True(proof.IsFor(pair.Source, pair.Copy));
        var file = source ? pair.From : pair.To;
        file.Open.Single(h => h.Stream == Mark).Dead = true;
        AssertRefused(pair, proof);
    }

    [Theory]
    [InlineData(false, -1)]
    [InlineData(false, 1)]
    [InlineData(true, -1)]
    [InlineData(true, 1)]
    public void AnyHeldStreamReportingAnotherLengthRetiresTheProof(bool compare, int difference)
    {
        // The byte comparison also holds the main stream of the source.
        for (var at = 1; at <= (compare ? 3 : 2); at++)
        {
            using var pair = new Pair(8);
            var files = new Faulty(pair.Disk, new MemoryJournal());
            using var proof = Prove(pair, compare, files);
            Assert.NotNull(proof);
            Assert.True(proof.IsFor(pair.Source, pair.Copy));
            var count = 0;
            files.Meanwhile = _ =>
            {
                if (files.Names[^1] == "CheckHandle" && ++count == at) files.HandleSizeDifference = difference;
            };
            Assert.False(proof.IsFor(pair.Source, pair.Copy));
            Assert.Equal(at, count);
            files.Meanwhile = null;
            files.HandleSizeDifference = 0;
            AssertRefused(pair, proof);
        }
    }

    // Each guard gets a proof that nothing has asked about since the file changed, so that it has to ask itself.
    [Fact]
    public void EachGuardAsksTheProofWhetherItStillHolds()
    {
        var alone = FileOperations.Writers.From(default);
        using (var pair = new Pair(8))
        {
            using var proof = Prove(pair, false);
            Assert.NotNull(proof);
            Assert.Equal(ConflictChoice.Overwrite,
                FileOperations.BeforeReplacing(ConflictChoice.Overwrite, alone, proof, pair.Source, pair.Copy));
            pair.To.Changed++;
            Assert.Equal(ConflictChoice.KeepBoth,
                FileOperations.BeforeReplacing(ConflictChoice.Overwrite, alone, proof, pair.Source, pair.Copy));
        }
        using (var pair = new Pair(8))
        {
            var (proof, _) = pair.Compare();
            Assert.NotNull(proof);
            Assert.True(FileOperations.MayRemoveSourceAfterCopy(alone, proof, pair.Source, pair.Copy));
            pair.To.Changed++;
            Assert.False(FileOperations.MayRemoveSourceAfterCopy(alone, proof, pair.Source, pair.Copy));
        }
    }

    private static void AssertRefused(Pair pair, ReplaceProof proof)
    {
        var alone = FileOperations.Writers.From(default);
        Assert.False(proof.IsFor(pair.Source, pair.Copy));
        Assert.Equal(ConflictChoice.KeepBoth,
            FileOperations.BeforeReplacing(ConflictChoice.Overwrite, alone, proof, pair.Source, pair.Copy));
        if (proof is RemovalProof removal)
            Assert.False(FileOperations.MayRemoveSourceAfterCopy(alone, removal, pair.Source, pair.Copy));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoringTheEarlierStampDoesNotReviveAProof(bool compare)
    {
        using var pair = new Pair(9);
        using var proof = Prove(pair, compare);
        Assert.NotNull(proof);
        var saved = pair.To.Changed;
        pair.To.Changed++;
        Assert.False(proof.IsFor(pair.Source, pair.Copy));
        pair.To.Changed = saved;
        AssertRefused(pair, proof);
        Assert.False(pair.Disk.MayWrite(To + @"\a", Mark));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATransientFailureWhileCheckingThePairRetiresItsProof(bool compare)
    {
        using var trace = new Pair(5);
        var calls = new Faulty(trace.Disk, new MemoryJournal());
        using var good = Prove(trace, compare, calls);
        Assert.NotNull(good);
        var issued = calls.Calls;
        Assert.True(good.IsFor(trace.Source, trace.Copy));
        for (var step = issued + 1; step <= calls.Calls; step++)
        {
            using var pair = new Pair(5);
            var files = new Faulty(pair.Disk, new MemoryJournal(), step, Fault.Lost);
            using var proof = Prove(pair, compare, files);
            Assert.NotNull(proof);
            Assert.False(proof.IsFor(pair.Source, pair.Copy));
            AssertRefused(pair, proof);
            Assert.False(pair.Disk.MayWrite(To + @"\a", Mark));
            proof.Dispose();
            Assert.Equal(1, pair.Disk.OpenHandles);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProofOwnsTheCopyAndStopsWorkingAsSoonAsItIsReleased(bool compare)
    {
        using var pair = new Pair(5);
        using var proof = Prove(pair, compare);
        Assert.NotNull(proof);
        Assert.True(proof.IsFor(pair.Source, pair.Copy));
        foreach (string name in new[] { From, To })
            foreach (var stream in new[] { "", Mark })
                Assert.False(pair.Disk.MayWrite(name + @"\a", stream));
        proof.Dispose();
        proof.Dispose();
        AssertRefused(pair, proof);
        Assert.True(pair.Disk.MayWrite(To + @"\a"));
        Assert.True(pair.Disk.MayWrite(To + @"\a", Mark));
        Assert.True(pair.Disk.MayWrite(From + @"\a", Mark));
        Assert.False(pair.Disk.MayWrite(From + @"\a"));
        Assert.Equal(1, pair.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProofRequiresBothOriginalHandlesToStayOpenAndExcludeWriters(bool compare)
    {
        foreach (var source in new[] { true, false })
        {
            foreach (var use in new[] { Use.Look, Use.Attributes, Use.ReadShared })
            {
                using var loose = new Pair(5);
                (source ? loose.Source : loose.Copy).Dispose();
                using var other = loose.Open(source ? From : To, use);
                var a = source ? other : loose.Source;
                var b = source ? loose.Copy : other;
                Assert.True(loose.Disk.MayWrite((source ? From : To) + @"\a"));
                if (compare)
                    Assert.Equal((null, Reason.InUse), RemovalProof.Compare(loose.Disk, a, loose.Before, b, true, default, null, default));
                else Assert.Null(ReplaceProof.WithoutComparing(loose.Disk, a, loose.Before, b, default));
                Assert.Equal(2, loose.Disk.OpenHandles);
            }

            using var pair = new Pair(5);
            using var proof = Prove(pair, compare);
            Assert.NotNull(proof);
            (source ? pair.Source : pair.Copy).Dispose();
            AssertRefused(pair, proof);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangeSinceProofOrFailureToCheckAgainKeepsBothFiles(bool compare)
    {
        foreach (var source in new[] { true, false })
            foreach (Action<FakeFiles.Node> change in new Action<FakeFiles.Node>[]
            {
                n => n.Modified++, n => n.Changed++, n => n.Id++, n => n.Data = [.. n.Data, 1],
                n => n.Streams[Mark] = [1], n => n.Streams.Remove(Mark), n => n.Streams[":new:$DATA"] = [],
            })
            {
                using var pair = new Pair(5);
                using var proof = Prove(pair, compare);
                Assert.NotNull(proof);
                change(source ? pair.From : pair.To);
                AssertRefused(pair, proof);
            }

        using var whole = new Pair(5);
        var counting = new Faulty(whole.Disk, new MemoryJournal());
        using var good = Prove(whole, compare, counting);
        Assert.NotNull(good);
        var before = counting.Calls;
        Assert.True(good.IsFor(whole.Source, whole.Copy));
        Assert.Equal(2, counting.Names.Skip(before).Count(n => n == "Stamp"));
        Assert.Equal(2, counting.Names.Skip(before).Count(n => n == "Streams"));
        Assert.Equal(compare ? 3 : 2, counting.Names.Skip(before).Count(n => n == "CheckHandle"));
        for (var at = before + 1; at <= counting.Calls; at++)
        {
            using var pair = new Pair(5);
            using var proof = Prove(pair, compare, new Faulty(pair.Disk, new MemoryJournal(), at, Fault.LostFrom));
            Assert.NotNull(proof);
            AssertRefused(pair, proof);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void StreamsAddedWhileCheckingTheLastHeldStreamAreSeen(bool compare, bool source)
    {
        using var pair = new Pair(8);
        var files = new Faulty(pair.Disk, new MemoryJournal());
        using var proof = Prove(pair, compare, files);
        Assert.NotNull(proof);
        var count = 0;
        files.Meanwhile = _ =>
        {
            if (files.Names[^1] == "CheckHandle" && ++count == (compare ? 3 : 2))
                (source ? pair.From : pair.To).Streams[":late:$DATA"] = [9];
        };
        AssertRefused(pair, proof);
        Assert.Equal(compare ? 3 : 2, count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALastInstantCancellationCannotGiveAProofEvenForEmptyFiles(bool compare)
    {
        using var pair = new Pair(0);
        pair.From.Streams.Clear();
        pair.To.Streams.Clear();
        var counting = new Faulty(pair.Disk, new MemoryJournal());
        using var good = Prove(pair, compare, counting);
        Assert.NotNull(good);
        using var stop = new CancellationTokenSource();
        using var cancelled = new Pair(0);
        cancelled.From.Streams.Clear();
        cancelled.To.Streams.Clear();
        var files = new Faulty(cancelled.Disk, new MemoryJournal())
        {
            Meanwhile = at => { if (at == counting.Calls) stop.Cancel(); },
        };
        if (compare)
            Assert.Equal((null, Reason.Cancelled), cancelled.Compare(files, stop: stop.Token));
        else
            Assert.Null(ReplaceProof.WithoutComparing(files, cancelled.Source, cancelled.Before, cancelled.Copy, stop.Token));
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(2, cancelled.Disk.OpenHandles);
        Assert.Null(ReplaceProof.WithoutComparing(cancelled.Disk, cancelled.Source, cancelled.Before, cancelled.Copy, stop.Token));
        Assert.Equal((null, Reason.Cancelled), cancelled.Compare(stop: stop.Token));
    }

    [Fact]
    public void CancellingAtTheLastByteOfTheLastStreamKeepsBoth()
    {
        using var pair = new Pair(5);
        using var stop = new CancellationTokenSource();
        Assert.Equal((null, Reason.Cancelled), pair.Compare(progress: new Heard(h =>
        {
            if (h.Bytes == 108) stop.Cancel();
        }), stop: stop.Token));
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(2, pair.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4096)]
    [InlineData(5000)]
    [InlineData(1 << 20)]
    [InlineData((1 << 20) + 4096)]
    [InlineData(2 << 20)]
    public void BothReadsMustEndAtExactlyTheSizeReported(int length)
    {
        foreach (var source in new[] { true, false })
        {
            using var pair = new Pair(length);
            var node = source ? pair.From : pair.To;
            // The bytes read have a tail even though both stamps say the same length.
            pair.Disk.Cached[node] = [.. node.Data, 1];
            if (length == 5000) pair.Disk.ReadsAtMost = length;
            Assert.Equal((null, Reason.ContentsDiffer), pair.Compare());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4096)]
    [InlineData(5000)]
    [InlineData(1 << 20)]
    public void TheNamedStreamsAlsoHaveToEndThereWhenReadPastTheCache(int length)
    {
        foreach (var source in new[] { true, false })
        {
            using var pair = new Pair(1, server: true);
            var node = source ? pair.From : pair.To;
            pair.From.Streams[Mark] = pair.To.Streams[Mark] = new byte[length];
            var original = node.Streams[Mark];
            var files = new Faulty(pair.Disk, new MemoryJournal());
            // The extra byte is visible only in the read, not in either list of streams.
            byte[] longer = [.. original, 0];
            var (opens, armed) = (0, false);
            files.Meanwhile = _ =>
            {
                if (files.Names[^1] == "OpenContent past cache" && ++opens == (source ? 3 : 4)) armed = true;
                node.Streams[Mark] = armed && files.Names[^1] != "Streams" ? longer : original;
            };
            if (length is 3 or 5000) pair.Disk.ReadsAtMost = length;
            Assert.Equal((null, Reason.ContentsDiffer), pair.Compare(files));
            Assert.True(armed);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellationAfterTheProofAlsoKeepsBothFiles(bool compare)
    {
        using var pair = new Pair(4);
        using var stop = new CancellationTokenSource();
        using var proof = compare ? pair.Compare(stop: stop.Token).Proof
            : ReplaceProof.WithoutComparing(pair.Disk, pair.Source, pair.Before, pair.Copy, stop.Token);
        Assert.NotNull(proof);
        stop.Cancel();
        AssertRefused(pair, proof);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingEitherHandleDuringTheFinalCheckInvalidatesTheProof(bool compare)
    {
        foreach (var source in new[] { true, false })
        {
            using var pair = new Pair(5);
            var files = new Faulty(pair.Disk, new MemoryJournal());
            using var proof = Prove(pair, compare, files);
            Assert.NotNull(proof);
            var stamps = 0;
            files.Meanwhile = _ =>
            {
                if (files.Names[^1] == "Stamp" && ++stamps == 2) (source ? pair.Source : pair.Copy).Dispose();
            };
            AssertRefused(pair, proof);
            Assert.Equal(2, stamps);
        }
    }

    [Fact]
    public void ARenameThatChangesTheStampRequiresAnotherComparison()
    {
        using var pair = new Pair(5);
        using var proof = pair.Compare().Proof;
        Assert.NotNull(proof);
        Assert.True(pair.Disk.Rename(pair.Copy, null, "finished").Ok);
        AssertRefused(pair, proof);
        Assert.NotNull(pair.From);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NoProofIfTheCopyIsShortOrItsStreamIsOpenForWriting(bool compare)
    {
        using var shortCopy = new Pair(5);
        shortCopy.To.Data = [1];
        Assert.Null(Prove(shortCopy, compare));
        Assert.Equal(2, shortCopy.Disk.OpenHandles);
        using var writing = new Pair(5);
        using var writer = new FakeFiles.Handle(writing.To, FakeFiles.Right.Write, FakeFiles.Right.All) { Stream = Mark };
        Assert.Null(Prove(writing, compare));
        Assert.Equal(3, writing.Disk.OpenHandles);
        Assert.True(writing.Disk.MayWrite(From + @"\a", Mark));
    }

    [Fact]
    public void OnlyTheTwoKindsOfProofCanBeMadeAndOnlyByTheirFactories()
    {
        const System.Reflection.BindingFlags constructors = System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
        Assert.True(typeof(RemovalProof).IsSealed);
        Assert.True(typeof(RemovalProof).IsSubclassOf(typeof(ReplaceProof)));
        foreach (var type in new[] { typeof(ReplaceProof), typeof(RemovalProof) })
            Assert.All(type.GetConstructors(constructors), c => Assert.True(c.IsPrivate));
    }

    [Fact]
    public void NoProofWhenNeitherFileHasANumber()
    {
        using var pair = new Pair(20);
        pair.From.Body.Volume = pair.To.Body.Volume = new FakeFiles.Volume(@"C:\", 0) { GivesIds = false };
        Assert.True(pair.Disk.Stamp(pair.Source, out var source).Ok);
        Assert.True(pair.Disk.Stamp(pair.Copy, out var copy).Ok);
        Assert.Equal(default, source!.Id);
        Assert.Equal(default, copy!.Id);
        Assert.Null(ReplaceProof.WithoutComparing(pair.Disk, pair.Source, source, pair.Copy, default));
        Assert.Equal((null, Reason.UnknownIdentity), RemovalProof.Compare(pair.Disk, pair.Source, source, pair.Copy, true, default, null, default));
    }

    [Theory]
    [InlineData("NTFS", false, true)]
    [InlineData("ntfs", false, true)]
    [InlineData("NTFS", true, false)]
    [InlineData("FAT32", false, false)]
    [InlineData("exFAT", false, false)]
    [InlineData("", false, false)]
    public void OnlyASourceOnLocalNtfsReplacesWithoutComparing(string fileSystem, bool server, bool may)
    {
        using var pair = new Pair(10, server, false);
        pair.From.Volume.FileSystem = fileSystem;
        using var proof = ReplaceProof.WithoutComparing(pair.Disk, pair.Source, pair.Before, pair.Copy, default);
        Assert.Equal(may, proof is not null);
        Assert.Equal(!may, pair.Disk.MayWrite(CompareTests.From + @"\a", Mark));
        if (proof is not null) Assert.True(proof.IsFor(pair.Source, pair.Copy));
    }

    [Fact]
    public void AnyDoubtOnTheWayLeavesNoProofWithoutComparing()
    {
        using (var whole = new Pair(10))
        {
            var counting = new Faulty(whole.Disk, new MemoryJournal());
            using (var proof = ReplaceProof.WithoutComparing(counting, whole.Source, whole.Before, whole.Copy, default))
                Assert.NotNull(proof);
            for (var at = 1; at <= counting.Calls; at++)
            {
                using var pair = new Pair(10);
                Assert.Null(ReplaceProof.WithoutComparing(
                    new Faulty(pair.Disk, new MemoryJournal(), at, Fault.Refused), pair.Source, pair.Before, pair.Copy, default));
            }
        }
        using var changed = new Pair(10);
        changed.From.Modified++;
        Assert.Null(ReplaceProof.WithoutComparing(changed.Disk, changed.Source, changed.Before, changed.Copy, default));
        using var writing = new Pair(10);
        using var writer = new FakeFiles.Handle(writing.From, FakeFiles.Right.Write, FakeFiles.Right.All) { Stream = Mark };
        Assert.Null(ReplaceProof.WithoutComparing(writing.Disk, writing.Source, writing.Before, writing.Copy, default));
        Assert.Equal((null, Reason.InUse), writing.Compare());
    }

    [Fact]
    public void ASourceWhoseStampChangedGivesNoProof()
    {
        using var pair = new Pair(10);
        pair.From.Modified++;
        Assert.Equal((null, Reason.SourceChanged), pair.Compare());
    }

    [Fact]
    public void AnyCallThatFailsGivesNoProof()
    {
        using (var whole = new Pair(5000))
        {
            var counting = new Faulty(whole.Disk, new MemoryJournal());
            Assert.Equal(Reason.None, whole.Compare(counting).Why);
            for (var at = 1; at <= counting.Calls; at++)
                foreach (var fault in new[] { Fault.Refused, Fault.Lost })
                {
                    using var pair = new Pair(5000);
                    var (proof, why) = pair.Compare(new Faulty(pair.Disk, new MemoryJournal(), at, fault));
                    Assert.Null(proof);
                    Assert.Equal(fault == Fault.Lost ? Reason.ConnectionLost : Reason.SystemError, why);
                }
        }
    }

    private sealed class Heard(Action<OperationProgress> then) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => then(value);
    }

    [Fact]
    public void CancellingDuringTheFinalStreamCheckIsReportedBeforeItReturns()
    {
        using var pair = new Pair(5);
        var files = new Faulty(pair.Disk, new MemoryJournal());
        using var stop = new CancellationTokenSource();
        var heard = new List<OperationProgress>();
        var inside = false;
        files.Meanwhile = _ =>
        {
            if (stop.IsCancellationRequested || files.Names[^1] != "Streams" || heard.Count == 0) return;
            stop.Cancel();
            inside = heard[^1].Phase == OperationPhase.Cancelling;
        };
        Assert.Equal((null, Reason.Cancelled), pair.Compare(files, progress: new Heard(heard.Add), stop: stop.Token));
        Assert.True(inside);
        Assert.Single(heard, h => h.Phase == OperationPhase.Cancelling);
        Assert.Equal((OperationPhase.Cancelling, 108L, 7), (heard[^1].Phase, heard[^1].Bytes, heard[^1].Number));
        Assert.Equal(2, pair.Disk.OpenHandles);
    }

    [Fact]
    public async Task EvenAQueuedCancellationIsReportedBeforeTheComparisonReturns()
    {
        using var pair = new Pair(5);
        using var stop = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var heard = new List<OperationProgress>();
        CancellationTokenRegistration blocking = default;
        Task? cancelling = null;
        var files = new Faulty(pair.Disk, new MemoryJournal());
        files.Meanwhile = _ =>
        {
            if (files.Names[^1] != "Streams" || heard.Count == 0 || cancelling is not null) return;
            // Callbacks run most recently registered first. Hold up the reports callback beyond the last read.
            blocking = stop.Token.Register(() => release.Wait(TimeSpan.FromSeconds(5)));
            cancelling = stop.CancelAsync();
        };
        try
        {
            Assert.Equal((null, Reason.Cancelled), pair.Compare(files, progress: new Heard(heard.Add), stop: stop.Token));
            Assert.NotNull(cancelling);
            Assert.Equal(OperationPhase.Cancelling, heard[^1].Phase);
        }
        finally
        {
            release.Set();
            if (cancelling is not null) await cancelling;
            await blocking.DisposeAsync();
        }
        Assert.Single(heard, h => h.Phase == OperationPhase.Cancelling);
    }

    [Fact]
    public void ItSaysThatItIsComparingAndCanBeCancelledOnTheWay()
    {
        using var pair = new Pair(3 << 20);
        var heard = new List<OperationProgress>();
        Assert.Equal(Reason.None, pair.Compare(progress: new Heard(heard.Add)).Why);
        Assert.All(heard, h => Assert.Equal((OperationPhase.Comparing, 2L, 7), (h.Phase, h.Files, h.Number)));
        Assert.Equal(100 + (3 << 20) + 3, heard[^1].Bytes);
        using var stop = new CancellationTokenSource();
        using var next = new Pair(3 << 20);
        Assert.Equal((null, Reason.Cancelled), next.Compare(progress: new Heard(_ => stop.Cancel()), stop: stop.Token));
        // What the window does with the report changes nothing.
        Assert.Equal(Reason.None, next.Compare(progress: new Heard(_ => throw new InvalidOperationException())).Why);
    }

}

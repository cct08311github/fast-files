using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>Reading a source a second time and comparing it with its copy, before anything is removed or replaced.</summary>
public sealed class CompareTests
{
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
            Assert.Equal(0, Disk.OpenHandles);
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
        // A target that keeps no streams has none to compare.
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
            Flip(pair.To, (1 << 20) + 4096);
            Assert.Equal((null, Reason.ContentsDiffer), pair.Compare());
        }
        // Less than a sector at a time cannot be read on past the cache, and then there is no proof.
        using var short_ = new Pair(5000, server);
        short_.Disk.ReadsAtMost = 100;
        Assert.Equal(server ? Reason.ContentsDiffer : Reason.None, short_.Compare().Why);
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
        Assert.Equal(Reason.SourceChanged, why);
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
            : ReplaceProof.WithoutComparing(pair.Disk, pair.Source, pair.Before, pair.Copy);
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

    [Fact]
    public void NoProofWhenNeitherFileHasANumber()
    {
        using var pair = new Pair(20);
        pair.From.Body.Volume = pair.To.Body.Volume = new FakeFiles.Volume(@"C:\", 0) { GivesIds = false };
        Assert.True(pair.Disk.Stamp(pair.Source, out var source).Ok);
        Assert.True(pair.Disk.Stamp(pair.Copy, out var copy).Ok);
        Assert.Equal(default, source!.Id);
        Assert.Equal(default, copy!.Id);
        Assert.Null(ReplaceProof.WithoutComparing(pair.Disk, pair.Source, source, pair.Copy));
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
        using var proof = ReplaceProof.WithoutComparing(pair.Disk, pair.Source, pair.Before, pair.Copy);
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
            using (var proof = ReplaceProof.WithoutComparing(counting, whole.Source, whole.Before, whole.Copy))
                Assert.NotNull(proof);
            for (var at = 1; at <= counting.Calls; at++)
            {
                using var pair = new Pair(10);
                Assert.Null(ReplaceProof.WithoutComparing(
                    new Faulty(pair.Disk, new MemoryJournal(), at, Fault.Refused), pair.Source, pair.Before, pair.Copy));
            }
        }
        using var changed = new Pair(10);
        changed.From.Modified++;
        Assert.Null(ReplaceProof.WithoutComparing(changed.Disk, changed.Source, changed.Before, changed.Copy));
        using var writing = new Pair(10);
        using var writer = new FakeFiles.Handle(writing.From, FakeFiles.Right.Write, FakeFiles.Right.All) { Stream = Mark };
        Assert.Null(ReplaceProof.WithoutComparing(writing.Disk, writing.Source, writing.Before, writing.Copy));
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
    public void ItSaysThatItIsComparingAndCanBeCancelledOnTheWay()
    {
        using var pair = new Pair(3 << 20);
        var heard = new List<OperationProgress>();
        Assert.Equal(Reason.None, pair.Compare(progress: new Heard(heard.Add)).Why);
        Assert.All(heard, h => Assert.Equal((OperationPhase.Comparing, 2L, 7), (h.Phase, h.Files, h.Number)));
        Assert.Equal(100 + (3 << 20) + 3, heard[^1].Bytes);
        using var stop = new CancellationTokenSource();
        Assert.Equal((null, Reason.Cancelled), pair.Compare(progress: new Heard(_ => stop.Cancel()), stop: stop.Token));
        // What the window does with the report changes nothing.
        Assert.Equal(Reason.None, pair.Compare(progress: new Heard(_ => throw new InvalidOperationException())).Why);
    }

}

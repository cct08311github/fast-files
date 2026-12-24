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
        public readonly ItemStamp Before;
        public FakeFiles.Node From => Disk.Find(CompareTests.From + @"\a")!;
        public FakeFiles.Node To => Disk.Find(CompareTests.To + @"\a")!;

        public Pair(int length, bool server = false)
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
            if (server) Disk.MakeServer();
            Source = Open(CompareTests.From, Use.Read);
            Copy = Open(CompareTests.To, Use.Finish);
            Disk.Stamp(Source, out var stamp);
            Before = stamp!;
        }

        private IHeld Open(string folder, Use use)
        {
            Disk.HoldFolder(folder, out var held);
            using (held)
            {
                Assert.True(Disk.Open(held!, "a", use, out var item).Ok);
                return item!;
            }
        }

        public (RemovalProof? Proof, Reason Why) Compare(IFileSystem? files = null, bool streamsKept = true,
            IProgress<OperationProgress>? progress = null, CancellationToken stop = default) =>
            RemovalProof.Compare(files ?? Disk, Source, Before, Copy, streamsKept, new(100, 2, 7), progress, stop);

        public void Dispose()
        {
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

    [Fact]
    public void AServerSourceIsReadPastTheCacheAndOneHereThroughIt()
    {
        foreach (var server in new[] { true, false })
        {
            using var pair = new Pair(5000, server);
            var faulty = new Faulty(pair.Disk, new MemoryJournal());
            Assert.Equal(Reason.None, pair.Compare(faulty).Why);
            // The source and then its copy, for the content and for the stream.
            var opened = faulty.Names.Where(n => n.StartsWith("OpenContent", StringComparison.Ordinal));
            var first = server ? "OpenContent past cache" : "OpenContent";
            Assert.Equal([first, "OpenContent", first, "OpenContent"], opened);
        }
    }

    [Fact]
    public void AChangeThatOnlyTheCacheDoesNotShowIsFoundOnAServer()
    {
        using var pair = new Pair(5000, server: true);
        // The cache still holds what was read the first time, which is what was copied.
        pair.Disk.Cached[pair.From] = [.. pair.From.Data];
        Flip(pair.From, 17);
        Assert.Equal((null, Reason.ContentsDiffer), pair.Compare());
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

    [Fact]
    public void ASourceThatAsksForComparingHasNoProofWithoutIt()
    {
        using var server = new Pair(1, server: true);
        using var local = new Pair(1);
        Assert.Null(ReplaceProof.WithoutComparing(server.Before));
        Assert.Null(RemovalProof.WithoutComparing(server.Before));
        Assert.NotNull(ReplaceProof.WithoutComparing(local.Before));
        Assert.Equal(RemovalProof.LocalSourcesMustBeCompared, RemovalProof.WithoutComparing(local.Before) is null);
    }
}

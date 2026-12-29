using System.Buffers;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class FileComparisonTests
{
    private sealed class Pool : ArrayPool<byte>
    {
        public readonly byte[] Buffer = new byte[257];
        public int Returns { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            Assert.Equal(14, minimumLength);
            Array.Fill(Buffer, (byte)0x71);
            return Buffer;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Assert.Same(Buffer, array);
            Assert.True(clearArray);
            Array.Clear(array);
            Returns++;
        }
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("different")]
    [InlineData("cancel")]
    [InlineData("exception")]
    [InlineData("short")]
    public void Comparisons_bound_both_reads_and_request_a_clean_return_on_every_exit(string mode)
    {
        using var stop = new CancellationTokenSource();
        var pool = new Pool();
        int calls = 0;
        bool Read(long offset, Span<byte> into, out int count)
        {
            Assert.Equal(offset == 0 ? 7 : 1, into.Length);
            count = offset == 0 ? 7 : 0;
            into[..count].Fill(0x51);
            if (++calls == 2)
            {
                switch (mode)
                {
                    case "cancel": stop.Cancel(); break;
                    case "exception": throw new IOException();
                    case "short": count = 0; break;
                    case "different": into[6]++; break;
                }
            }
            return true;
        }

        ComparisonResult Check() => FileComparison.MainStreams(Read, 7, Read, 7, stop.Token, null, pool);
        if (mode == "exception") Assert.Throws<IOException>(() => Check());
        else if (mode == "cancel") Assert.Throws<OperationCanceledException>(() => Check());
        else Assert.Equal(mode switch
        {
            "equal" => new ComparisonResult(ComparisonKind.Equal),
            "different" => new ComparisonResult(ComparisonKind.Different, 6),
            _ => default,
        }, Check());
        Assert.Equal(1, pool.Returns);
        Assert.True(pool.Buffer.AsSpan().IndexOfAnyExcept((byte)0) < 0);
    }

    // Generate just the requested slice, even for a file larger than the preview limit.
    internal sealed class Input(string name, long size, uint number) : FileComparison.IInput
    {
        public FileEntry Entry { get; } = new(name, size, 638_800_000_000_000_000, FileAttributes.Archive)
            { Created = 638_700_000_000_000_000 };
        public ItemStamp? Stamp { get; set; } = new(new FileIdentity(7, number), size, 638_800_000_000_000_000,
            638_800_000_000_000_001, FileAttributes.Archive, 0, 1) { Created = 638_700_000_000_000_000 };
        public PreviewTarget Target => new(Listing.Create([Entry], default, true, folder: @"C:\Grove"), Entry, null);
        public string? Device { get; set; } = @"\Device\HarddiskVolume2";
        public long Length { get; set; } = size;
        public long DifferentAt { get; set; } = -1;
        public int MaxRead { get; set; } = int.MaxValue;
        public long FailAt { get; set; } = -1;
        public bool Overread { get; set; }
        public int LargestRequest { get; private set; }
        public bool Closed { get; private set; }
        public int Checks { get; private set; }
        public int PathChecks { get; private set; }
        public int MissingAt { get; init; }
        public int ChangeAt { get; init; }
        public bool PathMatches() => ++PathChecks != MissingAt;
        public Action<long>? OnRead { get; set; }

        public ItemStamp? Inspect()
        {
            Assert.False(Closed);
            Checks++;
            return Checks == ChangeAt && Stamp is { } s ? s with { Changed = s.Changed + 1 } : Stamp;
        }

        public bool Read(long at, Span<byte> into, out int read)
        {
            Assert.False(Closed);
            LargestRequest = Math.Max(LargestRequest, into.Length);
            OnRead?.Invoke(at);
            read = (int)Math.Clamp(Length - at, 0, Math.Min(MaxRead, into.Length));
            into[..read].Fill(0x53);
            if (DifferentAt >= at && DifferentAt - at < read) into[(int)(DifferentAt - at)]++;
            if (Overread) read = into.Length + 1;
            return at != FailAt;
        }

        public bool FailClose { get; init; }
        public void Dispose()
        {
            Closed = true;
            if (FailClose) throw new IOException();
        }
    }

    private sealed class ProgressSink(Action<long> action) : IProgress<long>
    {
        public void Report(long value) => action(value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unconfirmed_restore_takes_priority_over_cancellation(bool cancelDuringRead)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var left = new Input("a", 3, 1);
        var right = new Input("b", 3, 2);
        if (cancelDuringRead) left.OnRead = _ => stop.Cancel();
        var result = FileComparison.Compare(left.Target, right.Target, stop.Token, null,
            (_, name) => name == "a" ? left : right, value =>
            {
                if (value == 2) return 1;
                Assert.True(left.Closed && right.Closed);
                if (!cancelDuringRead) stop.Cancel();
                return -1;
            });
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(new ComparisonResult(ComparisonKind.Unknown), result);
    }

    private static ComparisonResult Compare(Input left, Input right, Action<long>? report = null, CancellationToken stop = default)
    {
        var opened = 0;
        var result = FileComparison.Compare(left.Target, right.Target, stop, report is null ? null : new ProgressSink(report),
            (folder, name) =>
            {
                var item = opened++ == 0 ? left : right;
                Assert.Equal(@"C:\Grove", folder);
                Assert.Equal(item.Entry.Name, name);
                return item;
            });
        Assert.True(left.Closed && right.Closed);
        return result;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(131072)]
    public void Equal_needs_both_ends_and_both_final_checks_even_after_short_reads(long length)
    {
        var left = new Input("oak", length, 1) { MaxRead = 61 };
        var right = new Input("elm", length, 2) { MaxRead = 103 };
        long lastLeft = -1, lastRight = -1;
        left.OnRead = at => lastLeft = at;
        right.OnRead = at => lastRight = at;
        var result = Compare(left, right);
        Assert.Equal(ComparisonKind.Equal, result.Kind);
        Assert.Null(result.FirstDifference);
        Assert.Equal((length, length), (lastLeft, lastRight));
        Assert.Equal((2, 2), (left.Checks, right.Checks));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65534)]
    [InlineData(65535)]
    [InlineData(65536)]
    [InlineData(65537)]
    [InlineData(200_000_000)]
    [InlineData(2_147_483_648L)]
    public void First_difference_is_zero_based_with_bounded_reads_and_progress(long offset)
    {
        var left = new Input("oak", offset + 1, 1);
        var right = new Input("elm", offset + 1, 2) { DifferentAt = offset };
        var reports = new List<long>();
        var result = Compare(left, right, reports.Add);
        Assert.Equal(ComparisonKind.Different, result.Kind);
        Assert.Equal(offset, result.FirstDifference);
        Assert.InRange(reports.Count, 1, 101);
        Assert.Equal(offset, reports[^1]);
        Assert.Equal(reports.Distinct().Order(), reports);
        Assert.InRange(left.LargestRequest, 1, 65536);
        Assert.InRange(right.LargestRequest, 1, 65536);
    }

    [Theory]
    [InlineData(0, 2, 0)]
    [InlineData(3, 0, 0)]
    [InlineData(131073, 131074, 131073)]
    [InlineData(131074, 131073, 131073)]
    [InlineData(131073, 131074, 5)]
    public void Check_the_whole_common_prefix_until_the_first_difference(long a, long b, long expected)
    {
        var left = new Input("oak", a, 1);
        var right = new Input("elm", b, 2) { DifferentAt = expected };
        var result = Compare(left, right);
        Assert.Equal(ComparisonKind.Different, result.Kind);
        Assert.Equal(expected, result.FirstDifference);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_bad_read_or_an_unconfirmed_end_is_inconclusive(bool second)
    {
        foreach (var bad in new Input[]
        {
            new("bad", 12, 1) { MaxRead = 0 }, new("bad", 12, 1) { Overread = true },
            new("bad", 12, 1) { FailAt = 0 }, new("bad", 12, 1) { FailAt = 12 },
            new("bad", 12, 1) { Length = 13 }, new("bad", 12, 1) { Length = 11 },
            new("bad", 11, 1) { Length = 12 }, new("bad", 13, 1) { Length = 12 },
        })
        {
            var other = new Input("good", 12, 2);
            var result = second ? Compare(other, bad) : Compare(bad, other);
            Assert.Equal(ComparisonKind.Unknown, result.Kind);
            Assert.Null(result.FirstDifference);
        }
    }

    [Fact]
    public void One_identity_is_reported_separately_and_requires_consistent_metadata_and_device()
    {
        var left = new Input("oak", 5, 1);
        var right = new Input("elm", 5, 1);
        var result = Compare(left, right);
        Assert.Equal(ComparisonKind.SameFile, result.Kind);
        Assert.Null(result.FirstDifference);
        Assert.Equal((0, 0), (left.LargestRequest, right.LargestRequest));
        Assert.Equal((2, 2), (left.Checks, right.Checks));
        Assert.Equal(ComparisonKind.Unknown, Compare(new("oak", 5, 1), new("elm", 6, 1)).Kind);
        Assert.Equal(ComparisonKind.Unknown, Compare(new("oak", 5, 1), new("elm", 5, 1)
            { Device = @"\Device\HarddiskVolume3" }).Kind);
        Assert.Equal(ComparisonKind.Unknown, Compare(new("oak", 5, 1) { Device = null },
            new("elm", 5, 1) { Device = null }).Kind);
    }

    [Fact]
    public void A_volume_requires_a_known_device_and_a_nonempty_relative_path()
    {
        foreach (var path in new[] { "", @"C:\elm", @"\Device\", @"\Device\HarddiskVolume1",
            @"\Device\HarddiskVolume1\", @"\Device\Other\elm", @"\Device\HarddiskVolume\elm" })
            Assert.Null(FileComparison.DeviceOf(path));
        Assert.Equal(@"\Device\HarddiskVolume19", FileComparison.DeviceOf(@"\Device\HarddiskVolume19\elm"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Both_paths_and_complete_stamps_must_match_even_for_a_difference(bool second, bool different)
    {
        var original = new Input("oak", 3, second ? 2u : 1u).Stamp!;
        foreach (var changed in new ItemStamp?[]
        {
            null, original with { Id = default }, original with { Id = new FileIdentity(7, 9) },
            original with { Id = original.Id with { OnServer = true } },
            original with { Changed = original.Changed + 1 }, original with { Created = original.Created + 1 },
            original with { Modified = original.Modified + 1 }, original with { Size = 4 },
            original with { ReparseTag = 1 }, original with { Links = 2 },
            original with { Attributes = FileAttributes.Offline },
        })
        {
            var left = new Input("oak", 3, 1);
            var right = new Input("elm", 3, 2) { DifferentAt = different ? 1 : -1 };
            right.OnRead = _ => (second ? right : left).Stamp = changed;
            var result = Compare(left, right);
            Assert.Equal(ComparisonKind.Unknown, result.Kind);
            Assert.Null(result.FirstDifference);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void A_missing_path_is_independent_of_the_stamp(bool second, bool same)
    {
        foreach (var moment in new[] { 1, 2 })
        {
            var left = new Input("oak", 3, 1) { MissingAt = second ? 0 : moment };
            var right = new Input("elm", 3, same ? 1u : 2u) { MissingAt = second ? moment : 0 };
            var result = Compare(left, right);
            Assert.Equal(ComparisonKind.Unknown, result.Kind);
            Assert.Null(result.FirstDifference);
            Assert.Equal(moment, (second ? right : left).PathChecks);
            if (moment == 1) Assert.Equal((0, 0), (left.LargestRequest, right.LargestRequest));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Same_file_still_requires_both_final_stamp_checks(bool second)
    {
        var left = new Input("oak", 3, 1) { ChangeAt = second ? 0 : 2 };
        var right = new Input("elm", 3, 1) { ChangeAt = second ? 2 : 0 };
        var result = Compare(left, right);
        Assert.Equal(ComparisonKind.Unknown, result.Kind);
        Assert.Null(result.FirstDifference);
        Assert.Equal((0, 0), (left.LargestRequest, right.LargestRequest));
        Assert.Equal(2, (second ? right : left).Checks);
    }

    [Fact]
    public void Reject_both_targets_before_opening_anything()
    {
        var good = new Input("oak", 5, 1).Target;
        var file = good.File!.Value;
        var twin = file with { Name = "OAK" };
        foreach (var bad in new PreviewTarget[]
        {
            default, good with { Problem = "busy" }, good with { Listing = good.Listing.AsEarlier() },
            good with { File = file with { Name = "elm" } }, good with { File = file with { Size = 6 } },
            good with { File = default(FileEntry) },
            good with { Listing = Listing.Create([file, file with { Name = "" }], default, true, folder: @"C:\Grove") },
            good with { Listing = Listing.Create([file, twin], default, true, folder: @"C:\Grove") },
            good with { Listing = Listing.Create([file], default, true, folder: @"\\mint\grove") },
        })
        {
            foreach (var (a, b) in new[] { (good, bad), (bad, good) })
            {
                var result = FileComparison.Compare(a, b, default, null, (_, _) => throw new InvalidOperationException());
                Assert.Equal(ComparisonKind.Unknown, result.Kind);
            }
        }
    }

    [Fact]
    public void Comparison_has_no_preview_size_limit_but_rejects_unsafe_entries()
    {
        var file = new Input("oak", long.MaxValue, 1).Entry;
        Assert.Null(FileComparison.Refusal(file));
        Assert.NotNull(PreviewFile.Refusal(file));
        Assert.NotNull(FileComparison.Refusal(default));
        Assert.NotNull(FileComparison.Refusal(file with { Name = "oak:part" }));
        Assert.NotNull(FileComparison.Refusal(file with { Created = 0 }));
        Assert.NotNull(FileComparison.Refusal(file with { Size = -1 }));
        foreach (var value in new[] { 0x10, 0x40, 0x400, 0x1000, 0x40000, 0x400000 })
            Assert.NotNull(FileComparison.Refusal(file with { Attributes = (FileAttributes)value }));
    }

    [Fact]
    public void Second_open_failure_closes_the_first_without_reading()
    {
        var a = new Input("oak", 8, 1);
        var b = new Input("elm", 8, 2);
        var result = FileComparison.Compare(a.Target, b.Target, default, null, (_, name) => name == "oak" ? a : null);
        Assert.Equal(ComparisonKind.Unknown, result.Kind);
        Assert.True(a.Closed);
        Assert.Equal(0, a.LargestRequest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Throwing_on_the_second_open_closes_the_first_without_a_verdict(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var a = new Input("oak", 8, 1);
        var b = new Input("elm", 8, 2);
        var result = FileComparison.Compare(a.Target, b.Target, stop.Token, null, (_, name) =>
        {
            if (name == "oak") return a;
            if (cancel) stop.Cancel();
            throw new UnauthorizedAccessException();
        });
        Assert.Equal(new ComparisonResult(cancel ? ComparisonKind.Cancelled : ComparisonKind.Unknown), result);
        Assert.True(a.Closed);
        Assert.False(b.Closed);
        Assert.Equal(0, a.LargestRequest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Both_inputs_are_released_on_a_read_exception_even_if_cancelled(bool cancel)
    {
        foreach (var error in new Exception[] { new IOException(), new UnauthorizedAccessException(),
            new System.Security.SecurityException(), new EntryPointNotFoundException(), new NotSupportedException() })
        {
            using var stop = new CancellationTokenSource();
            var left = new Input("oak", 8, 1);
            var right = new Input("elm", 8, 2);
            right.OnRead = _ =>
            {
                if (cancel) stop.Cancel();
                throw error;
            };
            var result = Compare(left, right, stop: stop.Token);
            Assert.Equal(new ComparisonResult(cancel ? ComparisonKind.Cancelled : ComparisonKind.Unknown), result);
            Assert.Equal(8, right.LargestRequest);
        }
    }

    [Fact]
    public void Unexpected_faults_are_not_silenced_and_still_release_both_inputs()
    {
        var fault = new InvalidOperationException();
        var a = new Input("oak", 8, 1) { OnRead = _ => throw fault };
        var b = new Input("elm", 8, 2);
        Assert.Same(fault, Assert.Throws<InvalidOperationException>(() => Compare(a, b)));
        Assert.True(a.Closed && b.Closed);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("progress")]
    [InlineData("end")]
    public void Cancellation_discards_even_a_completed_read(string when)
    {
        using var stop = new CancellationTokenSource();
        var left = new Input("oak", 4, 1) { MaxRead = 1 };
        var right = new Input("elm", 4, 2);
        left.OnRead = at => { if (when == "short" && at == 1) stop.Cancel(); };
        right.OnRead = at => { if (when == "end" && at == 4) stop.Cancel(); };
        var result = Compare(left, right, at => { if (when == "progress" && at == 4) stop.Cancel(); }, stop.Token);
        Assert.Equal(ComparisonKind.Cancelled, result.Kind);
        Assert.Null(result.FirstDifference);
    }

    [Fact]
    public void Precancelled_request_never_opens_a_file()
    {
        var target = new Input("oak", 8, 1).Target;
        var result = FileComparison.Compare(target, target, new CancellationToken(true), null,
            (_, _) => throw new InvalidOperationException());
        Assert.Equal(ComparisonKind.Cancelled, result.Kind);
        Assert.Equal(ComparisonKind.Cancelled, FileComparison.Compare(target, target, new CancellationToken(true)).Kind);
        var invalid = target with { File = null, Problem = PreviewFile.Changed };
        Assert.Equal(ComparisonKind.Cancelled, FileComparison.Compare(invalid, target, new CancellationToken(true)).Kind);
        Assert.Equal(ComparisonKind.Cancelled, FileComparison.Compare(target, invalid, new CancellationToken(true)).Kind);
    }
}

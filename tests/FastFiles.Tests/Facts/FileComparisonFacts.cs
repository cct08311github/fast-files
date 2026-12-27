using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed class FileComparisonFacts : WindowsFacts
{
    private sealed class ProgressSink(Action<long> action) : IProgress<long>
    {
        public void Report(long value) => action(value);
    }

    private static PreviewTarget Target(string path)
    {
        var list = FolderReader.Read(Path.GetDirectoryName(path)!, default, null, TestContext.Current.CancellationToken);
        var entry = Assert.Single(list.Entries.ToArray(), e => e.Name == Path.GetFileName(path));
        return new(list, entry, null);
    }

    private void Check(string label, ComparisonResult result, ComparisonKind kind, long? offset = null) =>
        Expect(label, $"{kind} {offset}", $"{result.Kind} {result.FirstDifference}",
            result.Kind == kind && result.FirstDifference == offset);

    [Theory]
    [InlineData(0, -1)]
    [InlineData(1, -1)]
    [InlineData(65536, -1)]
    [InlineData(65537, 65536)]
    [InlineData(200_000_001, 200_000_000)]
    public void F109_OnlyTheMainStreamsCountIncludingTheLastByteOverThePreviewLimit(int size, int difference)
    {
        var a = Path.Combine(Box.Folder("grove"), "青松𠮷.bin");
        var b = Path.Combine(Box.Folder("wood"), "elm.bin");
        static void Make(string path, int size, int difference, string leaf)
        {
            using (var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.SetLength(size);
                if (difference >= 0)
                {
                    file.Position = difference;
                    file.WriteByte(1);
                }
            }
            File.WriteAllText(path + ":leaf", leaf);
        }
        Make(a, size, -1, "rain");
        Make(b, size, difference, "mist");

        var left = Target(a);
        var right = Target(b);
        if (size == 200_000_001)
        {
            Assert.True(size > PreviewFile.Limit);
            Assert.NotNull(PreviewFile.Refusal(left.File!.Value));
            Assert.Null(FileComparison.Refusal(left.File!.Value));
        }
        var result = FileComparison.Compare(left, right, TestContext.Current.CancellationToken);
        if (difference < 0) Check("different named streams only", result, ComparisonKind.Equal);
        else Check("last byte", result, ComparisonKind.Different, difference);
        foreach (var (path, leaf, last) in new[] { (a, "rain", 0), (b, "mist", difference < 0 ? 0 : 1) })
        {
            Expect("named stream", "unchanged", "read back", File.ReadAllText(path + ":leaf") == leaf);
            using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            file.Position = Math.Max(0, size - 1);
            Expect("main stream released", "original length and tail", "exclusive read back",
                file.Length == size && file.ReadByte() == (size == 0 ? -1 : last));
        }
    }

    [Fact]
    public void F110_OneObjectIsDistinctFromEqualBytesAndALaterLinkIsRefused()
    {
        var folder = Box.Folder("grove");
        var a = Box.File(folder, "oak", "leaf");
        var b = Box.File(folder, "elm", "leaf");
        var other = Path.Combine(folder, "twig");
        var when = new DateTime(2021, 4, 3, 2, 1, 0, DateTimeKind.Utc);
        foreach (var path in new[] { a, b })
        {
            File.SetCreationTimeUtc(path, when);
            File.SetLastWriteTimeUtc(path, when);
        }
        Other.HardLink(other, a);
        var first = Target(a);
        var second = Target(b);
        var stop = TestContext.Current.CancellationToken;
        Assert.Equal(first.File!.Value with { Name = "elm" }, second.File!.Value);
        Check("same name", FileComparison.Compare(first, first, stop), ComparisonKind.SameFile);
        Check("two names", FileComparison.Compare(first, Target(other), stop), ComparisonKind.SameFile);
        Check("two objects", FileComparison.Compare(first, second, stop), ComparisonKind.Equal);
        File.Move(b, b + ".old");
        File.CreateSymbolicLink(b, a);
        Check("link after listing", FileComparison.Compare(first, second, stop), ComparisonKind.Unknown);
        ExpectError("first released after second failed", 0, Other.TryOpen(a, Native.FileWriteData, Native.ShareNone));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F111_BothFilesAreHeldUntilTheLastReportAndReleasedEvenOnCancellation(bool cancel)
    {
        var a = Box.File(Box.Folder("grove"), "oak", "leaf");
        var b = Box.File(Box.Folder("wood"), "elm", "leaf");
        var left = Target(a);
        var right = Target(b);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var reports = new List<long>();
        var progress = new ProgressSink(at =>
        {
            reports.Add(at);
            foreach (var path in new[] { a, b })
            {
                ExpectError("other reader", 0, Other.TryOpen(path, Native.FileReadData));
                ExpectError("other writer", 32, Other.TryOpen(path, Native.FileWriteData));
                ExpectError("other rename", 32, Other.TryOpen(path, Native.Delete));
            }
            if (cancel && at == 4) stop.Cancel();
        });

        var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(1);
        Assert.InRange((int)previous, 0, 2);
        try
        {
            var result = FileComparison.Compare(left, right, stop.Token, progress);
            Check("read through both handles", result, cancel ? ComparisonKind.Cancelled : ComparisonKind.Equal);
            Expect("both reports", "start and end", "checked", reports.SequenceEqual([0L, 4L]));
            Expect("thread mode", "restored", "checked", Native.RtlSetThreadPlaceholderCompatibilityMode(1) == 1);
            foreach (var path in new[] { a, b })
            {
                ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));
                foreach (var access in new[] { Native.FileWriteData, Native.Delete })
                {
                    var error = Other.Open(path, access, Other.All, out var existing);
                    using (existing)
                    {
                        ExpectError("existing access", 0, error);
                        Check("existing writer or rename", FileComparison.Compare(left, right,
                            TestContext.Current.CancellationToken), ComparisonKind.Unknown);
                    }
                    Check("available after release", FileComparison.Compare(left, right, TestContext.Current.CancellationToken),
                        ComparisonKind.Equal);
                }
            }
            Expect("thread mode after refusal", "restored", "checked", Native.RtlSetThreadPlaceholderCompatibilityMode(1) == 1);
        }
        finally { Native.RtlSetThreadPlaceholderCompatibilityMode(previous); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F112_MetadataChangesDuringComparisonInvalidateEitherVerdict(bool changeFirst)
    {
        var a = Box.File(Box.Folder("grove"), "oak", "leaf");
        var b = Box.File(Box.Folder("wood"), "elm", changeFirst ? "lean" : "leaf");
        var change = changeFirst ? a : b;
        var when = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var progress = new ProgressSink(at =>
        {
            if (at != 0) File.SetLastWriteTimeUtc(change, when);
        });
        var result = FileComparison.Compare(Target(a), Target(b), TestContext.Current.CancellationToken, progress);
        Expect("timestamp changed", "yes", "read back", File.GetLastWriteTimeUtc(change) == when);
        Check("stale observation", result, ComparisonKind.Unknown);
        foreach (var path in new[] { a, b })
            ExpectError("released", 0, Other.TryOpen(path, Native.FileWriteData, Native.ShareNone));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(65536, false)]
    [InlineData(65536, true)]
    public void F113_OnlyOneSideHasAnExtraByteAtTheBoundary(int common, bool reverse)
    {
        var folder = Box.Folder("grove");
        var a = Path.Combine(folder, "oak.bin");
        var b = Path.Combine(folder, "elm.bin");
        using (var file = File.Open(a, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.SetLength(common);
        using (var file = File.Open(b, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.SetLength(common + 1);
        var left = Target(reverse ? b : a);
        var right = Target(reverse ? a : b);
        var result = FileComparison.Compare(left, right, TestContext.Current.CancellationToken);
        Check("first extra byte", result, ComparisonKind.Different, common);
        Expect("lengths preserved", "both", "checked",
            new FileInfo(a).Length == common && new FileInfo(b).Length == common + 1);
    }
}

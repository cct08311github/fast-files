using System.Buffers.Binary;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    private const int LargeSize = 352 * 1024 * 1024;

    [Fact]
    public void F150_WaitForTheOversizeWarningAndOnlyDecline() =>
        OnTestVolume(nameof(F150_WaitForTheOversizeWarningAndOnlyDecline), RunLarge,
            (sample, _) => CheckLarge(Path.Combine(sample, "large", Leaf)),
            "empty-bin", "large-held", "large-queued", "window", "size-warning", "intact-during-warning",
            "declined", "large-query", "large-unchanged");

    private static void RunLarge(string sample, Guid volume, Action<string> mark) => InApartment(() =>
    {
        Assert.True(Query(sample[..3]) is { Items: 0, Bytes: 0 });
        mark("empty-bin");
        var report = RunOne(sample, volume, "large", mark);
        Assert.True(report.Aborted is true && report.Outcome == RecycleOutcome.Cancelled);
        CheckLarge(Path.Combine(sample, "large", Leaf));
        Assert.True(Query(sample[..3]) is { Items: 0, Bytes: 0 });
        mark("large-unchanged");
    });

    // Write every byte of a real file, not a sparse file or just a directory entry with a large size.
    private static void LargeBlocks(FileStream stream, bool writing)
    {
        const int blockSize = 128 * 1024;
        var expected = SampleBytes(blockSize, false);
        var actual = new byte[blockSize];
        for (var offset = 0; offset < LargeSize; offset += blockSize)
        {
            TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
            BinaryPrimitives.WriteInt32LittleEndian(expected, offset);
            if (writing) stream.Write(expected);
            else
            {
                stream.ReadExactly(actual);
                Assert.True(actual.AsSpan().SequenceEqual(expected));
            }
        }
        Assert.Equal(LargeSize, stream.Length);
    }

    private static void CheckLarge(string path)
    {
        using var main = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        LargeBlocks(main, writing: false);
        Assert.True(File.ReadAllBytes(path + ":twig").AsSpan().SequenceEqual("old twig"u8));
    }
}

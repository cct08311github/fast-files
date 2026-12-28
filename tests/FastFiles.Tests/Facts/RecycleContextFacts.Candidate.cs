using System.Runtime.InteropServices;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class RecycleContextFacts
{
    private const string Leaf = "葉🌱.bin";

    [Fact]
    public void F148_LimitedUserComparesPacketsAndRejectsStaleAnswers() =>
        OnTestVolume(nameof(F148_LimitedUserComparesPacketsAndRejectsStaleAnswers), ProveCandidates,
            (sample, _) => CheckSamples(sample),
            "empty", "streams", "cancelled", "file", "parent");

    // Read access only. Do not attach to this station, enumerate anything or change any permissions.
    private static int StationReadAccess()
    {
        const uint readAttributes = 2;
        var station = OpenWindowStationW(DisplayStation, 0, readAttributes);
        if (station == 0)
        {
            var error = Marshal.GetLastPInvokeError();
            return error != 0 ? error : -1;
        }
        Assert.NotEqual(0, CloseWindowStation(station));
        return 0;
    }

    [LibraryImport("user32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenWindowStationW(string name, int inherit, uint access);

    private static void ProveCandidates(string sample, Guid volume, Action<string> mark)
    {
        var trace = new TrialTrace("candidate", mark);
        trace.Record(TrialField.StationRead, StationReadAccess());
        trace.Check(() =>
        {
            CheckCandidates(sample, volume, mark, trace);
            return true;
        });
    }

    private static void CheckCandidates(string sample, Guid volume, Action<string> mark, TrialTrace trace)
    {
        var stop = TestContext.Current.CancellationToken;
        foreach (var kind in new[] { "empty", "streams", "file", "parent" })
        {
            var folder = Path.Combine(sample, kind);
            trace.Step = TrialStep.Folder;
            Assert.NotEqual(0, CreateDirectoryW(folder, 0));
            var path = Path.Combine(folder, Leaf);
            WriteSample(path, kind == "empty" ? 0 : 513, trace);
            trace.Step = TrialStep.Listing;
            var listing = FolderReader.Read(folder, default, null, stop);
            Assert.True(listing.Complete && listing.Problem is null && listing.Count == 1 && listing[0].Name == Leaf);
            var row = listing[0];
            trace.Step = TrialStep.Inspect;
            var candidate = RecycleInspection.Inspect(listing, [0], out var before, stop);
            if (candidate is null) trace.RejectedCandidate(before?.NoRecycleFiles, before?.Elevated);
            if (before is null) ObserveRejectedFolder(folder, volume, trace, stop);
            Assert.NotNull(candidate);
            Assert.NotNull(before);
            trace.Step = TrialStep.Identity;
            Assert.True(before is { Elevated: false, NoRecycleFiles: false } && before.VolumeId == volume
                && before.FilePath == path && before.FolderPath == folder);
            var packet = Decode(candidate);
            Assert.True(candidate.Matches(packet, listing, [0], before));
            trace.Step = TrialStep.Question;
            var question = RecycleConfirmation.Prepare(listing, [0], before, stop);
            Assert.NotNull(question);
            question.Answer(question.Candidate, listing, [0]);

            trace.Step = TrialStep.Replacement;
            // The row stays exactly the same, while the old object lives on under another name.
            if (kind == "parent")
            {
                var old = Path.Combine(sample, "old-parent");
                Directory.Move(folder, old);
                Assert.NotEqual(0, CreateDirectoryW(folder, 0));
                File.Move(Path.Combine(old, Leaf), path);
            }
            if (kind == "file")
            {
                File.Move(path, Path.Combine(sample, "old-file"));
                WriteSample(path, 513, trace, replacement: true);
                trace.Step = TrialStep.Replacement;
                File.SetCreationTimeUtc(path, new DateTime(row.Created, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(path, new DateTime(row.Modified, DateTimeKind.Utc));
            }

            trace.Step = TrialStep.Compare;
            var now = FolderReader.Read(folder, default, null, stop);
            Assert.True(now.Complete && now.Problem is null && now.Count == 1 && now[0] == row);
            var next = RecycleInspection.Inspect(now, [0], out var after, stop);
            Assert.NotNull(next);
            Assert.NotNull(after);
            Assert.True(after.VolumeId == volume && next.Matches(Decode(next), now, [0], after));
            Assert.True(kind == "file" ? !before.File.Id.MayBeSameAs(after.File.Id) : before.File.Id.IsSameAs(after.File.Id));
            Assert.True(kind == "parent" ? !before.Folder.Id.MayBeSameAs(after.Folder.Id)
                : before.Folder.Id.IsSameAs(after.Folder.Id));
            var unchanged = kind is "empty" or "streams";
            Assert.Equal(unchanged, next.Matches(packet, now, [0], after));
            var inspected = false;
            Assert.Equal(unchanged, question.MatchesOnce(packet, listing, [0], () =>
            {
                inspected = true;
                return after;
            }));
            Assert.True(inspected);
            Assert.False(question.MatchesOnce(packet, listing, [0], () => throw new InvalidOperationException()));
            mark(kind);

            if (kind == "streams")
            {
                trace.Step = TrialStep.Cancel;
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
                Assert.NotNull(RecycleInspection.Inspect(listing, [0], out var original, cancel.Token));
                var pending = RecycleConfirmation.Prepare(listing, [0], original, cancel.Token);
                Assert.NotNull(pending);
                pending.Answer(pending.Candidate, listing, [0]);
                Assert.False(pending.MatchesOnce(packet, listing, [0], () =>
                {
                    var result = RecycleInspection.Inspect(listing, [0], out var fresh, cancel.Token, cancel.Cancel);
                    Assert.True(result is null && fresh is null && cancel.IsCancellationRequested);
                    return fresh;
                }));
                Assert.True(cancel.IsCancellationRequested);
                using var exclusive = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                Assert.Equal(513, exclusive.Length);
                mark("cancelled");
            }
        }
    }

    private static RecycleInput? Decode(RecycleInput candidate) =>
        RecycleInput.Read(new MemoryStream(candidate.Encode()));

    private static FileIdentity WriteSample(string path, int size, TrialTrace trace, bool replacement = false) =>
        CreateSample(path, main => main.Write(SampleBytes(size, replacement)), trace, replacement);

    private static FileIdentity CreateSample(string path, Action<FileStream> fill, TrialTrace trace, bool replacement = false)
    {
        trace.Step = TrialStep.MainStream;
        FileIdentity id;
        using (var main = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            fill(main);
            main.Flush();
            id = Stamp(main.SafeFileHandle).Id;
            Assert.True(id is { IsKnown: true, OnServer: false });
        }
        trace.Step = TrialStep.ExtraStream;
        using var stream = File.Open(path + ":twig", FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(replacement ? "new twig"u8 : "old twig"u8);
        return id;
    }

    private static byte[] SampleBytes(int size, bool replacement)
    {
        var bytes = new byte[size];
        new Random(replacement ? 149 : 148).NextBytes(bytes);
        return bytes;
    }

    // Also read through the original mount in the parent, independently of the child's exit status.
    private static void CheckSamples(string sample)
    {
        CheckSample(Path.Combine(sample, "empty", Leaf), 0);
        CheckSample(Path.Combine(sample, "streams", Leaf), 513);
        CheckSample(Path.Combine(sample, "parent", Leaf), 513);
        CheckSample(Path.Combine(sample, "file", Leaf), 513, replacement: true);
        CheckSample(Path.Combine(sample, "old-file"), 513);
        Assert.True(Directory.Exists(Path.Combine(sample, "old-parent")));
    }

    private static void CheckSample(string path, int size, bool replacement = false)
    {
        Assert.True(File.ReadAllBytes(path).AsSpan().SequenceEqual(SampleBytes(size, replacement)));
        Assert.True(File.ReadAllBytes(path + ":twig").AsSpan().SequenceEqual(replacement ? "new twig"u8 : "old twig"u8));
    }
}

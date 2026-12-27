using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    // Deliberately not in listing order. Check case by enumerating names, never by File.Exists.
    private static RenamePair[] BatchPairs => [new("oak.bin", "OAK.bin"), new("ash.bin", "青松𠮷.bin"), new("fir.bin", "pine.bin")];

    private string BatchFiles()
    {
        var folder = Box.Folder("grove");
        var pairs = BatchPairs;
        for (byte i = 0; i < pairs.Length; i++)
        {
            var path = Path.Combine(folder, pairs[i].SourceName);
            File.WriteAllBytes(path, [0, i, 255]);
            File.WriteAllBytes(path + ":leaf", [128, i]);
        }
        return folder;
    }

    private static ItemStamp BatchStamp(string path)
    {
        Assert.Equal(0, Other.Open(path, Native.FileReadAttributes, Other.All, out var handle));
        using (handle) return Stamp(handle);
    }

    private static OperationPlan BatchPlan(FileOperations ops, string folder, RenamePair[]? names = null,
        Reason expected = Reason.None)
    {
        var pairs = BatchPairs;
        var selected = Choose(folder, pairs.Select(p => p.SourceName).ToArray());
        var plan = ops.PrepareBatchRename(selected, names ?? pairs, TestContext.Current.CancellationToken);
        Assert.Equal(pairs.Length, plan.Items.Count);
        Assert.All(plan.Items, item => Assert.Equal(expected, item.Refused));
        if (expected == Reason.None)
            Assert.All(plan.Items, (item, i) =>
            {
                Assert.Equal((pairs[i].SourceName, pairs[i].TargetName), (item.RelativePath, item.RenameTo));
                Assert.Equal(BatchStamp(Path.Combine(folder, pairs[i].SourceName)), item.Source);
            });
        return plan;
    }

    private static OperationResult BatchResult(OperationPlan plan, OperationResult result)
    {
        Assert.NotEmpty(plan.Items);
        Assert.Equal(plan.Items.Count, result.Items.Count);
        Assert.Equal(plan.Items.Select(i => i.Number), result.Items.Select(i => i.Number));
        return result;
    }

    private static Answers BatchAnswer(OperationPlan plan) => Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());

    private void CheckBatch(string folder, OperationPlan plan, int done, string? extra = null, string? lastMovedTo = null)
    {
        var names = BatchPairs.Select((p, i) => i < done ? p.TargetName : p.SourceName).ToArray();
        if (lastMovedTo is not null) names[^1] = lastMovedTo;
        ExpectNames($"after {done} changes", folder, extra is null ? names : [.. names, extra]);
        for (byte i = 0; i < names.Length; i++)
        {
            var path = Path.Combine(folder, names[i]);
            ExpectError($"row {i} released", 0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));
            Assert.True(BatchStamp(path).Id.IsSameAs(plan.Items[i].Source.Id));
            Assert.Equal(new byte[] { 0, i, 255 }, File.ReadAllBytes(path));
            Assert.Equal(new byte[] { 128, i }, File.ReadAllBytes(path + ":leaf"));
        }
        ExpectError("parent released", 0, Other.TryOpen(folder, Native.Delete, Native.ShareNone));
    }

    private sealed class BatchJournal(FileJournal file, Action onSecond) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            file.Write(record);
            if (record is { Number: 1, Step: JournalStep.Intended }) onSecond();
        }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("undo collision")]
    [InlineData("cancel")]
    [InlineData("collision")]
    public void F114_OnlyCompletedRowsCanBeUndoneInReverseOrder(string when)
    {
        var folder = BatchFiles();
        FileJournalTests.CreateSettings(Box.Root);
        using var file = new FileJournal(Box.Root);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pairs = BatchPairs;
        var probes = new List<int>();
        var ops = FileOperations.ForWindows(new BatchJournal(file, () =>
        {
            // The first file already has its new spelling. All three handles must still exclude writers and renamers.
            foreach (var name in new[] { pairs[0].TargetName, pairs[1].SourceName, pairs[2].SourceName })
            {
                var path = Path.Combine(folder, name);
                probes.Add(Other.TryOpen(path, Native.FileWriteData));
                probes.Add(Other.TryOpen(path, Native.Delete));
            }
            if (when == "cancel") stop.Cancel();
            if (when == "collision") Box.File(folder, pairs[1].TargetName, "other");
        }));
        var offered = ExplorerDropTests.Files(pairs.Select(p => Path.Combine(folder, p.SourceName)).ToArray());
        var copy = ops.PrepareDrop(offered, Box.Folder("basket"), stop.Token);
        Assert.NotNull(copy);
        Assert.NotNull(copy.Request.Items);
        var stolen = ops.PrepareBatchRename(copy.Request.Items, pairs, stop.Token);
        Assert.Equal(pairs.Length, stolen.Items.Count);
        Assert.All(BatchResult(stolen, ops.Execute(stolen, BatchAnswer(stolen), null, stop.Token)).Items,
            i => Assert.Equal((Outcome.Refused, Reason.NotSupported), (i.Outcome, i.Reason)));
        var plan = BatchPlan(ops, folder);
        CheckBatch(folder, plan, 0);
        Assert.All(BatchResult(plan, ops.Execute(plan, Nothing, null, default)).Items, item => Assert.Equal(Reason.NotConfirmed, item.Reason));
        Assert.Empty(FileJournal.Read(Box.Root, file.Id).Records);
        var history = new UndoHistory();
        Assert.True(history.Begin(plan));
        var answer = BatchAnswer(plan);
        var result = BatchResult(plan, ops.Execute(plan, answer, null, stop.Token));
        Expect("write and rename probes at second intent", "six sharing violations", string.Join(",", probes),
            probes.Count == 6 && probes.All(e => e == 32));
        Assert.False(result.WorkerRestoreFailed);
        Assert.True(history.Finish(plan, result));
        var done = when is "complete" or "undo collision" ? 3 : 1;
        var extra = when == "collision" ? pairs[1].TargetName : null;
        CheckBatch(folder, plan, done, extra);
        Assert.Equal(done, history.CompletedCount);
        Assert.All(result.Items, (item, i) =>
        {
            Assert.False(item.NotRecorded);
            if (i < done)
            {
                Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
                Assert.Equal(pairs[i].TargetName, item.AlternateName);
                Assert.NotNull(item.Undo);
            }
            else
            {
                var cancelled = when == "cancel";
                Assert.Equal(cancelled ? Outcome.Cancelled : i == 1 ? Outcome.Refused : Outcome.Skipped, item.Outcome);
                Assert.Equal(cancelled ? Reason.Cancelled : Reason.NameTaken, item.Reason);
                Assert.Null(item.Undo);
            }
        });
        Assert.All(BatchResult(plan, ops.Execute(plan, answer, null, default)).Items, i => Assert.Equal(Reason.NotConfirmed, i.Reason));

        var page = FileJournal.Read(Box.Root, file.Id);
        Assert.Equal(JournalProblem.None, page.Problem);
        Assert.Empty(page.Unfinished);
        Assert.False(page.EarlierUnfinished);
        var rows = done == 3 ? 3 : 2;
        Assert.Equal(rows, page.Records.Select(r => r.Attempt).Distinct().Count());
        Assert.Equal(done * 3 + (done == 3 ? 0 : 2), page.Records.Count);
        for (var i = 0; i < rows; i++)
        {
            var records = page.Records.Where(r => r.Number == i).ToArray();
            JournalStep[] steps = i < done ? [JournalStep.Intended, JournalStep.Committed, JournalStep.Finished]
                : [JournalStep.Intended, JournalStep.Failed];
            Assert.Equal(steps, records.Select(r => r.Step).ToArray());
            Assert.NotEqual(Guid.Empty, records[0].Attempt);
            Assert.All(records, r =>
            {
                Assert.Equal((plan.Id, records[0].Attempt), (r.Operation, r.Attempt));
                Assert.Equal((pairs[i].SourceName, pairs[i].TargetName), (r.SourceName, r.TargetName));
                Assert.Equal(plan.Items[i].Source, r.Source);
                Assert.False(r.DidReplace);
                Assert.Null(r.TempName);
            });
            Assert.Equal(result.Items[i].Undo?.Result, records[^1].Result);
        }

        string? saved = null;
        var restored = new List<Guid>();
        for (var i = done - 1; i >= 0; i--)
        {
            var row = history.Next;
            Assert.NotNull(row);
            Assert.Equal(i, row.Number);
            var attempt = history.Take(row);
            Assert.NotNull(attempt);
            if (when == "undo collision" && i == 1)
            {
                var original = pairs[i].SourceName;
                var other = Box.File(folder, original, "another file");
                var refused = ops.Undo(attempt.Record, TestContext.Current.CancellationToken);
                ExpectItem("preserve occupied original", Outcome.Refused, Reason.NameTaken, refused);
                Assert.True(history.Finish(attempt, refused));
                Assert.Same(row, history.Next);
                CheckBatch(folder, plan, i + 1, original);
                Assert.Equal("another file", File.ReadAllText(other));
                saved = Path.Combine(Box.Folder("garden"), original);
                File.Move(other, saved);
                attempt = history.Take(row);
                Assert.NotNull(attempt);
            }
            var back = ops.Undo(attempt.Record, TestContext.Current.CancellationToken);
            ExpectItem("reverse rename", Outcome.Done, Reason.None, back);
            restored.Add(back.Id);
            Assert.True(history.Finish(attempt, back));
            CheckBatch(folder, plan, i, extra);
        }
        Assert.Null(history.Next);
        // An occupied original name is refused before intent. Only actual restorations add records.
        var after = FileJournal.Read(Box.Root, file.Id);
        Assert.Equal(JournalProblem.None, after.Problem);
        Assert.Empty(after.Unfinished);
        Assert.False(after.EarlierUnfinished);
        Assert.Equal(page.Records.Count + 3 * done, after.Records.Count);
        Assert.Equal(page.Records, after.Records.Take(page.Records.Count));
        Assert.Equal(done, restored.Distinct().Count());
        for (var n = 0; n < done; n++)
        {
            var i = done - n - 1;
            var undo = after.Records.Skip(page.Records.Count + 3 * n).Take(3).ToArray();
            Assert.Equal([JournalStep.Intended, JournalStep.Committed, JournalStep.Finished], undo.Select(r => r.Step).ToArray());
            Assert.NotEqual(Guid.Empty, undo[0].Attempt);
            Assert.All(undo, r =>
            {
                Assert.Equal((restored[n], undo[0].Attempt, 0), (r.Operation, r.Attempt, r.Number));
                Assert.Equal((pairs[i].TargetName, pairs[i].SourceName), (r.SourceName, r.TargetName));
                Assert.True(r.Source.Id.IsSameAs(plan.Items[i].Source.Id));
            });
        }
        if (saved is not null) Assert.Equal("another file", File.ReadAllText(saved));
        if (extra is not null) Assert.Equal("other", File.ReadAllText(Path.Combine(folder, extra)));
    }

    private void RejectBatch(OperationPlan plan, Reason expected)
    {
        var result = BatchResult(plan, Operations.Execute(plan, BatchAnswer(plan), null, TestContext.Current.CancellationToken));
        ExpectItem("whole batch refused before intent", Outcome.Refused, expected, result);
        Assert.Equal(plan.Items.Count, result.Items.Count);
        Assert.All(result.Items, item =>
        {
            Assert.Equal((Outcome.Refused, expected), (item.Outcome, item.Reason));
            Assert.Null(item.Undo);
        });
        Assert.Empty(_journal.Records);
    }

    private void CompleteBatch(string folder, OperationPlan plan, string? extra = null)
    {
        var result = BatchResult(plan, Operations.Execute(plan, BatchAnswer(plan), null, TestContext.Current.CancellationToken));
        Assert.False(result.WorkerRestoreFailed);
        Assert.All(result.Items, item => Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason)));
        CheckBatch(folder, plan, 3, extra);
    }

    [Theory]
    [InlineData("fir.bin", Reason.InvalidName)]
    [InlineData("fir.bin:x", Reason.InvalidName)]
    [InlineData("..", Reason.InvalidName)]
    [InlineData("CON", Reason.InvalidName)]
    [InlineData("CON.txt", Reason.InvalidName)]
    [InlineData("grove/fir.bin", Reason.InvalidName)]
    [InlineData("", Reason.InvalidName)]
    [InlineData(" ", Reason.InvalidName)]
    [InlineData("fir.", Reason.InvalidName)]
    [InlineData("fir ", Reason.InvalidName)]
    [InlineData(@"grove\fir.bin", Reason.InvalidName)]
    [InlineData("ASH.bin", Reason.NameTaken)]
    [InlineData("青松𠮷.BIN", Reason.NameTaken)]
    [InlineData("OTHER.bin", Reason.NameTaken)]
    public void F115_UnchangedCrossedRepeatedAndOccupiedNamesRefuseEvenTheFirstRow(string target, Reason why)
    {
        var folder = BatchFiles();
        var outsider = Box.File(folder, "other.bin", "other");
        var allowed = BatchPlan(Operations, folder);
        var pairs = BatchPairs;
        pairs[^1] = new("fir.bin", target);
        RejectBatch(BatchPlan(Operations, folder, pairs, why), why);
        CheckBatch(folder, allowed, 0, "other.bin");
        CompleteBatch(folder, allowed, "other.bin");
        Assert.Equal("other", File.ReadAllText(outsider));
    }

    [Theory]
    [InlineData("writer", Reason.InUse)]
    [InlineData("replacement", Reason.SourceChanged)]
    [InlineData("missing", Reason.SourceChanged)]
    [InlineData("folder", Reason.SystemError)]
    [InlineData("junction", Reason.SystemError)]
    [InlineData("collision", Reason.NameTaken)]
    [InlineData("hard link", Reason.NotSupported)]
    [InlineData("other link", Reason.NotSupported)]
    public void F116_TheLastSourceAndTargetMustStillBeSafeBeforeAnyIntent(string change, Reason why)
    {
        var folder = BatchFiles();
        var plan = BatchPlan(Operations, folder);
        var last = Path.Combine(folder, "fir.bin");
        var original = plan.Items[^1].Source;
        string? extra = null, moved = null;
        switch (change)
        {
            case "missing":
            case "folder":
            case "junction":
                moved = "kept.bin";
                File.Move(last, Path.Combine(folder, moved));
                if (change != "missing")
                {
                    extra = "fir.bin";
                    if (change == "folder") Directory.CreateDirectory(last);
                    else
                    {
                        var otherFolder = Box.Folder("other");
                        Box.File(otherFolder, "seed.bin", "outside");
                        Other.Junction(last, otherFolder);
                    }
                }
                break;
            case "replacement":
                moved = "kept.bin";
                File.Move(last, Path.Combine(folder, moved));
                extra = "fir.bin";
                File.WriteAllBytes(last, [0, 9, 255]);
                File.SetCreationTimeUtc(last, new DateTime(original.Created, DateTimeKind.Utc));
                File.SetLastWriteTimeUtc(last, new DateTime(original.Modified, DateTimeKind.Utc));
                var other = BatchStamp(last);
                Assert.True(other.Id.IsKnown && !other.Id.IsSameAs(original.Id));
                Assert.Equal((original.Size, original.Created, original.Modified), (other.Size, other.Created, other.Modified));
                break;
            case "collision":
                extra = "PINE.bin";
                Box.File(folder, extra, "other");
                break;
            case "hard link":
            case "other link":
                extra = change == "hard link" ? "pine.bin" : "alias.bin";
                Other.HardLink(Path.Combine(folder, extra), last);
                Assert.Equal(2u, BatchStamp(last).Links);
                Assert.True(BatchStamp(Path.Combine(folder, extra)).Id.IsSameAs(original.Id));
                RejectBatch(BatchPlan(Operations, folder, expected: why), why);
                break;
        }
        using (var writer = change == "writer" ? File.Open(last, FileMode.Open, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete) : null)
            RejectBatch(plan, why);
        CheckBatch(folder, plan, 0, extra, moved);
        if (change == "missing") Assert.False(Path.Exists(last));
        if (change == "folder") Assert.Empty(Directory.GetFileSystemEntries(last));
        if (change == "junction")
        {
            Assert.True(File.GetAttributes(last).HasFlag(FileAttributes.ReparsePoint));
            Assert.Equal("outside", File.ReadAllText(Path.Combine(Box.Root, "other", "seed.bin")));
        }
        if (change == "writer") CompleteBatch(folder, BatchPlan(Operations, folder));
        if (change == "replacement") Assert.Equal(new byte[] { 0, 9, 255 }, File.ReadAllBytes(last));
        if (change == "collision") Assert.Equal("other", File.ReadAllText(Path.Combine(folder, "PINE.bin")));
        if (change is "hard link" or "other link") Assert.Equal(2u, BatchStamp(last).Links);
    }

    [Fact]
    public void F118_Exactly1024RenamesKeepTheirContentsAndReleaseEveryObject()
    {
        const int count = 1024;
        var folder = Box.Folder("crown");
        var pairs = Enumerable.Range(0, count).Select(i => new RenamePair($"leaf-{i:D4}.bin", $"elm-{i:D4}.bin")).ToArray();
        foreach (var pair in pairs) Box.File(folder, pair.SourceName, pair.SourceName);
        var cancel = TestContext.Current.CancellationToken;
        var plan = Operations.PrepareBatchRename(Choose(folder, pairs.Select(p => p.SourceName).ToArray()), pairs, cancel);
        Assert.Equal(count, plan.Items.Count);
        Assert.All(plan.Items, i => Assert.Equal(Reason.None, i.Refused));
        var result = BatchResult(plan, Operations.Execute(plan, BatchAnswer(plan), null, cancel));
        ExpectItem("first of 1024", Outcome.Done, Reason.None, result);
        Assert.False(result.WorkerRestoreFailed);
        Assert.Equal(count * 3, _journal.Records.Count);
        Assert.Equal(count, Directory.GetFiles(folder).Length);
        Assert.All(result.Items, (item, i) =>
        {
            Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
            Assert.NotNull(item.Undo);
            var path = Path.Combine(folder, pairs[i].TargetName);
            Assert.Equal(pairs[i].SourceName, File.ReadAllText(path));
            Assert.Equal(0, Other.TryOpen(path, Native.FileWriteData | Native.Delete, Native.ShareNone));
        });
        ExpectError("parent released after 1024 changes", 0, Other.TryOpen(folder, Native.Delete, Native.ShareNone));
    }

    [Theory]
    [InlineData("available")]
    [InlineData("before planning")]
    [InlineData("after planning")]
    public void F117_AllDirectoryPagesCountEvenWhenOnlyTwoFilesAreSelected(string collision)
    {
        var folder = Box.Folder("grove");
        // These unselected entries alone occupy more than a 64 KiB FileFullDirectoryInfo page.
        var suffix = new string('a', 128);
        for (var i = 0; i < 256; i++) Box.File(folder, $"f{i:D3}-{suffix}", "");
        var first = Box.File(folder, "aaa.bin", "one");
        var last = Box.File(folder, "yyy.bin", "two");
        var target = Path.Combine(folder, "zzz.bin");
        if (collision == "before planning") Box.File(folder, "zzz.bin", "other");
        var selected = Choose(folder, "aaa.bin", "yyy.bin");
        var plan = Operations.PrepareBatchRename(selected, [new("aaa.bin", "bbb.bin"), new("yyy.bin", "zzz.bin")],
            TestContext.Current.CancellationToken);
        Assert.Equal(2, plan.Items.Count);
        var expected = collision == "before planning" ? Reason.NameTaken : Reason.None;
        Assert.All(plan.Items, item => Assert.Equal(expected, item.Refused));
        if (collision == "after planning") Box.File(folder, "zzz.bin", "other");
        if (collision != "available")
        {
            RejectBatch(plan, Reason.NameTaken);
            Assert.False(File.Exists(Path.Combine(folder, "bbb.bin")));
            Assert.Equal("one", File.ReadAllText(first));
            Assert.Equal("two", File.ReadAllText(last));
            Assert.Equal("other", File.ReadAllText(target));
        }
        else
        {
            var result = BatchResult(plan, Operations.Execute(plan, BatchAnswer(plan), null, TestContext.Current.CancellationToken));
            ExpectItem("sources across pages", Outcome.Done, Reason.None, result);
            Assert.All(result.Items, item => Assert.Equal(Outcome.Done, item.Outcome));
            Assert.False(File.Exists(first) || File.Exists(last));
            Assert.Equal("one", File.ReadAllText(Path.Combine(folder, "bbb.bin")));
            Assert.Equal("two", File.ReadAllText(target));
        }
    }
}

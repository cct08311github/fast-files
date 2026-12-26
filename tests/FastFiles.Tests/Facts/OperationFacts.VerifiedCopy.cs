using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void F70_CompareTheCommittedCopyAcrossLocalVolumesAndKeepTheSource(bool fromDisk, bool cancel)
    {
        var disk = Keep(new TestDisk(Box, "ntfs", 64));
        var mounted = Directory.CreateDirectory(Path.Combine(disk.Root, "files")).FullName;
        var host = Box.Folder("host");
        var (from, to) = fromDisk ? (mounted, host) : (host, mounted);
        var sourceFolder = LocalNtfs(from);
        var targetFolder = LocalNtfs(to);
        Assert.NotEqual(sourceFolder.Volume, targetFolder.Volume);

        const string name = "cedar.bin", stream = ":extra:$DATA";
        var path = Path.Combine(from, name);
        var final = Path.Combine(to, name);
        var data = new byte[(1 << 20) + 17];
        var extra = new byte[5001];
        var random = new Random(70);
        random.NextBytes(data);
        random.NextBytes(extra);
        var total = data.LongLength + extra.LongLength;
        File.WriteAllBytes(path, data);
        File.WriteAllBytes(path + ":extra", extra);
        var created = new DateTime(2024, 3, 4, 5, 6, 7, DateTimeKind.Utc).AddTicks(19);
        var modified = created.AddDays(5).AddTicks(23);
        File.SetCreationTimeUtc(path, created);
        File.SetLastWriteTimeUtc(path, modified);
        var before = Check("original", from, sourceFolder);
        ExpectNames("empty destination", to);

        var plan = Operations.PrepareCrossVolume(Moving(from, to, name), default);
        var planned = Assert.Single(plan.Items);
        Assert.Equal(OperationKind.Move, plan.Request.Kind);
        Assert.Equal(2 * total, plan.Bytes);
        Assert.Equal(Reason.None, planned.Refused);
        Assert.Null(planned.Conflict);
        Assert.True(before.Id.IsSameAs(planned.Source.Id));
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());

        // The engine isolates exceptions from observers. Save observations and assert after it returns.
        var reports = new List<(OperationProgress Progress, int Logged)>();
        ItemStamp? atStart = null;
        using var stop = new CancellationTokenSource();
        int? writer = null;
        var started = false;
        var progress = new Heard(p =>
        {
            reports.Add((p, _journal.Records.Count));
            if (p.Phase != OperationPhase.Comparing) return;
            if (!started)
            {
                started = true;
                if (Files.LookAt(final, out var found).Ok) atStart = found;
                using var competing = OpenStreamWriter(path, Native.FileWriteData, Other.All, 0, 3, Native.OpenReparsePoint, 0);
                writer = competing.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            }
            if (cancel && p.Bytes > total && p.Bytes < 2 * total) stop.Cancel();
        });
        var result = Operations.Execute(plan, answers, progress, stop.Token);
        ExpectError("a competing writer on the source during comparison", 32, writer ?? -1);
        Assert.Equal(cancel, stop.IsCancellationRequested);
        Assert.Equal(plan.Id, result.Id);
        Assert.Single(result.Items);
        var item = ExpectItem("verified copy with source retained", Outcome.CopiedSourceKept,
            cancel ? Reason.ComparisonCancelled : Reason.SourceRemovalUnavailable, result);
        Assert.Equal(planned.Number, item.Number);
        Assert.False(item.NotRecorded);
        Assert.Null(item.Undo);
        Assert.Null(item.TempLeft);
        ExpectNames("source retained under its original name", from, name);
        ExpectNames("only the final copy", to, name);
        Assert.Equal(before, Check("retained source", from, sourceFolder));
        var copy = Check("final copy", to, targetFolder);
        Assert.False(before.Id.MayBeSameAs(copy.Id));
        Assert.NotNull(atStart);
        Assert.True(copy.Id.IsSameAs(atStart.Id) && !atStart.Id.OnServer);

        var records = _journal.Records;
        var committed = Assert.Single(records, r => r.Step == JournalStep.Committed);
        var kept = Assert.Single(records, r => r.Step == JournalStep.SourceKept);
        Assert.DoesNotContain(records, r => r.Step is JournalStep.SourceRemoved or JournalStep.Failed);
        Assert.NotEqual(Guid.Empty, committed.Attempt);
        Assert.Equal(committed.Attempt, kept.Attempt);
        Assert.Equal(!cancel, kept.ContentsVerified);
        foreach (var record in new[] { committed, kept })
        {
            Assert.Equal(result.Id, record.Operation);
            Assert.Equal(item.Number, record.Number);
            Assert.False(record.SameVolume || record.DidReplace);
            Assert.Equal(name, record.SourceName);
            Assert.Equal(name, record.TargetName);
            Assert.True(sourceFolder.IsSameAs(record.SourceFolder.Id));
            Assert.True(targetFolder.IsSameAs(record.TargetFolder.Id));
            Assert.True(before.Id.IsSameAs(record.Source.Id));
            Assert.NotNull(record.Result);
            Assert.True(copy.Id.IsSameAs(record.Result.Id));
        }

        var comparing = reports.Where(r => r.Progress.Phase == OperationPhase.Comparing).ToArray();
        Assert.NotEmpty(comparing);
        var bytes = reports.Select(r => r.Progress.Bytes).ToArray();
        Assert.Equal(bytes.Order(), bytes);
        Assert.All(reports, r => Assert.InRange(r.Progress.Bytes, 0L,
            r.Progress.Phase == OperationPhase.Copying ? total : 2 * total));
        Assert.Contains(reports.TakeWhile(r => r.Progress.Phase != OperationPhase.Comparing),
            r => r.Progress.Phase == OperationPhase.Copying);
        Assert.Contains(committed, records.Take(comparing[0].Logged));
        Assert.DoesNotContain(kept, records.Take(comparing[^1].Logged));
        Assert.DoesNotContain(reports, r => r.Progress.Phase == OperationPhase.RemovingSource);
        Assert.All(comparing, r => Assert.Equal((item.Number, 0L), (r.Progress.Number, r.Progress.Files)));
        var first = comparing[0].Progress.Bytes;
        var last = comparing[^1].Progress.Bytes;
        Assert.Contains(comparing, r => r.Progress.Bytes > total && r.Progress.Bytes < 2 * total);
        if (cancel)
        {
            Assert.Equal(total, first);
            Assert.InRange(last, total + 1, 2 * total - 1);
            Assert.Equal(OperationPhase.Cancelling, reports[^1].Progress.Phase);
            Assert.Single(reports, r => r.Progress.Phase == OperationPhase.Cancelling);
            Assert.Equal(0L, reports[^1].Progress.Files);
        }
        else
        {
            Expect("comparison after commit, including the named stream", $"{total} to {2 * total} bytes",
                $"{first} to {last} bytes", first == total && last == 2 * total);
            Assert.Equal(1L, reports[^1].Progress.Files);
        }

        FileIdentity LocalNtfs(string directory)
        {
            using var folder = HeldFolder(directory);
            Assert.True(Files.FileSystem(folder, out var system).Ok);
            Assert.Equal("NTFS", system, ignoreCase: true);
            var id = Stamp(folder, Files).Id;
            Assert.True(id.IsKnown && !id.OnServer);
            return id;
        }

        ItemStamp Check(string step, string directory, FileIdentity expectedFolder)
        {
            using var folder = HeldFolder(directory);
            Assert.True(expectedFolder.IsSameAs(Stamp(folder, Files).Id));
            using var file = Item(folder, name, Use.Read);
            var stamp = Stamp(file, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Id.Volume == expectedFolder.Volume);
            Assert.True(stamp is { IsFolder: false, ReparseTag: 0, Links: 1 });
            Assert.Equal(created.Ticks, stamp.Created);
            Assert.Equal(modified.Ticks, stamp.Modified);
            Assert.Equal(data.LongLength, stamp.Size);
            Assert.True(Files.Streams(file, out var streams).Ok);
            Assert.Equal(new NamedStream(stream, extra.LongLength), Assert.Single(streams));
            var (main, error) = PastCache(file);
            var (named, failed) = PastCache(file, stream);
            var whole = error == 0 && failed == 0 && main is not null && named is not null
                && main.AsSpan().SequenceEqual(data) && named.AsSpan().SequenceEqual(extra);
            Expect(step, "both streams complete", $"errors {error} and {failed}, equal {whole}", whole);
            Assert.True(whole);
            return stamp;
        }
    }
}

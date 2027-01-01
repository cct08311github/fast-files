using System.Text;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>Unpacking with every call failing, being cancelled or met by another program.</summary>
public sealed class ExtractFaultTests
{
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["a.txt"] = "first content",
        [@"dir\b.txt"] = "second content, longer",
        [@"dir\deep\c.txt"] = "third",
        [@"dir\deep\empty.txt"] = "",
    };

    private static ExtractRig Rig()
    {
        var zip = new ZipBytes();
        var first = zip.Add("a.txt", "first content");
        (first.DosDate, first.DosTime) = (0x5821, 0x6000);
        zip.Add("dir/");
        zip.Add("dir/b.txt", "second content, longer", method: 8).Descriptor = true;
        zip.Add("dir/deep/c.txt", "third");
        // Each folder's files precede its subfolders. Keep the last file after the last Write.
        zip.Add("dir/deep/empty.txt", method: 8).Descriptor = true;
        return new ExtractRig(zip, mark: ExtractRig.Mark);
    }

    // OtherAfter and TakenAfter model server-side replay. Extraction only writes to a local NTFS target.
    private static readonly Fault[] Faults =
        [.. Enum.GetValues<Fault>().Where(f => f is not (Fault.OtherAfter or Fault.TakenAfter))];

    private static readonly byte[] Mark = Encoding.UTF8.GetBytes(ExtractRig.Mark);

    private static void Whole(FakeFiles disk, FakeFiles.Node file, string path, string? changed = null)
    {
        Assert.True(Expected.TryGetValue(path, out var content), "not of the archive: " + path);
        Assert.Equal(changed ?? content, disk.Text(file));
        Assert.Equal(ExtractRig.Stream, Assert.Single(file.Streams.Keys));
        Assert.Equal(Mark, file.Streams[ExtractRig.Stream]);
    }

    private static void WholeTree(ExtractRig rig, FakeFiles.Node folder, FakeFiles.Node? added = null,
        (FakeFiles.Node Node, string Content)? changed = null)
    {
        Assert.True(folder.IsFolder);
        var dir = Assert.Single(folder.Children, c => c.IsFolder);
        var deep = Assert.Single(dir.Children, c => c.IsFolder);
        Assert.Equal(("dir", "deep"), (dir.Name, deep.Name));
        Assert.DoesNotContain(deep.Children, c => c.IsFolder);
        Assert.Empty(folder.Streams);
        Assert.Empty(dir.Streams);
        Assert.Empty(deep.Streams);
        var below = ExtractRig.Below(folder);
        if (added is not null)
        {
            Assert.True(below.Remove("theirs.txt", out var other));
            Assert.Same(added, other);
            Assert.Empty(added.Streams);
        }
        Assert.Equal(Expected.Keys.Order(), below.Keys.Order());
        foreach (var (path, file) in below)
            Whole(rig.Disk, file, path, changed is { } edit && edit.Node == file ? edit.Content : null);
    }

    // Holds at every moment, also when the program ended or the connection was lost.
    private static string? Unmarked(ExtractRig rig, FakeFiles.Node? added = null)
    {
        foreach (var made in rig.Disk.Find(ExtractRig.Out)!.Children.Where(c => c.IsFolder && c.Name != "kept"))
            foreach (var file in ExtractRig.Below(made).Values)
                if (file != added && (file.Data.Length > 0 || file.Streams.Count > 0)
                    && (!file.Streams.TryGetValue(ExtractRig.Stream, out var mark) || !mark.AsSpan().SequenceEqual(Mark)))
                    return file.Path;
        return null;
    }

    // The engine can catch exceptions from a file-system call. Assert these observations only after it returns.
    private static void Observe(ExtractRig rig, int call, List<string> problems)
    {
        try { if (Unmarked(rig) is { } path) problems.Add($"before call {call}: {path}"); }
        catch (Exception e) { problems.Add($"before call {call}: {e.Message}"); }
    }

    private static void CheckJournal(ExtractRig rig, ExtractResult result, Faulty calls, FakeFiles.Node? made,
        int at = 0, Fault? fault = null)
    {
        static bool Journal(string name) => name.StartsWith("Journal ", StringComparison.Ordinal);
        var attempts = calls.Names.Where(Journal).ToArray();
        var records = rig.Journal.Records;
        // LostFrom also breaks later writes to the journal. FilesLostFrom leaves the journal available.
        var failed = fault switch
        {
            null or Fault.FilesLostFrom => false,
            Fault.LostFrom => calls.Names.Skip(at - 1).Any(Journal),
            _ => Journal(calls.Names[at - 1]),
        };
        Assert.Equal(failed, result.NotRecorded);
        // LostAfter records the step before losing the reply. The caller still has to report the loss.
        var written = failed && fault != Fault.LostAfter ? attempts.Length - 1 : attempts.Length;
        Assert.Equal(attempts.Take(written), records.Select(r => $"Journal {r.Step}"));
        if (attempts.Length == 0)
        {
            Assert.Null(made);
            Assert.NotEqual(Reason.JournalFailed, result.Reason);
            return;
        }
        Assert.Equal("Journal Intended", attempts[0]);
        if (failed && attempts.Length == 1)
        {
            Assert.Equal((ExtractOutcome.Failed, Reason.JournalFailed), (result.Outcome, result.Reason));
            Assert.Null(made);
        }
        else if (result.Outcome == ExtractOutcome.Unknown) Assert.Single(attempts);
        else
        {
            var end = result.Outcome == ExtractOutcome.Complete ? JournalStep.Finished : JournalStep.Failed;
            Assert.Equal(["Journal Intended", $"Journal {end}"], attempts);
            if (records.Count == 2) Assert.Equal(records[0].Attempt, records[1].Attempt);
        }
    }

    private static void Check(ExtractRig rig, ExtractResult? result, Faulty calls, int at = 0, Fault? fault = null)
    {
        rig.Kept();
        Assert.DoesNotContain("Delete", calls.Names);
        // Single() in Made fails when there is more than one new item.
        var made = rig.Made;
        if (made is not null)
        {
            var intended = Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended);
            if (calls.Crashed)
            {
                Assert.Contains(made.Name, new[] { intended.TempName, intended.TargetName });
                if (made.Name == intended.TargetName) WholeTree(rig, made);
            }
        }
        if (result is null)
        {
            if (!calls.Crashed)
            {
                Assert.Null(made);
                Assert.Empty(rig.Journal.Records);
            }
            return;
        }
        CheckJournal(rig, result, calls, made, at, fault);
        if (result.Outcome is ExtractOutcome.Complete or ExtractOutcome.Partial) Assert.Equal(Reason.None, result.Reason);
        else Assert.NotEqual(Reason.None, result.Reason);
        Assert.All(result.Failures, f => Assert.True(f.Reason != Reason.None || f.Fault != ZipFault.None));
        if (made is null)
        {
            // A persistent outage prevents checking the first CreateFolder. A file-only outage can
            // start one call earlier, because it still lets the independent journal take Intended.
            var create = calls.Names.IndexOf("CreateFolder") + 1;
            var lostCreate = create > 0 && (fault is Fault.LostFrom or Fault.FilesLostFrom)
                && (at == create || fault == Fault.FilesLostFrom && calls.Names[at - 1] == "Journal Intended");
            if (lostCreate)
            {
                Assert.Equal((ExtractOutcome.Failed, Reason.ConnectionLost, 59), (result.Outcome, result.Reason, result.WindowsError));
                var intended = Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended);
                Assert.Equal(ExtractRig.Out + "\\" + intended.TempName, result.Left);
            }
            else Assert.Null(result.Left);
        }
        if (result.Outcome == ExtractOutcome.Unknown)
        {
            // The temporary path is a place to check. The rename may have succeeded.
            Assert.Null(result.Location);
            var intended = Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended);
            Assert.Equal(ExtractRig.Out + "\\" + intended.TempName, result.Left);
            if (made is not null) Assert.Contains(made.Name, new[] { intended.TempName, intended.TargetName });
            return;
        }
        if (made is not null) Assert.Contains(made.Path, new[] { result.Left, result.Location });
        switch (result.Outcome)
        {
            case ExtractOutcome.Complete:
                Assert.NotNull(made);
                Assert.Equal(result.Location, made.Path);
                Assert.Null(result.Left);
                Assert.Empty(result.Failures);
                WholeTree(rig, made);
                break;
            case ExtractOutcome.Partial:
            case ExtractOutcome.NotRenamed:
                Assert.NotNull(made);
                if (result.Outcome == ExtractOutcome.Partial)
                {
                    Assert.Equal(result.Location, made.Path);
                    Assert.NotEmpty(result.Failures);
                    Assert.EndsWith("（解壓縮未完成）", made.Name);
                }
                else
                {
                    Assert.Null(result.Location);
                    Assert.Equal(result.Left, made.Path);
                }
                var below = ExtractRig.Below(made);
                foreach (var (path, file) in below) Whole(rig.Disk, file, path);
                Assert.Equal(Expected.Keys.Order(),
                    below.Keys.Concat(result.Failures.Where(f => !f.IsFolder).Select(f => f.Path)).Order());
                break;
            default:
                Assert.Null(result.Location);
                break;
        }
    }

    private static int Count()
    {
        var rig = Rig();
        var counting = new Faulty(rig.Disk, rig.Journal);
        var result = rig.Extract(rig.Engine(counting, counting));
        Assert.Equal(ExtractOutcome.Complete, result!.Outcome);
        Check(rig, result, counting);
        Assert.Single(counting.Names, name => name == "SetBasic");
        Assert.Equal(Expected.Count, counting.Names.Count(name => name == "Flush"));
        Assert.True(counting.Names.LastIndexOf("WriteStream") > counting.Names.LastIndexOf("Write"));
        return counting.Calls;
    }

    [Fact]
    public void EveryCallThatFailsInEveryWayLeavesOnlyWhatIsTold()
    {
        var calls = Count();
        var outcomes = new HashSet<ExtractOutcome>();
        foreach (var fault in Faults)
            for (var at = 1; at <= calls; at++)
            {
                var rig = Rig();
                var faulty = new Faulty(rig.Disk, rig.Journal, at, fault);
                var unmarked = new List<string>();
                faulty.Meanwhile = n => Observe(rig, n, unmarked);
                ExtractResult? result = null;
                try { result = rig.Extract(rig.Engine(faulty, faulty)); }
                catch (Crash) { }
                if (faulty.Crashed) result = null;
                try
                {
                    Assert.Empty(unmarked);
                    Assert.Null(Unmarked(rig));
                    if (!faulty.Crashed) Assert.Equal(0, rig.Disk.OpenHandles);
                    Check(rig, result, faulty, at, fault);
                    if (!faulty.Crashed && faulty.Names[at - 1] == "SetBasic")
                    {
                        // The time is best effort. A refusal still yields the complete tree checked above.
                        Assert.NotNull(result);
                        if (fault is Fault.Refused or Fault.InUse) Assert.Equal(ExtractOutcome.Complete, result.Outcome);
                        else Assert.Equal((ExtractOutcome.Failed, fault == Fault.DiskFull ? Reason.DiskFull : Reason.ConnectionLost),
                            (result.Outcome, result.Reason));
                    }
                    if (faulty.Names[at - 1] == "Rename" && fault is Fault.Lost or Fault.DiskFull)
                    {
                        Assert.NotNull(result);
                        Assert.Equal(fault == Fault.Lost ? (ExtractOutcome.Unknown, Reason.ConnectionLost)
                            : (ExtractOutcome.NotRenamed, Reason.DiskFull), (result.Outcome, result.Reason));
                        Assert.NotNull(rig.Made);
                        Assert.Equal(rig.Made.Path, result.Left);
                        WholeTree(rig, rig.Made);
                    }
                    // A failure before the first byte leaves the current file empty in the reported tree.
                    // Anything already written must still have its full content and mark.
                    if (!faulty.Crashed && fault is not (Fault.LostFrom or Fault.FilesLostFrom) && rig.Made is { } made)
                        foreach (var (path, file) in ExtractRig.Below(made))
                        {
                            if (result?.Outcome == ExtractOutcome.Failed && file.Data.Length == 0
                                && faulty.Names[at - 1] is "CreateFile" or "WriteStream" or "Write")
                            {
                                Assert.Equal(made.Path, result.Left);
                                Assert.Null(result.Location);
                                Assert.Equal(Expected.Keys.ElementAt((int)result.Files), path);
                                if (faulty.Names[at - 1] == "Write" || faulty.Names[at - 1] == "WriteStream" && fault == Fault.LostAfter)
                                    Assert.Equal(Mark, file.Streams[ExtractRig.Stream]);
                                else Assert.Empty(file.Streams);
                            }
                            else Whole(rig.Disk, file, path);
                        }
                }
                catch (Exception e)
                {
                    throw new Xunit.Sdk.XunitException($"{fault} at {at} ({faulty.DescribeCall(at)}), {result?.Outcome}: {e.Message}", e);
                }
                if (result is not null) outcomes.Add(result.Outcome);
            }
        Assert.Superset(new HashSet<ExtractOutcome>
            { ExtractOutcome.Complete, ExtractOutcome.Partial, ExtractOutcome.Failed, ExtractOutcome.Unknown, ExtractOutcome.NotRenamed }, outcomes);
    }

    private sealed class CancelBeforeEmptyFile(Faulty calls, CancellationTokenSource stop) : IProgress<OperationProgress>
    {
        public int At { get; private set; }
        public void Report(OperationProgress value)
        {
            if (value.Phase != OperationPhase.Copying || value.Files != Expected.Count - 1) return;
            At = calls.Calls;
            stop.Cancel();
        }
    }

    [Fact]
    public void AfterCancellationOnlyTheJournalIsCalledAndItsFailureCannotChangeTheReason()
    {
        var (before, names) = Run();
        Assert.Equal(["Journal Failed"], names.Skip(before));
        foreach (var fault in Faults)
            try
            {
                var (cancelled, seen) = Run(before + 1, fault);
                Assert.Equal(before, cancelled);
                Assert.Equal(names, seen);
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"after cancellation {fault}: {e.Message}", e);
            }

        static (int AtCancellation, List<string> Names) Run(int at = 0, Fault? fault = null)
        {
            var rig = Rig();
            using var stop = new CancellationTokenSource();
            var calls = new Faulty(rig.Disk, rig.Journal, at, fault.GetValueOrDefault());
            var progress = new CancelBeforeEmptyFile(calls, stop);
            SortedDictionary<string, string>? beforeLoss = null;
            if (fault is Fault.LostFrom or Fault.FilesLostFrom)
                calls.Meanwhile = n => { if (n == at) beforeLoss = rig.Disk.Snapshot(); };
            ExtractResult? result = null;
            try { result = rig.Extract(rig.Engine(calls, calls), stop.Token, progress: progress); }
            catch (Crash) when (calls.Crashed) { }
            Assert.True(stop.IsCancellationRequested);
            Assert.True(progress.At > 0);
            Assert.Equal(fault is Fault.CrashBefore or Fault.CrashAfter, calls.Crashed);
            Assert.Equal(0, rig.Disk.OpenHandles);
            Assert.DoesNotContain("Rename", calls.Names);
            Check(rig, calls.Crashed ? null : result, calls, at, fault);
            var intended = Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended);
            var failedCall = at == 0 ? null : calls.Names[at - 1];
            var left = rig.Made;
            Assert.NotNull(left);
            Assert.True(left.IsFolder);
            Assert.Equal(intended.TempName, left.Name);
            var files = ExtractRig.Below(left);
            Assert.Equal(Expected.Keys.SkipLast(1), files.Keys);
            Assert.DoesNotContain(@"dir\deep\empty.txt", files.Keys);
            foreach (var (path, file) in files) Whole(rig.Disk, file, path);
            if (calls.Crashed)
            {
                var logged = failedCall == "Journal Failed" && fault == Fault.CrashAfter;
                JournalStep[] steps = logged ? [JournalStep.Intended, JournalStep.Failed] : [JournalStep.Intended];
                Assert.Equal(steps, rig.Journal.Records.Select(r => r.Step));
            }
            else
            {
                Assert.NotNull(result);
                Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled, Expected.Count - 1L),
                    (result.Outcome, result.Reason, result.Files));
                Assert.Empty(result.Failures);
                if (fault is Fault.LostFrom or Fault.FilesLostFrom)
                {
                    Assert.NotNull(beforeLoss);
                    Assert.Equal(beforeLoss, rig.Disk.Snapshot());
                    Assert.Equal("Journal Failed", calls.Names[^1]);
                    Assert.Equal(fault == Fault.LostFrom, result.NotRecorded);
                    Assert.Equal(fault == Fault.LostFrom ? JournalStep.Intended : JournalStep.Failed,
                        rig.Journal.Records[^1].Step);
                }
                Assert.Equal(left.Path, result.Left);
            }
            return (progress.At, calls.Names);
        }
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("size")]
    [InlineData("time")]
    [InlineData("reparse")]
    [InlineData("unavailable")]
    public void AFileWithoutAConfirmedRecordCannotBePlaced(string scenario)
    {
        var zip = new ZipBytes();
        var entry = zip.Add("first.txt", "one");
        (entry.DosDate, entry.DosTime) = (0x5821, 0x6000);
        zip.Add("next.txt", "two");
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        var faulty = new Faulty(rig.Disk, rig.Journal);
        FakeFiles.Node? file = null;
        faulty.Meanwhile = _ =>
        {
            if (faulty.Names[^1] != "Open Look" || rig.Made?.Children.SingleOrDefault() is not { } leaf) return;
            faulty.Meanwhile = null;
            file = leaf;
            switch (scenario)
            {
                case "replaced": leaf.Id++; break;
                case "size": leaf.Data = "longer"u8.ToArray(); break;
                case "time": leaf.Modified++; break;
                case "reparse": leaf.Tag = 0xA000000C; break;
                case "unavailable": faulty.Busy = call => call == "Open Look"; break;
            }
        };

        var result = rig.Extract(rig.Engine(faulty, faulty));
        Assert.NotNull(file);
        Assert.NotNull(result);
        var reason = scenario == "unavailable" ? Reason.InUse : Reason.TargetChanged;
        Assert.Equal((ExtractOutcome.Failed, reason, 0L), (result.Outcome, result.Reason, result.Files));
        var failure = Assert.Single(result.Failures);
        Assert.True(failure.Verification);
        Assert.Equal(reason, failure.Reason);
        Assert.Empty(rig.Waits);
        Assert.Equal("first.txt", failure.Path);
        Assert.Null(result.Location);
        Assert.Equal(rig.Made!.Path, result.Left);
        Assert.Same(file, Assert.Single(rig.Made.Children));
        Assert.Equal(scenario == "size" ? "longer" : "one", rig.Disk.Text(file));
        Assert.DoesNotContain("Rename", faulty.Names);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("missing", false, false)]
    [InlineData("missing", true, false)]
    [InlineData("refused", false, false)]
    [InlineData("refused", true, false)]
    [InlineData("set", false, false)]
    [InlineData("set", true, false)]
    [InlineData("missing", true, true)]
    [InlineData("refused", true, true)]
    [InlineData("set", true, true)]
    public void CheckContentChangedBetweenClosingAndTheFirstStamp(string time, bool change, bool keepTimes)
    {
        var zip = new ZipBytes();
        var entry = zip.Add("field.txt", "one");
        if (time != "missing") entry.DosDate = 0x5821;
        var rig = new ExtractRig(zip);
        var calls = new Faulty(rig.Disk, rig.Journal) { Busy = call => time == "refused" && call == "SetBasic" };
        FakeFiles.Node? file = null;
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] != "Open Look" || rig.Made?.Children.SingleOrDefault() is not { } leaf) return;
            calls.Meanwhile = null;
            file = leaf;
            Assert.Empty(leaf.Open);
            Assert.Equal("one", rig.Disk.Text(leaf));
            if (!change) return;
            leaf.Data = "two"u8.ToArray();
            if (!keepTimes) leaf.Modified = leaf.Changed = rig.Disk.Now();
        };

        var result = rig.Extract(rig.Engine(calls, calls));
        Assert.NotNull(result);
        Assert.NotNull(file);
        Assert.Equal(time == "missing" ? 0 : 1, calls.Names.Count(n => n == "SetBasic"));
        Assert.Same(file, Assert.Single(rig.Made!.Children));
        Assert.Equal(change ? "two" : "one", rig.Disk.Text(file));
        Assert.Empty(rig.Waits);
        if (change)
        {
            Assert.Equal((ExtractOutcome.Failed, Reason.TargetChanged), (result.Outcome, result.Reason));
            Assert.Equal(new ExtractFailure("field.txt", false, ZipFault.None, Reason.TargetChanged, 0)
                { Verification = true }, Assert.Single(result.Failures));
            Assert.Null(result.Location);
            Assert.Equal(rig.Made.Path, result.Left);
            Assert.StartsWith("~ff-", rig.Made.Name);
            Assert.DoesNotContain("Rename", calls.Names);
            Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        }
        else
        {
            Assert.Equal((ExtractOutcome.Complete, Reason.None, 1L, 3L),
                (result.Outcome, result.Reason, result.Files, result.Bytes));
            Assert.Empty(result.Failures);
            Assert.Equal(ExtractRig.Out + @"\a", result.Location);
            Assert.Null(result.Left);
            Assert.Equal([JournalStep.Intended, JournalStep.Finished], rig.Journal.Records.Select(r => r.Step));
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("same-size")]
    [InlineData("same-size-with-time")]
    [InlineData("extra-stream")]
    [InlineData("late-stream")]
    [InlineData("mark-changed")]
    [InlineData("mark-missing")]
    [InlineData("unreadable")]
    [InlineData("wrong-size")]
    [InlineData("mark-busy")]
    [InlineData("changed-tail")]
    [InlineData("streams-unknown")]
    [InlineData("short-reads")]
    [InlineData("untouched")]
    public void CancellationPreservesTheClosedFileWithoutRereadingOrRemovingIt(string scenario)
    {
        var zip = new ZipBytes();
        var first = zip.Add("one.txt", "original");
        if (scenario == "same-size-with-time") (first.DosDate, first.DosTime) = (0x5821, 0x6000);
        zip.Add("two.txt", "second");
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        using var stop = new CancellationTokenSource();
        FakeFiles.Node? found = null;
        var faulty = new Faulty(rig.Disk, rig.Journal);
        faulty.Meanwhile = _ =>
        {
            if (found is not null || rig.Made is not { } made) return;
            var leaf = made.Children.SingleOrDefault(f => f.Name == "one.txt");
            if (leaf is null || leaf.Data.Length != 8 || !FakeFiles.Allows(leaf, FakeFiles.Right.Write)) return;
            // First opportunity after the writer closes, before the final times have been sampled.
            found = leaf;
            switch (scenario)
            {
                case "same-size":
                case "same-size-with-time": leaf.Data = "modified"u8.ToArray(); break;
                case "extra-stream": leaf.Streams.Add(":notes:$DATA", "added"u8.ToArray()); break;
                case "late-stream":
                    faulty.Meanwhile = _ =>
                    {
                        if (faulty.Names[^1] != "Journal Failed") return;
                        faulty.Meanwhile = null;
                        leaf.Streams.Add(":notes:$DATA", "added"u8.ToArray());
                    };
                    break;
                case "mark-changed": leaf.Streams[ExtractRig.Stream][^3] = (byte)'4'; break;
                case "mark-missing": leaf.Streams.Clear(); break;
                case "unreadable": faulty.Busy = call => call == "OpenContent"; break;
                case "wrong-size": faulty.HandleSizeDifference = 1; break;
                case "mark-busy":
                    var opened = 0;
                    faulty.Busy = call => call == "OpenContent" && ++opened == 2;
                    break;
                case "changed-tail": faulty.WrongAtEnd = (_, stream, _, _) => stream.Length == 0; break;
                case "streams-unknown": faulty.Busy = call => call == "Streams"; break;
                case "short-reads": rig.Disk.ReadsAtMost = 2; break;
            }
            stop.Cancel();
        };

        var result = rig.Extract(rig.Engine(faulty, faulty), stop.Token);
        Assert.NotNull(found);
        Assert.NotNull(result);
        Assert.Equal(ExtractOutcome.Cancelled, result.Outcome);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.DoesNotContain(faulty.Names.Skip(faulty.Names.IndexOf("Open Look", faulty.Names.IndexOf("CreateFile"))),
            call => call is "Open ReadForMove" or "OpenContent" or "Streams" or "Read");
        Assert.NotNull(rig.Made);
        Assert.Equal(rig.Made.Path, result.Left);
        Assert.Same(found, Assert.Single(rig.Made.Children));
        Assert.Equal(scenario.StartsWith("same-size", StringComparison.Ordinal) ? "modified" : "original", rig.Disk.Text(found));
        if (scenario is "extra-stream" or "late-stream") Assert.Equal("added"u8.ToArray(), found.Streams[":notes:$DATA"]);
        if (scenario == "mark-missing") Assert.Empty(found.Streams);
        else if (scenario == "mark-changed") Assert.Equal((byte)'4', found.Streams[ExtractRig.Stream][^3]);
        else Assert.Equal(Mark, found.Streams[ExtractRig.Stream]);
    }

    [Theory]
    [InlineData("additional")]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("busy")]
    [InlineData("link")]
    [InlineData("unmarked")]
    [InlineData("marked")]
    public void CancellationDuringTheWriteRetainsTheStillOpenFile(string scenario)
    {
        var zip = new ZipBytes();
        zip.Add("leaf.txt", new string('a', 260_000));
        var rig = new ExtractRig(zip, mark: scenario == "unmarked" ? null : ExtractRig.Mark);
        using var stop = new CancellationTokenSource();
        var faulty = new Faulty(rig.Disk, rig.Journal);
        FakeFiles.Node? file = null;
        faulty.Meanwhile = _ =>
        {
            if (faulty.Names[^1] != "Write" || rig.Made?.Children.SingleOrDefault() is not { Data.Length: > 0 } leaf) return;
            faulty.Meanwhile = null;
            file = leaf;
            switch (scenario)
            {
                case "additional": leaf.Streams.Add(":note:$DATA", [5]); break;
                case "changed": leaf.Streams[ExtractRig.Stream][^3] = (byte)'4'; break;
                case "missing": leaf.Streams.Clear(); break;
                case "unknown": faulty.Busy = call => call == "Streams"; break;
                case "busy": faulty.Busy = call => call == "OpenContent"; break;
                case "link": leaf.Attributes |= FileAttributes.ReparsePoint; break;
            }
            stop.Cancel();
        };
        var result = rig.Extract(rig.Engine(faulty, faulty), stop.Token);
        Assert.NotNull(file);
        Assert.InRange(file.Data.Length, 1, 259_999);
        Assert.NotNull(result);
        Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
        Assert.Null(result.Location);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.Equal(new string('a', file.Data.Length), rig.Disk.Text(file));
        if (scenario == "marked") Assert.Equal(Mark, file.Streams[ExtractRig.Stream]);
        if (scenario == "unmarked") Assert.Empty(file.Streams);
        Assert.NotNull(rig.Made);
        Assert.Equal(rig.Made.Path, result.Left);
        Assert.Same(file, Assert.Single(rig.Made.Children));
        if (scenario == "additional") Assert.Equal((byte)5, Assert.Single(file.Streams[":note:$DATA"]));
        if (scenario == "changed") Assert.Equal((byte)'4', file.Streams[ExtractRig.Stream][^3]);
        if (scenario == "missing") Assert.Empty(file.Streams);
    }

    [Fact]
    public void AZoneStreamAlreadyPresentBeforeMarkingCannotBeDiscarded()
    {
        var zip = new ZipBytes();
        zip.Add("leaf.txt", "example");
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        var faulty = new Faulty(rig.Disk, rig.Journal);
        faulty.Meanwhile = _ =>
        {
            if (faulty.Names[^1] == "WriteStream")
                rig.Made!.Children.Single().Streams.Add(ExtractRig.Stream, Encoding.ASCII.GetBytes(ExtractRig.Mark));
        };

        var result = rig.Extract(rig.Engine(faulty, faulty));
        Assert.NotNull(result);
        Assert.Equal(ExtractOutcome.Failed, result.Outcome);
        Assert.Null(result.Location);
        Assert.NotNull(rig.Made);
        Assert.Equal(rig.Made.Path, result.Left);
        var leaf = Assert.Single(rig.Made.Children);
        Assert.Empty(leaf.Data);
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(leaf.Streams[ExtractRig.Stream]));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("root-stream")]
    [InlineData("child-stream")]
    [InlineData("empty-stream")]
    [InlineData("streams-unknown")]
    [InlineData("other-creation")]
    [InlineData("reparse-attribute")]
    [InlineData("reparse-tag")]
    [InlineData("root-changed")]
    [InlineData("untouched")]
    public void CancellationPreservesEveryCreatedDirectoryAndItsStreams(string scenario)
    {
        var zip = new ZipBytes();
        zip.Add("one/");
        zip.Add("two/");
        zip.Add("z/");
        var rig = new ExtractRig(zip);
        using var stop = new CancellationTokenSource();
        var faulty = new Faulty(rig.Disk, rig.Journal);
        FakeFiles.Node? first = null;
        faulty.Meanwhile = _ =>
        {
            // The first subfolder has closed. Let one more be made, then cancel before the last.
            if (faulty.Names[^1] != "CreateFolder" || rig.Made is not { Children.Count: 1 } root) return;
            first = root.Children[0];
            faulty.Meanwhile = null;
            switch (scenario)
            {
                case "root-stream": root.Streams.Add(":note:$DATA", "root"u8.ToArray()); break;
                case "child-stream": first.Streams.Add(":note:$DATA", "inside"u8.ToArray()); break;
                case "empty-stream": first.Streams.Add(":note:$DATA", []); break;
                case "streams-unknown": faulty.Busy = call => call == "Streams"; break;
                case "other-creation": first.Created++; break;
                case "reparse-attribute": first.Attributes |= FileAttributes.ReparsePoint; break;
                case "reparse-tag": first.Tag = 0xa0000003; break;
                case "root-changed": root.Created++; break;
            }
            stop.Cancel();
        };

        var result = rig.Extract(rig.Engine(faulty, faulty), stop.Token);
        Assert.NotNull(first);
        Assert.NotNull(result);
        Assert.Equal(ExtractOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Location);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
        Assert.DoesNotContain("Delete", faulty.Names);
        var left = rig.Made;
        Assert.NotNull(left);
        Assert.Equal(left.Path, result.Left);
        if (scenario == "root-stream") Assert.Equal("root"u8.ToArray(), left.Streams[":note:$DATA"]);
        Assert.Same(first, left.Children[0]);
        Assert.Equal(["one", "two"], left.Children.Select(n => n.Name));
        if (scenario == "child-stream") Assert.Equal("inside"u8.ToArray(), first.Streams[":note:$DATA"]);
        if (scenario == "empty-stream") Assert.Empty(first.Streams[":note:$DATA"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedInitialDirectoryCheckLeavesThatDirectoryAlone(bool child)
    {
        var rig = Rig();
        var faulty = new Faulty(rig.Disk, rig.Journal) { RefuseCreatedCheck = !child };
        if (child)
            faulty.Meanwhile = _ =>
            {
                if (rig.Made is { } root && root.Children.Any(f => f.IsFolder)) faulty.RefuseCreatedCheck = true;
            };
        var result = rig.Extract(rig.Engine(faulty, faulty));
        Assert.True(faulty.RefusedCreatedCheck);
        Assert.NotNull(result);
        Assert.Equal(ExtractOutcome.Failed, result.Outcome);
        Assert.NotNull(rig.Made);
        Assert.Equal(rig.Made.Path, result.Left);
        Assert.DoesNotContain("Delete", faulty.Names);
        if (child)
        {
            Assert.Equal(["a.txt", "dir"], rig.Made.Children.Select(n => n.Name));
            Whole(rig.Disk, rig.Made.Children[0], "a.txt");
            Assert.Empty(rig.Made.Children[1].Children);
        }
        else Assert.Empty(rig.Made.Children);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void AClosedFileThatCannotBeVerifiedDoesNotHideVerifiedSiblings()
    {
        var zip = new ZipBytes();
        zip.Add("first.txt", "one");
        zip.Add("next.txt", "two");
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        var faulty = new Faulty(rig.Disk, rig.Journal);
        FakeFiles.Node? changed = null;
        faulty.Meanwhile = _ =>
        {
            if (faulty.Names[^1] != "Open Look" || rig.Made?.Children.Count != 2) return;
            faulty.Meanwhile = null;
            changed = rig.Made.Children.Single(c => c.Name == "next.txt");
            changed.Id++;
        };
        var result = rig.Extract(rig.Engine(faulty, faulty))!;
        Assert.NotNull(changed);
        Assert.Equal((ExtractOutcome.Failed, Reason.TargetChanged, 1L), (result.Outcome, result.Reason, result.Files));
        Assert.Equal("next.txt", Assert.Single(result.Failures).Path);
        Assert.Equal(rig.Made!.Path, result.Left);
        Assert.Null(result.Location);
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.Equal(["first.txt", "next.txt"], rig.Made.Children.Select(n => n.Name));
        Assert.Equal("one", rig.Disk.Text(rig.Made.Children[0]));
        Assert.Same(changed, rig.Made.Children[1]);
        Assert.Equal("two", rig.Disk.Text(changed));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    private static ExtractResult? WithCancellation(ExtractRig rig, Faulty calls, CancellationToken stop,
        IProgress<OperationProgress>? progress = null)
    {
        try
        {
            var result = rig.Extract(rig.Engine(calls, calls), stop, progress: progress);
            if (result is null)
            {
                Assert.True(stop.IsCancellationRequested);
                Assert.Equal((Reason.Cancelled, ZipProblem.None), rig.Refusal);
            }
            return result;
        }
        catch (OperationCanceledException e) when (stop.IsCancellationRequested && e.CancellationToken == stop)
        {
            return null;
        }
    }

    private static void CheckCancelledTree(ExtractRig rig, Faulty calls, ExtractResult result, FakeFiles.Node? made)
    {
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.Null(result.Location);
        if (!calls.Names.Contains("CreateFolder"))
        {
            Assert.Null(result.Left);
            Assert.Null(made);
            return;
        }
        Assert.NotNull(made);
        Assert.Equal(made.Path, result.Left);
        Assert.Equal(rig.Journal.Records[0].TempName, made.Name);
        var files = ExtractRig.Below(made);
        Assert.Equal(calls.Names.Count(n => n == "CreateFile"), files.Count);
        Assert.Equal(Expected.Keys.Take(files.Count), files.Keys);
        Assert.InRange(files.Count - result.Files, 0, 1);
        foreach (var (path, file) in files)
        {
            if (file.Data.Length > 0 || path != files.Keys.Last() || files.Count == result.Files)
                Whole(rig.Disk, file, path);
            else Assert.Equal(Mark, file.Streams[ExtractRig.Stream]);
        }
        if (result.Files == Expected.Count) WholeTree(rig, made);
    }

    [Fact]
    public void CancellingAtEveryCallReportsAnyCreatedTreeOrFinishes()
    {
        var calls = Count();
        var cancelled = 0;
        for (var at = 1; at <= calls; at++)
        {
            var rig = Rig();
            using var stop = new CancellationTokenSource();
            var unmarked = new List<string>();
            var faulty = new Faulty(rig.Disk, rig.Journal)
            {
                Meanwhile = n =>
                {
                    Observe(rig, n, unmarked);
                    if (n == at) stop.Cancel();
                },
            };
            ExtractResult? result = null;
            try
            {
                result = WithCancellation(rig, faulty, stop.Token);
                Assert.True(stop.IsCancellationRequested);
                Assert.Empty(unmarked);
                Assert.Equal(0, rig.Disk.OpenHandles);
                Assert.Null(Unmarked(rig));
                Check(rig, result, faulty);
                // Once Rename is in flight the result has to follow the completed operation.
                // Cancellation before the final name lookup must still prevent placement.
                var rename = faulty.Names.IndexOf("Rename");
                if (rename >= 0)
                {
                    Assert.Equal("Open Look", faulty.Names[rename - 1]);
                    Assert.True(at >= rename);
                    Assert.Equal(ExtractOutcome.Complete, result!.Outcome);
                }
                else if (result is not null) Assert.Equal(ExtractOutcome.Cancelled, result.Outcome);
                if (result is { Outcome: ExtractOutcome.Cancelled })
                {
                    cancelled++;
                    CheckCancelledTree(rig, faulty, result, rig.Made);
                }
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"cancel at {at} ({faulty.DescribeCall(at)}), {result?.Outcome}: {e.Message}", e);
            }
        }
        Assert.True(cancelled > 10);
    }

    public enum Meddling { AddFile, Change, ChangeSameSize, HoldOpen, TakeName }

    // The last file report precedes verification, including when that file had no Write.
    // Record only calls strictly before the intervention, while there is no fault or cancellation.
    private sealed class FinalChecks : IProgress<OperationProgress>
    {
        private bool _written;
        public readonly HashSet<FakeFiles.Node> Checked = [];

        public void Report(OperationProgress value)
        {
            if (value.Phase == OperationPhase.Copying && value.Files == Expected.Count) _written = true;
        }

        public void Observe(ExtractRig rig, string call)
        {
            if (!_written || call is not ("Streams" or "CheckNames") || rig.Made is not { } folder) return;
            if (call == "CheckNames")
            {
                if (folder.Open.Any(h => h.Use == Use.ListFolder)) Checked.Add(folder);
                return;
            }
            // The stream listing is the last check while this file is held against writers.
            foreach (var file in ExtractRig.Below(folder).Values)
                if (file.Open.Any(h => h.Use == Use.Read)) Checked.Add(file);
        }
    }

    private static void CheckIntervention(ExtractRig rig, ExtractResult? result, Faulty calls, Meddling what,
        bool cancelled, FakeFiles.Node? made, FakeFiles.Node? other)
    {
        Assert.DoesNotContain("Delete", calls.Names);
        if (result is null)
        {
            Assert.True(cancelled);
            Assert.Equal(Meddling.TakeName, what);
            Assert.Null(made);
            Assert.Empty(rig.Journal.Records);
            return;
        }
        CheckJournal(rig, result, calls, made);
        Assert.Empty(result.LeftOut);
        if (other is null) Assert.Equal(ExtractOutcome.Complete, result.Outcome);
        if (result.Outcome == ExtractOutcome.Complete)
        {
            Assert.NotNull(made);
            Assert.NotNull(result.Location);
            Assert.Equal(Expected.Count, result.Files);
            var finished = rig.Journal.Records[^1];
            Assert.Equal(made.Name, finished.TargetName);
            Assert.Equal(made.Id, (ulong)finished.Result!.Id.File);
            return;
        }
        Assert.Null(result.Location);
        if (what != Meddling.TakeName) Assert.NotNull(result.Left);
        if (result.Outcome == ExtractOutcome.Cancelled)
        {
            Assert.True(cancelled);
            Assert.Equal(Reason.Cancelled, result.Reason);
            Assert.Empty(result.Failures);
            if (what == Meddling.TakeName) CheckCancelledTree(rig, calls, result, made);
            return;
        }
        Assert.NotNull(made);
        Assert.NotNull(other);
        if (what == Meddling.HoldOpen)
        {
            Assert.Equal((ExtractOutcome.NotRenamed, Reason.InUse), (result.Outcome, result.Reason));
            Assert.Empty(result.Failures);
            WholeTree(rig, made);
            return;
        }
        Assert.True(what is Meddling.AddFile or Meddling.Change or Meddling.ChangeSameSize);
        Assert.Equal((ExtractOutcome.Failed, Reason.TargetChanged), (result.Outcome, result.Reason));
        var folder = what == Meddling.AddFile;
        var path = folder ? "a" : Assert.Single(ExtractRig.Below(made), p => p.Value == other).Key;
        Assert.Equal(new ExtractFailure(path, folder, ZipFault.None, Reason.TargetChanged, result.WindowsError)
            { Verification = true }, Assert.Single(result.Failures));
    }

    [Theory]
    [InlineData(Meddling.AddFile, false), InlineData(Meddling.AddFile, true)]
    [InlineData(Meddling.Change, false), InlineData(Meddling.Change, true)]
    [InlineData(Meddling.ChangeSameSize, false), InlineData(Meddling.ChangeSameSize, true)]
    [InlineData(Meddling.HoldOpen, false), InlineData(Meddling.HoldOpen, true)]
    [InlineData(Meddling.TakeName, false), InlineData(Meddling.TakeName, true)]
    public void WhatAnotherProgramDidAtAnyCallStays(Meddling what, bool thenCancel)
    {
        var calls = Count();
        var met = 0;
        var beyondNormalRun = 0;
        var heldBeforeRename = 0;
        var heldAfterRename = 0;
        for (var at = 1; at <= calls; at++)
        {
            // Measure this intervention once, without cancelling. Retries can make its path much longer.
            // The final journal entry after cancellation must never extend this loop.
            var (intervened, last) = Run(null);
            if (!intervened) continue;
            if (!thenCancel)
            {
                met++;
                continue;
            }
            for (var cancelAt = at; cancelAt <= last; cancelAt++)
            {
                Run(cancelAt);
                met++;
                if (cancelAt > calls) beyondNormalRun++;
            }

            (bool Intervened, int Calls) Run(int? cancelAt)
            {
                var rig = Rig();
                using var stop = new CancellationTokenSource();
                var theirs = new List<(FakeFiles.Node Node, string Content)>();
                FakeFiles.Handle? open = null;
                string? heldUnder = null;
                var faulty = new Faulty(rig.Disk, rig.Journal);
                var checks = new FinalChecks();
                faulty.Meanwhile = n =>
                {
                    if (n < at) checks.Observe(rig, faulty.Names[^1]);
                    else if (n == at) Meddle();
                    if (n == cancelAt) stop.Cancel();
                };
                ExtractResult? result = null;
                try
                {
                    try { result = WithCancellation(rig, faulty, stop.Token, checks); }
                    finally { open?.Dispose(); }
                    Assert.True(faulty.Calls >= at);
                    Assert.Equal(cancelAt.HasValue, stop.IsCancellationRequested);
                    if (cancelAt.HasValue) Assert.Single(theirs);
                    Assert.Equal(0, rig.Disk.OpenHandles);
                    var added = what == Meddling.AddFile && theirs.Count > 0 ? theirs[0].Node : null;
                    Assert.Null(Unmarked(rig, added));
                    var ours = rig.Disk.Find(ExtractRig.Out)!.Children.Where(child =>
                        child.Name is not ("kept.txt" or "kept") && !theirs.Any(t => t.Node == child)).ToArray();
                    // TakeName can leave two new entries at the top. Only our own folder belongs in the journal.
                    CheckIntervention(rig, result, faulty, what, stop.IsCancellationRequested,
                        ours.SingleOrDefault(), theirs.SingleOrDefault().Node);
                    if (heldUnder is not null)
                    {
                        Assert.NotNull(result);
                        if (heldUnder == "a")
                        {
                            Assert.Equal(ExtractOutcome.Complete, result.Outcome);
                            heldAfterRename++;
                        }
                        else
                        {
                            Assert.Equal(rig.Journal.Records[0].TempName, heldUnder);
                            Assert.NotEqual(ExtractOutcome.Complete, result.Outcome);
                            if (result.Outcome != ExtractOutcome.Cancelled)
                            {
                                Assert.Equal(5, rig.Waits.Count);
                                Assert.Equal((ExtractOutcome.NotRenamed, Reason.InUse, (int)FsKind.InUse),
                                    (result.Outcome, result.Reason, result.WindowsError));
                            }
                            heldBeforeRename++;
                        }
                    }
                    if (what == Meddling.TakeName && !cancelAt.HasValue) Assert.Equal(ExtractOutcome.Complete, result?.Outcome);
                    if (result?.Location is { } location)
                    {
                        var folder = Assert.Single(ours);
                        Assert.True(folder.IsFolder);
                        Assert.Equal(location, folder.Path);
                        Assert.Null(result.Left);
                        Assert.Equal(ExtractOutcome.Complete, result.Outcome);
                        var taken = what == Meddling.TakeName && theirs.Count > 0;
                        Assert.Equal(taken ? "a (2)" : "a", folder.Name);
                        Assert.Equal(Reason.None, result.Reason);
                        Assert.Empty(result.Failures);
                        // A new entry must have arrived after the root listing. A changed file must
                        // have been checked already. Neither check protects it through the rename.
                        if (added is not null) Assert.Contains(folder, checks.Checked);
                        var changed = theirs.Count > 0 && what is Meddling.Change or Meddling.ChangeSameSize;
                        if (changed) Assert.Contains(theirs[0].Node, checks.Checked);
                        WholeTree(rig, folder, added, changed ? theirs[0] : null);
                    }
                    else if (result?.Left is { } left)
                    {
                        var temp = Assert.Single(ours);
                        Assert.True(temp.IsFolder);
                        Assert.Equal(left, temp.Path);
                        Assert.Matches(@"^~ff-[0-9a-f]{32}\.tmp$", temp.Name);
                        Assert.Equal(Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended).TempName, temp.Name);
                    }
                    else Assert.Empty(ours);
                    rig.Kept(taken: what == Meddling.TakeName ? theirs.SingleOrDefault().Node : null);
                    foreach (var (node, content) in theirs)
                    {
                        if (what == Meddling.TakeName) Assert.Equal(ExtractRig.Out + @"\a", node.Path);
                        Assert.Contains(node, node.Parent!.Children);
                        Assert.Same(node, rig.Disk.Find(node.Path));
                        Assert.Equal(content, rig.Disk.Text(node));
                    }
                    return (theirs.Count > 0, faulty.Calls);
                }
                catch (Exception e)
                {
                    throw new Xunit.Sdk.XunitException(
                        $"{what} at {at} ({faulty.DescribeCall(at)}), cancel at {cancelAt}, {result?.Outcome}: {e.Message}", e);
                }

                void Meddle()
                {
                    var made = rig.Made;
                    if (what == Meddling.TakeName)
                    {
                        if (rig.Disk.Find(ExtractRig.Out + @"\a") is not null) return;
                        theirs.Add((rig.Disk.AddFile(ExtractRig.Out, "a", "theirs"), "theirs"));
                    }
                    else if (made is null) return;
                    else if (what == Meddling.AddFile)
                        theirs.Add((rig.Disk.AddFile(made.Path, "theirs.txt", "theirs"), "theirs"));
                    else if (ExtractRig.Below(made).Values.FirstOrDefault(f => FakeFiles.Allows(f, FakeFiles.Right.Write)
                        && f.Data.Length > 0) is { } file)
                    {
                        if (what == Meddling.HoldOpen)
                        {
                            heldUnder = made.Name;
                            open = new FakeFiles.Handle(file, FakeFiles.Right.Read, FakeFiles.Right.Read);
                            theirs.Add((file, rig.Disk.Text(file)));
                        }
                        else
                        {
                            var content = what == Meddling.Change ? "changed by somebody" : new string('x', file.Data.Length);
                            file.Data = Encoding.UTF8.GetBytes(content);
                            file.Modified = file.Changed = rig.Disk.Now();
                            theirs.Add((file, content));
                        }
                    }
                }
            }
        }
        Assert.True(met > 0);
        if (what == Meddling.HoldOpen)
        {
            Assert.True(heldBeforeRename > 0);
            Assert.True(heldAfterRename > 0);
        }
        if (thenCancel && what is Meddling.HoldOpen or Meddling.TakeName) Assert.True(beyondNormalRun > 0);
    }
}

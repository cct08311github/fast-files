using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class ArchiveCancellationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void AnUnconfirmedMarkAfterRunningOutOfSpaceCannotAuthorizeDeletionOrContent(int length)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(ExtractRig.Mark)[..length];
        var zip = new ZipBytes();
        zip.Add("a.txt", "leaf");
        var unpack = new ExtractRig(zip, mark: ExtractRig.Mark);
        var baseline = new Faulty(unpack.Disk, unpack.Journal);
        Assert.Equal(ExtractOutcome.Complete, unpack.Extract(unpack.Engine(baseline, baseline))!.Outcome);
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        var calls = Interrupt(rig.Disk, rig.Journal, () => Assert.Single(rig.Made!.Children));
        var result = rig.Extract(rig.Engine(calls, calls))!;
        Assert.Equal((ExtractOutcome.Failed, Reason.DiskFull, 112), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Null(result.Location);
        Assert.Equal(rig.Made!.Path, result.Left);
        Check(Assert.Single(rig.Made.Children), calls, rig.Disk, rig.Journal);
        rig.Kept();

        var packing = PackRig.Tree(marked: true);
        baseline = new Faulty(packing.Disk, packing.Journal);
        Assert.Equal(PackOutcome.Complete, packing.Pack(packing.Engine(baseline, baseline)).Result!.Outcome);
        var pack = PackRig.Tree(marked: true);
        calls = Interrupt(pack.Disk, pack.Journal, () => Assert.Single(pack.Made));
        var made = pack.Pack(pack.Engine(calls, calls)).Result!;
        Assert.Equal((PackOutcome.Failed, Reason.DiskFull, 112), (made.Outcome, made.Reason, made.WindowsError));
        Assert.Null(made.Location);
        var temp = Assert.Single(pack.Made);
        Assert.Equal(temp.Path, made.Left);
        Check(temp, calls, pack.Disk, pack.Journal);
        pack.Kept();

        Faulty Interrupt(FakeFiles disk, MemoryJournal journal, Func<FakeFiles.Node> file)
        {
            var at = baseline.Names.IndexOf("WriteStream") + 1;
            Assert.InRange(at, 1, baseline.Names.IndexOf("Write"));
            // A named stream can already exist by the time the write reports disk full.
            return new Faulty(disk, journal, at, Fault.DiskFull)
            {
                Meanwhile = n => { if (n == at) file().Streams.Add(ExtractRig.Stream, [.. bytes]); },
            };
        }

        void Check(FakeFiles.Node file, Faulty faulty, FakeFiles disk, MemoryJournal journal)
        {
            Assert.Empty(file.Data);
            Assert.Equal(bytes, file.Streams[ExtractRig.Stream]);
            Assert.Contains("WriteStream", faulty.Names);
            Assert.DoesNotContain("Write", faulty.Names);
            Assert.DoesNotContain("Rename", faulty.Names);
            Assert.DoesNotContain("Delete", faulty.Names);
            Assert.Equal([JournalStep.Intended, JournalStep.Failed], journal.Records.Select(r => r.Step));
            Assert.Equal(0, disk.OpenHandles);
        }
    }

    [Theory]
    [InlineData("OpenContent", false)]
    [InlineData("OpenContent", true)]
    [InlineData("Read", false)]
    [InlineData("Read", true)]
    [InlineData("CheckHandle", false)]
    [InlineData("CheckHandle", true)]
    [InlineData("Read end", false)]
    [InlineData("Read end", true)]
    [InlineData("Streams", false)]
    [InlineData("Streams", true)]
    public void TemporaryConflictOrCancellationDuringTheFinalMarkCheck(string point, bool cancel)
    {
        var zip = new ZipBytes();
        zip.Add("a.txt", "leaf");
        var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
        var calls = new Faulty(rig.Disk, rig.Journal);
        var hit = false;
        bool Interrupt(string call)
        {
            if (hit || !calls.Names.Contains("CreateFile")) return false;
            var start = calls.Names.LastIndexOf("Open Read");
            if (start < calls.Names.IndexOf("CreateFile")) return false;
            var current = call == "Read" && calls.Names.Skip(start).Contains("CheckHandle") ? "Read end" : call;
            return hit = current == point;
        }
        if (cancel) calls.CancelCall = Interrupt;
        else calls.Busy = Interrupt;
        var result = rig.Extract(rig.Engine(calls, calls));
        Assert.True(hit);
        Assert.NotNull(result);
        Assert.Empty(result.Failures);
        Assert.Equal(cancel ? 0 : 1, rig.Waits.Count);
        Assert.DoesNotContain("Delete", calls.Names);
        var made = Assert.Single(rig.Made!.Children);
        Assert.Equal("leaf", rig.Disk.Text(made));
        Assert.Equal(ExtractRig.Mark, System.Text.Encoding.ASCII.GetString(made.Streams[ExtractRig.Stream]));
        if (cancel)
        {
            Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled, 1235), (result.Outcome, result.Reason, result.WindowsError));
            Assert.Equal(rig.Made.Path, result.Left);
            Assert.Null(result.Location);
            Assert.DoesNotContain("Rename", calls.Names);
        }
        else
        {
            Assert.Equal(ExtractOutcome.Complete, result.Outcome);
            Assert.Equal(rig.Made!.Path, result.Location);
            Assert.Null(result.Left);
            Assert.Equal(2, calls.Names.Skip(calls.Names.IndexOf("CreateFile")).Count(c => c == "Open Read"));
            Assert.Equal(1, calls.Names.Count(c => c == "Rename"));
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("OpenContent")]
    [InlineData("Read")]
    [InlineData("CheckHandle")]
    [InlineData("Read end")]
    [InlineData("Streams")]
    public void LossOfTheDriveOrSpaceDuringMarkVerificationKeepsTheReason(string point)
    {
        var zip = new ZipBytes();
        zip.Add("a.txt", "leaf");
        var sample = new ExtractRig(zip, mark: ExtractRig.Mark);
        var probe = new Faulty(sample.Disk, sample.Journal);
        Assert.Equal(ExtractOutcome.Complete, sample.Extract(sample.Engine(probe, probe))!.Outcome);
        var start = probe.Names.IndexOf("Open Read", probe.Names.IndexOf("CreateFile"));
        var index = point == "Read end" ? probe.Names.IndexOf("Read", probe.Names.IndexOf("CheckHandle", start))
            : probe.Names.IndexOf(point, start);
        Assert.InRange(index, start + 1, probe.Names.IndexOf("Rename") - 1);
        Check(Fault.Lost, Reason.ConnectionLost, 59);
        Check(Fault.DiskFull, Reason.DiskFull, 112);

        void Check(Fault fault, Reason reason, int code)
        {
            var rig = new ExtractRig(zip, mark: ExtractRig.Mark);
            var calls = new Faulty(rig.Disk, rig.Journal, index + 1, fault);
            var result = rig.Extract(rig.Engine(calls, calls))!;
            Assert.Equal((ExtractOutcome.Failed, reason, code), (result.Outcome, result.Reason, result.WindowsError));
            var failure = Assert.Single(result.Failures);
            Assert.True(failure.Verification);
            Assert.Equal(("a.txt", reason, code), (failure.Path, failure.Reason, failure.WindowsError));
            Assert.DoesNotContain("Rename", calls.Names);
            Assert.Empty(rig.Waits);
            Assert.Null(result.Location);
            Assert.DoesNotContain("Delete", calls.Names);
            Assert.Equal(rig.Made!.Path, result.Left);
            var made = Assert.Single(rig.Made.Children);
            Assert.Equal("leaf", rig.Disk.Text(made));
            Assert.Equal(ExtractRig.Mark, System.Text.Encoding.ASCII.GetString(made.Streams[ExtractRig.Stream]));
            Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
            Assert.Equal(0, rig.Disk.OpenHandles);
            rig.Kept();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothEmptyAndWrittenFilesAreFlushedBeforePlacement(bool marked)
    {
        var zip = new ZipBytes();
        zip.Add("a.txt", "leaf").DosDate = 0x5821;
        zip.Add("b.txt", "").DosDate = 0x5821;
        var rig = new ExtractRig(zip, mark: marked ? ExtractRig.Mark : null);
        var probe = new Faulty(rig.Disk, rig.Journal);
        Assert.Equal(ExtractOutcome.Complete, rig.Extract(rig.Engine(probe, probe))!.Outcome);
        Assert.Equal(["CreateFile", "SetBasic", "Flush", "CreateFile", "SetBasic", "Flush", "Rename"],
            probe.Names.Where(n => n is "CreateFile" or "SetBasic" or "Flush" or "Rename"));
        Assert.InRange(probe.Names.LastIndexOf("Write"), probe.Names.IndexOf("CreateFile") + 1,
            probe.Names.IndexOf("SetBasic") - 1);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();

        foreach (var index in new[] { probe.Names.IndexOf("Flush"), probe.Names.LastIndexOf("Flush") })
        {
            Assert.Equal("Stamp", probe.Names[index + 1]);
            var fresh = new ExtractRig(zip, mark: marked ? ExtractRig.Mark : null);
            var calls = new Faulty(fresh.Disk, fresh.Journal, index + 1, Fault.DiskFull);
            var result = fresh.Extract(fresh.Engine(calls, calls))!;
            Assert.Equal((ExtractOutcome.Failed, Reason.DiskFull, 112), (result.Outcome, result.Reason, result.WindowsError));
            Assert.Equal(fresh.Made!.Path, result.Left);
            Assert.Null(result.Location);
            Assert.DoesNotContain("Delete", calls.Names);
            var files = ExtractRig.Below(fresh.Made);
            Assert.Equal(index == probe.Names.IndexOf("Flush") ? 1 : 2, files.Count);
            Assert.Equal("leaf", fresh.Disk.Text(files["a.txt"]));
            if (files.Count == 2) Assert.Empty(files["b.txt"].Data);
            Assert.All(files.Values, file => Assert.Equal(marked, file.Streams.ContainsKey(ExtractRig.Stream)));
            Assert.DoesNotContain("Rename", calls.Names);
            Assert.Equal([JournalStep.Intended, JournalStep.Failed], fresh.Journal.Records.Select(r => r.Step));
            Assert.Equal(0, fresh.Disk.OpenHandles);
            fresh.Kept();
        }
    }

    [Theory]
    [InlineData("CreateFile")]
    [InlineData("Write")]
    public void PackingReportsCancellationFromTheFileSystem(string call)
    {
        var rig = PackRig.Tree();
        var calls = new Faulty(rig.Disk, rig.Journal) { CancelCall = name => name == call };
        var result = rig.Pack(rig.Engine(calls, calls)).Result;
        Assert.NotNull(result);
        Assert.Equal((PackOutcome.Cancelled, Reason.Cancelled, 1235), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Null(result.Item);
        Assert.Null(result.Location);
        Assert.DoesNotContain(calls.Names, name => name is "Delete" or "Rename");
        if (call == "CreateFile")
        {
            Assert.Null(result.Left);
            Assert.Empty(rig.Made);
        }
        else
        {
            var temp = Assert.Single(rig.Made);
            Assert.Equal(temp.Path, result.Left);
            Assert.Empty(temp.Data);
        }
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("CreateFolder")]
    [InlineData("Read")]
    [InlineData("Read again")]
    [InlineData("Write")]
    [InlineData("SetBasic")]
    [InlineData("Flush")]
    public void UnpackingReportsCancellationFromTheFileSystem(string call)
    {
        var zip = new ZipBytes();
        // Larger than the archive buffer. A small entry could be served from the directory read alone.
        zip.Add("a.txt", new string('a', 200_000)).DosDate = 0x5821;
        var rig = new ExtractRig(zip);
        var calls = new Faulty(rig.Disk, rig.Journal);
        calls.CancelCall = name => call == "Read again"
            ? name == "Read" && calls.Names.Contains("Write") && !calls.Names.Contains("Flush")
            : name == call && calls.Names.Contains("Journal Intended");
        var result = rig.Extract(rig.Engine(calls, calls));
        Assert.NotNull(result);
        Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled, 1235), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Null(result.Location);
        Assert.DoesNotContain(calls.Names, name => name is "Delete" or "Rename");
        if (call == "CreateFolder")
        {
            Assert.Null(result.Left);
            Assert.Null(rig.Made);
        }
        else
        {
            Assert.Equal(rig.Made!.Path, result.Left);
            if (call == "Read") Assert.Empty(rig.Made.Children);
            else
            {
                var file = Assert.Single(rig.Made.Children);
                Assert.Equal("a.txt", file.Name);
                if (call == "Read again")
                {
                    Assert.InRange(file.Data.Length, 1, 199_999);
                    Assert.Equal(new string('a', file.Data.Length), rig.Disk.Text(file));
                    Assert.DoesNotContain("Flush", calls.Names);
                }
                else Assert.Equal(call == "Write" ? "" : new string('a', 200_000), rig.Disk.Text(file));
            }
        }
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }
}

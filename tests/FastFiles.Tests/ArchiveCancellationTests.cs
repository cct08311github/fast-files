using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class ArchiveCancellationTests
{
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
        if (cancel)
        {
            Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled, 1235), (result.Outcome, result.Reason, result.WindowsError));
            Assert.Null(result.Left);
            Assert.Null(result.Location);
            Assert.Null(rig.Made);
            Assert.DoesNotContain("Rename", calls.Names);
        }
        else
        {
            Assert.Equal(ExtractOutcome.Complete, result.Outcome);
            Assert.Equal(rig.Made!.Path, result.Location);
            var made = Assert.Single(rig.Made.Children);
            Assert.Equal("leaf", rig.Disk.Text(made));
            Assert.Equal(ExtractRig.Mark, System.Text.Encoding.ASCII.GetString(made.Streams[ExtractRig.Stream]));
            Assert.Equal(2, calls.Names.Skip(calls.Names.IndexOf("CreateFile")).Count(c => c == "Open Read"));
            Assert.Equal(1, calls.Names.Count(c => c == "Rename"));
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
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
        Assert.Null(result.Left);
        Assert.Empty(rig.Made);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("CreateFolder")]
    [InlineData("Read")]
    [InlineData("Write")]
    public void UnpackingReportsCancellationFromTheFileSystem(string call)
    {
        var zip = new ZipBytes();
        // Larger than the archive buffer. A small entry could be served from the directory read alone.
        zip.Add("a.txt", new string('a', 200_000));
        var rig = new ExtractRig(zip);
        var calls = new Faulty(rig.Disk, rig.Journal);
        calls.CancelCall = name => name == call && calls.Names.Contains("Journal Intended");
        var result = rig.Extract(rig.Engine(calls, calls));
        Assert.NotNull(result);
        Assert.Equal((ExtractOutcome.Cancelled, Reason.Cancelled, 1235), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Null(result.Location);
        Assert.Null(result.Left);
        Assert.Null(rig.Made);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }
}

using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class ArchiveCancellationTests
{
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

using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class TrialTraceTests
{
    [Fact]
    public void OnlyReportValuesActuallyReceivedAndRecordEachOnce()
    {
        var markers = new List<string>();
        var trace = new TrialTrace("move", markers.Add);
        trace.Record(TrialField.Item, null);
        Assert.Empty(markers);
        trace.Record(TrialField.Item, 0);
        trace.Record(TrialField.Item, 0);
        trace.Record(TrialField.Finish, unchecked((int)0x80004004));
        Assert.Equal(["observe-move-Item-00000000", "observe-move-Finish-80004004"], markers);
        Assert.Equal("move Item 0x00000000", TrialTrace.Describe(markers[0] + ".ok"));
        Assert.Equal("move Finish 0x80004004", TrialTrace.Describe(markers[1] + ".ok"));
    }

    [Theory]
    [InlineData(0, "00000000")]
    [InlineData(5, "00000005")]
    [InlineData(-1, "FFFFFFFF")]
    public void ReportOnlyTheStationAccessResult(int error, string code)
    {
        var markers = new List<string>();
        new TrialTrace("candidate", markers.Add).Record(TrialField.StationRead, error);
        var marker = Assert.Single(markers);
        Assert.Equal("candidate StationRead 0x" + code, TrialTrace.Describe(marker + ".ok"));
    }

    [Fact]
    public void FailureIncludesOnlyTheStepAndCodeAndCannotBecomeSuccess()
    {
        var markers = new List<string>();
        var trace = new TrialTrace("cancel", markers.Add);
        Assert.Equal(3, trace.Check(() => 3));
        Assert.Empty(markers);
        var error = new IOException("untrusted diagnostic", 5);
        trace.Step = TrialStep.OpenFolder;
        Assert.Same(error, Assert.Throws<IOException>(() => trace.Check<int>(() => throw error)));
        Assert.Equal(["observe-cancel-FailedStep-00000002", "observe-cancel-Failure-00000005"], markers);
        var full = new TrialTrace("large", _ => throw new InvalidOperationException());
        Assert.Same(error, Assert.Throws<IOException>(() => full.Check<int>(() => throw error)));
    }

    [Theory]
    [InlineData(0, true, 0)]
    [InlineData(0, false, -1)]
    [InlineData(0, null, -2)]
    [InlineData(5, true, 5)]
    [InlineData(87, null, 87)]
    public void FolderChecksPreserveWindowsErrorsAndDistinguishMissingData(int error, bool? match, int expected) =>
        Assert.Equal(expected, TrialTrace.Result(error, match));

    [Fact]
    public void OnlyTheCurrentCompleteLocalMappingMayMatch()
    {
        const string device = @"\Device\HarddiskVolume314";
        const string root = device + @"\";
        Assert.True(TrialTrace.MatchesRoot(device + "\0old\0", root));
        Assert.False(TrialTrace.MatchesRoot("other\0" + device + "\0", root));
        Assert.False(TrialTrace.MatchesRoot(device, root));
        Assert.False(TrialTrace.MatchesRoot("\0", root));
        Assert.False(TrialTrace.MatchesRoot(device + "\0", device));
        Assert.False(TrialTrace.MatchesRoot(device + "\0", root + "folder"));
        Assert.False(TrialTrace.MatchesRoot("alias\0", @"alias\"));
        var names = new List<string>();
        var trace = new TrialTrace("candidate", names.Add);
        trace.Record(TrialField.DriveRead, 5);
        trace.Record(TrialField.VolumeRead, -1);
        Assert.Equal(["candidate DriveRead 0x00000005", "candidate VolumeRead 0xFFFFFFFF"],
            names.Select(name => TrialTrace.Describe(name + ".ok")).ToArray());
    }

    [Fact]
    public void MissingEvidenceIsDistinctFromBothPolicyValues()
    {
        var markers = new List<string>();
        var trace = new TrialTrace("candidate", markers.Add);
        trace.RejectedCandidate(null, false);
        trace.RejectedCandidate(true, null);
        Assert.Equal(["candidate Policy 0xFFFFFFFF", "candidate Raised 0x00000000",
            "candidate Policy 0x00000001", "candidate Raised 0xFFFFFFFF"],
            markers.Select(m => TrialTrace.Describe(m + ".ok")).ToArray());
    }

    [Theory]
    [InlineData("observe-other-Item-00000000.ok")]
    [InlineData("observe-move-Other-00000000.ok")]
    [InlineData("observe-move-0-00000000.ok")]
    [InlineData("observe-move-Item-123.ok")]
    [InlineData("observe-cancel-Item-ABCDZZZZ.ok")]
    [InlineData("observe-large-Item-00000000.ok\n")]
    [InlineData("observe-large-Item-FFFFFFFF.ok.bak")]
    [InlineData("observe-large-Item-00000000-extra.ok")]
    [InlineData("move-queued.ok")]
    public void NeverEchoAnUnknownFileName(string name) => Assert.Null(TrialTrace.Describe(name));

    [Fact]
    public void RejectUnexpectedFieldsBeforeWritingAnyMarkers()
    {
        var markers = new List<string>();
        Assert.Throws<ArgumentException>(() => new TrialTrace("other", markers.Add));
        var trace = new TrialTrace("large", markers.Add);
        Assert.Throws<ArgumentOutOfRangeException>(() => trace.Record((TrialField)99, 1));
        Assert.Empty(markers);
    }
}

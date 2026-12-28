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

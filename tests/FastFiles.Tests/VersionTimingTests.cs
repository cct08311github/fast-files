using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class VersionTimingTests
{
    [Fact]
    public void Grouping_time_is_for_the_whole_listing_and_does_not_report_names()
    {
        var entries = new[] { "amber_v1.txt", "amber_v2.txt", "meadow.docx", "meadow.pdf" }
            .Select(name => new FileEntry(name, 1, 1, FileAttributes.Normal)).ToArray();
        var listing = Listing.Create(entries, default);
        var result = VersionTiming.Measure(listing);
        Assert.Equal(1, result.Stacks);
        Assert.Equal(1, result.Suggestions);
        Assert.True(result.MedianBytes > 0);
        Assert.InRange(result.MedianMs, 0, result.P95Ms);
        Assert.InRange(result.P95Ms, result.MedianMs, result.MaximumMs);
        foreach (var entry in entries) Assert.DoesNotContain(entry.Name, result.ToString());
    }
}

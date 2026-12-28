using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class TrialWarningTextTests
{
    [Fact]
    public void OnlyAnExplicitCapacityWarningAboutThisSampleQualifies()
    {
        const string file = "part42.bin";
        Assert.True(TrialWarningText.AboutThisFile("Too big to recycle. Permanently delete?\npart42.bin", file));
        Assert.True(TrialWarningText.AboutThisFile("part42\nToo large for the Recycle Bin. Permanently delete?", file));
        Assert.False(TrialWarningText.AboutThisFile("Permanently delete?\npart42", file));
        Assert.False(TrialWarningText.AboutThisFile("Too big to recycle. Permanently delete?\nother", file));
        Assert.False(TrialWarningText.AboutThisFile("Too big to recycle. Permanently delete?\npart421.bin", file));
        Assert.False(TrialWarningText.AboutThisFile("Too big to recycle.\npart42", file));
        Assert.False(TrialWarningText.AboutThisFile("Permanently delete part42? Too large to recycle.", ""));
    }

    [Fact]
    public void OnlyAVisibleEnabledNegativeButtonOfTheTestProcessQualifies()
    {
        foreach (var caption in new[] { "No", "&No", "Cancel", "&Cancel" })
        {
            Assert.True(TrialWarningText.CanDecline(caption, true, true, true, true));
            Assert.False(TrialWarningText.CanDecline(caption, false, true, true, true));
            Assert.False(TrialWarningText.CanDecline(caption, true, false, true, true));
            Assert.False(TrialWarningText.CanDecline(caption, true, true, false, true));
            Assert.False(TrialWarningText.CanDecline(caption, true, true, true, false));
        }
        foreach (var caption in new[] { "Yes", "OK", "", "No to all", "Cancel and delete", "&Yes", "Delete" })
            Assert.False(TrialWarningText.CanDecline(caption, true, true, true, true));
    }
}

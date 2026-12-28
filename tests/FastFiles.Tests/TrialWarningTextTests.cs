using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class TrialWarningTextTests
{
    private const string Warning = "Too large for the Recycle Bin. Permanently delete?";
    private const string Leaf = "sample.bin";
    private static readonly TrialControl Label = new(Leaf, true, true, false, null);
    private static readonly TrialControl No = new("No", true, true, true, true);

    [Fact]
    public void ACompleteFreshViewContainsOneEligibleButton()
    {
        Assert.Equal(2, TrialWarningText.Button(Warning, Leaf, [Label, No with { Caption = "Yes" }, No]));
        Assert.Equal(1, TrialWarningText.Button("", Leaf, [Label, No, Label with { Caption = Warning }]));
        Assert.Equal(1, TrialWarningText.Button(Warning, Leaf, [Label, No, No with { Visible = false }]));
        Assert.Equal(1, TrialWarningText.Button(Warning, Leaf, [Label, No, No with { Enabled = false }]));
        Assert.Equal(-1, TrialWarningText.Button(Warning, Leaf, [Label, No, No with { Caption = "&Cancel" }]));
        Assert.Equal(-1, TrialWarningText.Button(Warning, Leaf, [Label with { Visible = false }, No]));
        Assert.Equal(-1, TrialWarningText.Button("Permanently delete?", Leaf, [Label, No]));
        Assert.Equal(-1, TrialWarningText.Button(Warning, Leaf, [Label, No with { IsButton = false }]));
    }

    [Fact]
    public void MissingOrAmbiguousObservationsBlockAnOtherwiseValidView()
    {
        Assert.Equal(-1, TrialWarningText.Button(null, Leaf, [Label, No, Label with { Caption = Warning }]));
        foreach (var extra in new[]
        {
            No with { Own = false }, No with { Visible = null }, No with { IsButton = null },
            No with { Enabled = null }, No with { Caption = null }, No with { Caption = new string('n', 1025) },
        })
            Assert.Equal(-1, TrialWarningText.Button(Warning, Leaf, [Label, No, extra]));
        Assert.Equal(-1, TrialWarningText.Button(Warning, Leaf,
            [Label, No, .. Enumerable.Repeat(Label with { Caption = "" }, 127)]));
    }

    [Fact]
    public void DistinguishAReadFailureFromAnObservedRejection()
    {
        var other = No with { Caption = "Cancel" };
        Assert.Equal(-1, TrialWarningText.Button(Warning, Leaf, [Label, No, other], out var two));
        Assert.Equal(TrialChoice.Ambiguous, two);
        Assert.Equal(-1, TrialWarningText.Button("Continue?", Leaf, [Label, No], out var unrelated));
        Assert.Equal(TrialChoice.Unrelated, unrelated);
        Assert.Equal(-1, TrialWarningText.Button(Warning, Leaf, [Label, No, other, No with { Visible = null }],
            out var incomplete));
        Assert.Equal(TrialChoice.Incomplete, incomplete);
        Assert.Equal(-1, TrialWarningText.Button(Warning, Leaf, [Label], out var noButton));
        Assert.Equal(TrialChoice.NoButton, noButton);
        Assert.Equal(1, TrialWarningText.Button(Warning, Leaf, [Label, No], out var matched));
        Assert.Equal(TrialChoice.Matched, matched);
    }

    [Fact]
    public void ASecondViewMustIdentifyTheSameWindowButtonAndCaption()
    {
        Assert.True(TrialWarningText.SameChoice("No", "No", true, true));
        Assert.True(TrialWarningText.SameChoice("&Cancel", "&Cancel", true, true));
        Assert.False(TrialWarningText.SameChoice("No", "Cancel", true, true));
        Assert.False(TrialWarningText.SameChoice("Yes", "Yes", true, true));
        foreach (var mismatch in new bool?[] { false, null })
        {
            Assert.False(TrialWarningText.SameChoice("No", "No", mismatch, true));
            Assert.False(TrialWarningText.SameChoice("No", "No", true, mismatch));
        }
    }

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

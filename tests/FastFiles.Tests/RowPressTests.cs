using FastFiles.App;
using FastFiles.Core.Archives;
using FastFiles.Tests.Archives;
using Xunit;

namespace FastFiles.Tests;

public sealed class RowPressTests
{
    private sealed record Row(string Name);

    [Fact]
    public void APressOnOneZipEntryCannotCheckAnotherAtTheSameIndexAfterSorting()
    {
        var archive = new ZipBytes();
        archive.Add("a.txt", "a");
        archive.Add("b.txt", "longer");
        var view = new ZipView(ZipViewTests.Contents(archive));
        var press = new RowPress<ZipNode>();
        var reviewed = view.Rows[0];
        press.PointerDown(reviewed);
        view.Sort(ZipSort.Size, true);
        Assert.NotSame(reviewed, view.Rows[0]);
        if (press.Matches(view.Rows[0])) view.Toggle(view.Rows[0]);
        Assert.False(view.HasChecks);
        press.PointerLost();
        Assert.True(press.Matches(view.Rows[0]));
        Assert.Equal(ZipChecking.Done, view.Toggle(view.Rows[0]));
        Assert.Same(view.Rows[0], Assert.Single(view.Selected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheReviewedObjectCanBeChosenUntilThePressEnds(bool keyboard)
    {
        var a = new Row("same");
        var replacement = new Row("same");
        var press = new RowPress<Row>();
        Assert.True(press.Matches(a));
        Assert.False(press.Matches(null));
        if (keyboard) press.SpaceDown(a);
        else press.PointerDown(a);
        Assert.True(press.Matches(a));
        Assert.False(press.Matches(replacement));
        Assert.False(press.Matches(null));
        if (keyboard)
        {
            press.SpaceDown(replacement); // Key repeat.
            Assert.False(press.Matches(replacement));
            press.SpaceEnded();
        }
        else press.PointerLost();
        Assert.True(press.Matches(replacement)); // An independent accessibility invocation.
    }

    [Fact]
    public void CancellingOneInputDoesNotReleaseTheOtherOrASecondButton()
    {
        var a = new Row("one");
        var b = new Row("two");
        var first = new RowPress<Row>();
        var second = new RowPress<Row>();
        first.PointerDown(a);
        first.SpaceDown(b);
        second.PointerDown(b);
        Assert.False(first.Matches(a));
        Assert.False(first.Matches(b));
        first.PointerLost();
        Assert.False(first.Matches(a));
        Assert.True(first.Matches(b));
        first.SpaceEnded();
        Assert.True(first.Matches(a));
        Assert.False(second.Matches(a));
        second.SpaceEnded();
        Assert.False(second.Matches(a));
        second.PointerLost();
        Assert.True(second.Matches(a));
    }

    [Fact]
    public void APressWithoutARowDoesNotChooseTheNextOne()
    {
        var press = new RowPress<Row>();
        var later = new Row("later");
        press.PointerDown(null);
        Assert.False(press.Matches(later));
        press.PointerLost();
        press.SpaceDown(null);
        Assert.False(press.Matches(later));
        press.SpaceEnded();
        Assert.True(press.Matches(later));
    }
}

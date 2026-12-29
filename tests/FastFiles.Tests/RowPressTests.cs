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
        press.PointerDown(reviewed, 1);
        view.Sort(ZipSort.Size, true);
        Assert.NotSame(reviewed, view.Rows[0]);
        if (press.Matches(view.Rows[0])) view.Toggle(view.Rows[0]);
        Assert.False(view.HasChecks);
        press.PointerEnded(1);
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
        else press.PointerDown(a, 1);
        Assert.True(press.Matches(a));
        Assert.False(press.Matches(replacement));
        Assert.False(press.Matches(null));
        if (keyboard)
        {
            press.SpaceDown(replacement); // Key repeat.
            Assert.False(press.Matches(replacement));
            press.SpaceEnded();
        }
        else press.PointerEnded(1);
        Assert.True(press.Matches(replacement)); // An independent accessibility invocation.
    }

    [Fact]
    public void CancellingOneInputDoesNotReleaseTheOtherOrASecondButton()
    {
        var a = new Row("one");
        var b = new Row("two");
        var first = new RowPress<Row>();
        var second = new RowPress<Row>();
        first.PointerDown(a, 1);
        first.SpaceDown(b);
        second.PointerDown(b, 1);
        Assert.False(first.Matches(a));
        Assert.False(first.Matches(b));
        first.PointerEnded(1);
        Assert.False(first.Matches(a));
        Assert.True(first.Matches(b));
        first.SpaceEnded();
        Assert.True(first.Matches(a));
        Assert.False(second.Matches(a));
        second.SpaceEnded();
        Assert.False(second.Matches(a));
        second.PointerEnded(1);
        Assert.True(second.Matches(a));
    }

    [Fact]
    public void AnotherPointersReleaseCannotClearTheOriginalPress()
    {
        var first = new Row("first");
        var next = new Row("next");
        var press = new RowPress<Row>();
        press.PointerDown(first, 1);
        press.PointerDown(next, 2);
        press.PointerEnded(2);
        Assert.True(press.Matches(first));
        Assert.False(press.Matches(next));
        press.PointerEnded(1);
        Assert.True(press.Matches(next));
        press.PointerDown(next, 2);
        press.PointerEnded(1); // A late loss of capture after the original release.
        Assert.False(press.Matches(first));
    }

    [Fact]
    public void APressWithoutARowDoesNotChooseTheNextOne()
    {
        var press = new RowPress<Row>();
        var later = new Row("later");
        press.PointerDown(null, 1);
        Assert.False(press.Matches(later));
        press.PointerEnded(1);
        press.SpaceDown(null);
        Assert.False(press.Matches(later));
        press.SpaceEnded();
        Assert.True(press.Matches(later));
    }
}

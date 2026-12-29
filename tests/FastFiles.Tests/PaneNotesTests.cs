using FastFiles.App;
using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public sealed class PaneNotesTests
{
    private static readonly Choice Picked = new([new("a", 0, 0, default), new("b", 0, 0, default)], 3);
    private const string Hidden = "另有 3 個已選取但沒有顯示，這次沒有包含。";

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    public void APartialOfferExplainsBothCountsBeforeAndAfterAFailure(bool menu, int included)
    {
        var updates = new List<string?>();
        PaneNotes pane = null!;
        pane = new PaneNotes(() => updates.Add(pane.Text));
        var message = pane.Begin(Picked);
        Assert.Equal(Hidden, Assert.Single(updates));
        if (menu) message.Menu(included);
        else message.Drag(included);
        var extra = included == 2 ? "" : menu
            ? $"有 {2 - included} 個項目的名稱會被 Windows 當成另一個檔案，沒有放進右鍵選單。"
            : $"有 {2 - included} 個項目的名稱不能交給其他程式，沒有放進拖曳。";
        Assert.Equal(Hidden + extra, updates[^1]);
        message.Finish("未完成。");
        Assert.Equal("未完成。" + Hidden + extra, updates[^1]);
        var count = updates.Count;
        message.Finish(null);
        message.Copied();
        Assert.Equal(count, updates.Count);
    }

    [Fact]
    public void ReusingTheSameTextDoesNotGiveAnEarlierCommandBackItsTurn()
    {
        var pane = new PaneNotes(() => { });
        var menu = pane.Begin(Picked);
        var copy = pane.Begin(Picked);
        menu.Menu(0);
        menu.Finish("選單已關閉。");
        Assert.Equal(Hidden, pane.Text);
        copy.Copied();
        Assert.Equal("已複製 2 個名稱到剪貼簿。" + Hidden, pane.Text);

        var drag = pane.Begin(Picked);
        pane.Set(Hidden);
        drag.Drag(1);
        drag.Finish("無法拖曳這些項目。");
        Assert.Equal(Hidden, pane.Text);
    }

    [Fact]
    public void DismissalInvalidatesEvenANullNoticeAndLeavesTheOtherPaneAlone()
    {
        var a = new PaneNotes(() => { });
        var b = new PaneNotes(() => { });
        var first = a.Begin(Picked with { Hidden = 0 });
        var second = b.Begin(Picked);
        Assert.Null(a.Text);
        a.Set(null);
        first.Copied();
        Assert.Null(a.Text);
        second.Finish("剪貼簿正被其他程式使用，請再試一次。");
        Assert.Equal("剪貼簿正被其他程式使用，請再試一次。" + Hidden, b.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("已複製。")]
    public void DismissingADragInvalidatesItsLateFailureWithOrWithoutANewerMessage(string? newer)
    {
        var pane = new PaneNotes(() => { });
        var old = pane.Begin(Picked);
        old.Drag(1);
        Assert.Equal(Hidden + "有 1 個項目的名稱不能交給其他程式，沒有放進拖曳。", pane.Text);
        pane.Set(null);
        old.Drag(0);
        Assert.Null(pane.Text);
        if (newer is not null) pane.Set(newer);
        old.Finish("無法拖曳這些項目。");
        Assert.Equal(newer, pane.Text);
    }

    [Fact]
    public void EmptyChoiceAndAMenuWithoutExclusionsHaveDifferentResults()
    {
        var pane = new PaneNotes(() => { });
        pane.Begin(new([], 2));
        Assert.Equal("另有 2 個已選取但沒有顯示，畫面上沒有已選取的項目。", pane.Text);
        var menu = pane.Begin(Picked with { Hidden = 0 });
        menu.Menu(2);
        menu.Finish(null);
        Assert.Null(pane.Text);
        menu = pane.Begin(Picked with { Hidden = 0 });
        menu.Menu(1);
        menu.Finish(null);
        Assert.Equal("有 1 個項目的名稱會被 Windows 當成另一個檔案，沒有放進右鍵選單。", pane.Text);
    }
}

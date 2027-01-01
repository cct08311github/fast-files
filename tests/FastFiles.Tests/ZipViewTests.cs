using System.Diagnostics;
using System.Runtime.InteropServices;
using FastFiles.App;
using FastFiles.Core.Archives;
using FastFiles.Tests.Archives;
using Xunit;

namespace FastFiles.Tests;

public sealed class ZipViewTests
{
    internal static ZipContents Contents(ZipBytes zip)
    {
        var reader = ZipReader.Open(new MemoryStream(zip.Build()), TimeZoneInfo.Utc, default);
        return ZipContents.Build(reader, ZipNames.For(reader.Entries, ZipNameCoding.Automatic, 437), default);
    }

    private static ZipView Sample()
    {
        var zip = new ZipBytes();
        zip.Add("b.txt", "123");
        zip.Add("a10.txt", "1");
        zip.Add("a2.txt", "12345");
        zip.Add("dir/one.txt", "11");
        zip.Add("dir/sub/two.txt", "222");
        zip.Add("dir/locked.txt", "x").Flags |= 1;
        zip.Add("zdir/z.txt", "z");
        return new ZipView(Contents(zip));
    }

    private static string[] Names(IEnumerable<ZipNode> nodes) => [.. nodes.Select(node => node.Name)];
    private static ZipNode At(ZipView view, string name) => view.Rows.Single(node => node.Name == name);

    [Fact]
    public void CheckedTotalsSurviveDisplayChangesAndAreReplacedOnlyWhenChecksChange()
    {
        var view = Sample();
        var dir = At(view, "dir");
        Assert.True(view.Enter(dir));
        var one = At(view, "one.txt");
        var locked = At(view, "locked.txt");
        Assert.Equal(ZipChecking.Done, view.Toggle(one));
        Assert.Equal((1L, 2L), view.SelectedTotals);
        // The real tree is fixed. A sentinel on this private fixture reveals even a single extra traversal.
        one.Size = 1000;
        view.Filter = "one.txt";
        Assert.Same(one, Assert.Single(view.Rows));
        Assert.Equal(ZipChecking.Done, view.CheckAllShown());
        Assert.Equal((1L, 2L), view.SelectedTotals);
        one.Size = 2;
        Assert.True(view.Up());
        Assert.Equal(ZipChecking.Done, view.Toggle(dir));
        Assert.Equal((2L, 5L), view.SelectedTotals);

        one.Size = 1000;
        view.Filter = "missing";
        Assert.Empty(view.Rows);
        Assert.True(view.HasHiddenChecks);
        Assert.Equal((2L, 5L), view.SelectedTotals);
        view.Filter = "";
        view.Sort(ZipSort.Size, true);
        Assert.Contains(dir, view.Rows);
        Assert.True(view.Enter(dir));
        Assert.Equal(ZipChecking.NotAllowed, view.Toggle(locked));
        Assert.Equal(ZipChecking.AncestorChecked, view.Toggle(one));
        Assert.Equal(ZipChecking.AncestorChecked, view.CheckAllShown());
        Assert.Equal((2L, 5L), view.SelectedTotals);
        Assert.True(view.Up());
        one.Size = 2;

        Assert.Equal(ZipChecking.Done, view.Toggle(dir));
        Assert.Equal((0L, 0L), view.SelectedTotals);
        Assert.True(view.Enter(dir));
        Assert.Equal(ZipChecking.Done, view.Toggle(one));
        Assert.Equal((1L, 2L), view.SelectedTotals);
        Assert.True(view.Up());
        Assert.Equal(ZipChecking.Done, view.CheckAllShown());
        Assert.Equal((6L, 15L), view.SelectedTotals);
        Assert.Equal(ZipChecking.Done, view.Toggle(dir));
        Assert.Equal((4L, 10L), view.SelectedTotals);
        view.ClearChecks();
        Assert.Equal((0L, 0L), view.SelectedTotals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RebuildingTheSameReaderKeepsTheDestinationButClearsChecks(bool toOther)
    {
        var zip = new ZipBytes();
        zip.Add([0xA4, 0xA4, .. ".txt"u8], [1]).Flags = 0;
        using var bytes = new MemoryStream(zip.Build());
        var reader = ZipReader.Open(bytes, TimeZoneInfo.Utc, default);
        var (first, problem) = ZipView.Read(reader, ZipNameCoding.Gbk, toOther, default);
        Assert.Null(problem);
        Assert.NotNull(first);
        Assert.Equal(toOther, first.ToOther);
        Assert.True(first.OfferCoding);
        Assert.Equal(ZipChecking.Done, first.Toggle(At(first, "い.txt")));
        Assert.True(first.HasChecks);
        Assert.Equal((1L, 1L), first.SelectedTotals);
        first.Filter = "absent";
        Assert.True(first.HasHiddenChecks);
        var (next, error) = first.ChangeCoding(reader, ZipNameCoding.Big5, default);
        Assert.Null(error);
        Assert.NotNull(next);
        Assert.True(next.OfferCoding);
        Assert.Equal(toOther, next.ToOther);
        Assert.False(next.HasChecks);
        Assert.Equal((0L, 0L), next.SelectedTotals);
        Assert.False(next.HasHiddenChecks);
        Assert.Equal(ZipNameCoding.Big5, next.Used);
        Assert.Equal(ZipNameCoding.Big5, next.Wanted);
        Assert.Equal("中.txt", Assert.Single(next.Rows).Name);
    }

    [Theory]
    [InlineData("plain.txt", false, false)]
    [InlineData("plain.txt", true, false)]
    [InlineData("報表.txt", true, false)]
    [InlineData("報表.txt", false, true)]
    public void OnlyUnlabelledNonAsciiNamesNeedTheCodingChoice(string name, bool tagged, bool expected)
    {
        var zip = new ZipBytes();
        zip.Add("folder/a.txt").Flags = 0;
        zip.Add(name).Flags = tagged ? (ushort)0x800 : (ushort)0;
        using var bytes = new MemoryStream(zip.Build());
        var reader = ZipReader.Open(bytes, TimeZoneInfo.Utc, default);
        var (view, problem) = ZipView.Read(reader, ZipNameCoding.Automatic, true, default);
        Assert.Null(problem);
        Assert.NotNull(view);
        Assert.Equal(expected, view.OfferCoding);
        Assert.True(ZipView.Read(reader, ZipNameCoding.Utf8, true, default).View?.OfferCoding);
    }

    [Fact]
    public void ARefusedUnlabelledNameStillOffersAChoiceAndConflictsAreNotCounted()
    {
        var zip = new ZipBytes();
        zip.Add("kept/");
        zip.Add("kept/");
        zip.Add("kept/ok.txt", "ok");
        zip.Add("same.txt");
        zip.Add("SAME.txt");
        zip.Add("collision");
        zip.Add("collision/below.txt", "no");
        zip.Add([.. "../"u8, 0x82], []).Flags = 0;
        using var stream = new MemoryStream(zip.Build());
        var reader = ZipReader.Open(stream, TimeZoneInfo.Utc, default);
        foreach (var coding in new[] { ZipNameCoding.Automatic, ZipNameCoding.Utf8 })
        {
            var (view, error) = ZipView.Read(reader, coding, true, default);
            Assert.Null(error);
            Assert.NotNull(view);
            Assert.True(view.OfferCoding);
            Assert.Equal(7, view.LeftOut);
            Assert.Equal(2, view.Contents.LeftOut.Count(item => item.Name == "kept/" && item.Why == ZipRefusal.SameName));
            Assert.Equal(1, view.Files);
            Assert.Equal(2, view.Bytes);
            Assert.Equal(ZipChecking.Done, view.CheckAllShown());
            Assert.Equal((view.Files, view.Bytes), view.SelectedTotals);
            Assert.Equal("kept", Assert.Single(view.Selected).Name);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusedCodingKeepsThePreviousTreeSelectionAndPlace(bool toOther)
    {
        var zip = new ZipBytes();
        zip.Add("dir/one.txt", "first");
        zip.Add("dir/two.txt", "second");
        // This name cannot be read as UTF-8. Decoding it as Big5 reveals one level too many.
        var deep = string.Concat(Enumerable.Repeat("d/", ZipContents.MostDepth));
        zip.Add([.. System.Text.Encoding.ASCII.GetBytes(deep), 0xA4, 0xA4], [1]).Flags = 0;
        using var stream = new MemoryStream(zip.Build());
        var reader = ZipReader.Open(stream, TimeZoneInfo.Utc, default);
        var (first, error) = ZipView.Read(reader, ZipNameCoding.Utf8, toOther, default);
        Assert.Null(error);
        Assert.NotNull(first);
        Assert.Equal(toOther, first.ToOther);
        Assert.Equal(1, first.LeftOut);
        Assert.True(first.Enter(At(first, "dir")));
        first.Sort(ZipSort.Size, true);
        var chosen = At(first, "one.txt");
        Assert.Equal(ZipChecking.Done, first.Toggle(chosen));
        first.Filter = "two";
        first.Cursor = At(first, "two.txt");
        var (kept, warning) = first.ChangeCoding(reader, ZipNameCoding.Big5, default);
        Assert.Same(first, kept);
        Assert.Equal("無法改用 Big5。" + ZipText.Problem(ZipProblem.TooDeep) + "已保留原本的編碼和勾選。", warning);
        Assert.Equal(ZipNameCoding.Utf8, kept.Wanted);
        Assert.Equal(toOther, kept.ToOther);
        Assert.True(kept.HasHiddenChecks);
        Assert.Same(chosen, Assert.Single(kept.Selected));
        Assert.Equal("dir", kept.Folder.Name);
        Assert.Equal("two", kept.Filter);
        Assert.Equal("two.txt", kept.Cursor!.Name);
        Assert.Equal(ZipSort.Size, kept.Order);
        Assert.True(kept.Descending);
        Assert.Throws<OperationCanceledException>(() => first.ChangeCoding(reader, ZipNameCoding.Big5, new(true)));
    }

    [Fact]
    public void ATreeOverTheLimitGivesTheSpecificProblemAndCancellationStillPropagates()
    {
        var zip = new ZipBytes();
        zip.Add(string.Concat(Enumerable.Repeat("d/", ZipContents.MostDepth)) + "x");
        using var bytes = new MemoryStream(zip.Build());
        var reader = ZipReader.Open(bytes, TimeZoneInfo.Utc, default);
        var (view, error) = ZipView.Read(reader, ZipNameCoding.Automatic, true, default);
        Assert.Null(view);
        Assert.Equal(ZipText.Problem(ZipProblem.TooDeep), error);
        Assert.Throws<OperationCanceledException>(() => ZipView.Read(reader, ZipNameCoding.Big5, true, new(true)));
    }

    [Fact]
    public void FoldersComeFirstInEveryOrder()
    {
        var view = Sample();
        Assert.Equal(["dir", "zdir", "a2.txt", "a10.txt", "b.txt"], Names(view.Rows));
        view.Sort(ZipSort.Name, descending: true);
        Assert.Equal(["zdir", "dir", "b.txt", "a10.txt", "a2.txt"], Names(view.Rows));
        view.Sort(ZipSort.Size, descending: false);
        Assert.Equal(["zdir", "dir", "a10.txt", "b.txt", "a2.txt"], Names(view.Rows));
        view.Sort(ZipSort.Size, descending: true);
        Assert.Equal(["dir", "zdir", "a2.txt", "b.txt", "a10.txt"], Names(view.Rows));
        view.Sort(ZipSort.Time, descending: false);
        Assert.Equal(["dir", "zdir", "a2.txt", "a10.txt", "b.txt"], Names(view.Rows));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.Sort((ZipSort)99, false));
    }

    [Fact]
    public void SortingAndReturningReuseTheOriginalNameOrderWithoutMutatingAnEarlierList()
    {
        var view = Sample();
        var names = view.Rows;
        var original = names.ToArray();
        var dir = At(view, "dir");
        view.Cursor = dir;
        Assert.Equal(ZipChecking.Done, view.Toggle(dir));
        view.Filter = "dir";
        view.Sort(ZipSort.Size, true);
        Assert.Equal(["dir", "zdir"], Names(view.Rows));
        Assert.Same(dir, view.Cursor);
        Assert.True(view.Enter(dir));
        Assert.Equal(["sub", "one.txt", "locked.txt"], Names(view.Rows));
        Assert.True(view.Up());
        Assert.Same(dir, view.Cursor);
        Assert.Equal(ZipMark.Checked, view.MarkOf(dir));
        view.Sort(ZipSort.Name, false);
        Assert.Equal(original, names);
        Assert.Same(names, view.Rows);
        Assert.Same(dir, Assert.Single(view.Selected));
    }

    [Theory]
    [InlineData((int)ZipSort.Name, false, "1,3,0,2,4")]
    [InlineData((int)ZipSort.Name, true, "4,0,2,1,3")]
    [InlineData((int)ZipSort.Size, false, "1,3,0,4,2")]
    [InlineData((int)ZipSort.Size, true, "2,4,0,1,3")]
    [InlineData((int)ZipSort.Time, false, "1,3,4,0,2")]
    [InlineData((int)ZipSort.Time, true, "0,2,4,1,3")]
    public void TheLastTieIsAlwaysTheOriginalPosition(int column, bool descending, string indices)
    {
        var zip = new ZipBytes();
        const ushort day = 44 << 9 | 5 << 5 | 6;
        zip.Add("x10", "aa").DosDate = day + 1;
        zip.Add("x2", "a").DosDate = day;
        zip.Add("x10", "aaa").DosDate = day + 1;
        zip.Add("x2", "a").DosDate = day;
        zip.Add("x20", "aa").DosDate = day;
        var view = new ZipView(Contents(zip));
        view.Sort((ZipSort)column, descending);
        Assert.Equal(indices, string.Join(',', view.Rows.Select(n => n.Entry!.Index)));
        Assert.Single(view.Rows, n => n.CanExtract);
        Assert.Equal(4, view.LeftOut);
    }

    [Fact]
    public void GoingUpReturnsToTheFolderThatWasLeftAndTheFilterIsOfOneFolder()
    {
        var view = Sample();
        Assert.False(view.Up());
        Assert.False(view.Enter(At(view, "b.txt")));
        view.Filter = "DIR";
        Assert.Equal(["dir", "zdir"], Names(view.Rows));
        var dir = At(view, "dir");
        Assert.True(view.Enter(dir));
        Assert.False(view.Enter(dir));
        Assert.Equal("", view.Filter);
        Assert.Equal("dir", view.Path);
        Assert.Equal(["sub", "locked.txt", "one.txt"], Names(view.Rows));
        Assert.True(view.Enter(At(view, "sub")));
        Assert.Equal(@"dir\sub", view.Path);
        view.Filter = "nothing";
        Assert.Empty(view.Rows);
        Assert.True(view.Up());
        Assert.Equal("", view.Filter);
        Assert.Equal("sub", view.Cursor!.Name);
        Assert.True(view.Up());
        Assert.Same(dir, view.Cursor);
        Assert.Equal("", view.Path);
    }

    [Fact]
    public void ACheckedFolderStandsForAllBelowIt()
    {
        var view = Sample();
        var dir = At(view, "dir");
        view.Enter(dir);
        var sub = At(view, "sub");
        view.Enter(sub);
        Assert.Equal(ZipChecking.Done, view.Toggle(At(view, "two.txt")));
        view.Up();
        view.Up();
        Assert.Equal(ZipMark.Partial, view.MarkOf(dir));
        Assert.Equal(ZipMark.Partial, view.MarkOf(sub));
        Assert.Equal(ZipChecking.Done, view.Toggle(dir));
        // The checks below it are gone, so that nothing is taken twice.
        Assert.Same(dir, Assert.Single(view.Selected));
        Assert.Equal((2L, 5L), view.SelectedTotals);
        Assert.Equal(ZipMark.Checked, view.MarkOf(dir));
        Assert.Equal(ZipMark.Covered, view.MarkOf(sub));
        view.Enter(dir);
        var one = At(view, "one.txt");
        Assert.Equal(ZipMark.Covered, view.MarkOf(one));
        Assert.True(view.ChildrenCovered);
        Assert.Contains("上層勾選", ZipText.Row(one, view.MarkOf(one), n => n.ToString()));
        Assert.Equal(ZipChecking.AncestorChecked, view.Toggle(one));
        Assert.Equal(ZipChecking.AncestorChecked, view.CheckAllShown());
        Assert.Same(dir, Assert.Single(view.Selected));
        view.Enter(sub);
        Assert.True(view.ChildrenCovered);
        view.Up();
        view.Up();
        Assert.False(view.ChildrenCovered);
        Assert.Equal(ZipChecking.Done, view.Toggle(dir));
        Assert.False(view.HasChecks);
        Assert.Equal(ZipMark.None, view.MarkOf(sub));
        view.Toggle(dir);
        view.Enter(dir);
        view.ClearChecks();
        Assert.False(view.ChildrenCovered);
        Assert.Equal(ZipChecking.Done, view.CheckAllShown());
    }

    [Fact]
    public void WhatCannotBeUnpackedCannotBeCheckedAndSaysWhy()
    {
        var view = Sample();
        Assert.Equal(5 + 1, view.Files);
        Assert.Equal(1, view.LeftOut);
        view.Enter(At(view, "dir"));
        var locked = At(view, "locked.txt");
        Assert.Equal(ZipMark.Refused, view.MarkOf(locked));
        Assert.Equal(ZipChecking.NotAllowed, view.Toggle(locked));
        Assert.Contains("有密碼", ZipText.Detail(locked));
        Assert.Equal(ZipChecking.Done, view.CheckAllShown());
        Assert.Equal(["one.txt", "sub"], view.Selected.Select(node => node.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CheckingAllShownTakesOnlyTheFilteredRowsAndReplacesWhatIsBelowThem()
    {
        var view = Sample();
        view.Enter(At(view, "dir"));
        view.Enter(At(view, "sub"));
        view.Toggle(At(view, "two.txt"));
        view.Up();
        view.Up();
        view.Filter = "dir";
        Assert.Equal(ZipChecking.Done, view.CheckAllShown());
        Assert.Equal(["dir", "zdir"], view.Selected.Select(node => node.Name).Order(StringComparer.Ordinal));
        view.Filter = "nothing";
        Assert.Equal(ZipChecking.NotAllowed, view.CheckAllShown());
        view.ClearChecks();
        Assert.Empty(view.Selected);
        view.Filter = "";
        Assert.Equal(ZipMark.None, view.MarkOf(At(view, "dir")));
    }

    [Fact]
    public void OnlyTheExplicitlyCheckedRowsMustBeVisible()
    {
        var view = Sample();
        var dir = At(view, "dir");
        Assert.False(view.HasHiddenChecks);
        Assert.True(view.Enter(dir));
        Assert.Equal(ZipChecking.Done, view.Toggle(At(view, "one.txt")));
        Assert.False(view.HasHiddenChecks);
        Assert.True(view.Up());
        Assert.Equal(ZipMark.Partial, view.MarkOf(dir));
        Assert.True(view.HasHiddenChecks);
        Assert.Equal(ZipChecking.Done, view.Toggle(dir));
        Assert.False(view.HasHiddenChecks);
        Assert.Equal(ZipChecking.Done, view.Toggle(At(view, "a2.txt")));
        view.Sort(ZipSort.Time, true);
        Assert.False(view.HasHiddenChecks);
        view.Filter = "DIR";
        Assert.True(view.HasHiddenChecks);
        view.Filter = "";
        Assert.False(view.HasHiddenChecks);
        Assert.True(view.Enter(dir));
        Assert.True(view.HasHiddenChecks);
        view.ClearChecks();
        Assert.False(view.HasHiddenChecks);
        var one = At(view, "one.txt");
        Assert.Equal(ZipChecking.Done, view.Toggle(one));
        view.Filter = "missing";
        Assert.True(view.HasHiddenChecks);
        Assert.Same(one, Assert.Single(view.Selected));
    }

    [Fact]
    public void AnArchiveWithNothingToHandleSaysSo()
    {
        var zip = new ZipBytes();
        zip.Add("a.txt", "x").Flags |= 1;
        Assert.False(new ZipView(Contents(zip)).CanUnpack);
        Assert.False(new ZipView(Contents(new ZipBytes())).CanUnpack);
        Assert.True(Sample().CanUnpack);
    }
}

[CollectionDefinition(nameof(ZipViewSpeed), DisableParallelization = true)]
public sealed class ZipViewSpeed;

[Collection(nameof(ZipViewSpeed))]
public sealed class ZipViewSpeedTests(ITestOutputHelper output)
{
    // Warm the JIT on unrelated rows. The measured tree still has no cached order when first entered.
    private static void WarmUp()
    {
        var zip = new ZipBytes();
        for (var i = 0; i < 64; i++) zip.Add($"d/報告_{i}.txt", new string('a', i % 7));
        var view = new ZipView(ZipViewTests.Contents(zip));
        var folder = Assert.Single(view.Rows);
        view.Enter(folder);
        foreach (var order in Enum.GetValues<ZipSort>())
            foreach (var descending in (bool[])[false, true])
            {
                view.Sort(order, descending);
                _ = view.Rows;
            }
        view.Filter = "1";
        view.CheckAllShown();
        _ = view.SelectedTotals;
        view.Up();
        _ = view.HasHiddenChecks;
        view.Toggle(folder);
    }

    private void CheckTime(string step, Stopwatch clock)
    {
        var measured = $"{step}: {clock.Elapsed.TotalMilliseconds:F3} ms";
        output.WriteLine(measured);
        Assert.True(clock.ElapsedMilliseconds < 500,
            $"{measured}, expected < 500 ms for {ZipReader.MostEntries} entries " +
            $"({RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.FrameworkDescription}).");
    }

    [Fact]
    public void NumericColumnsOrderDifferentValuesAndKeepTheNameOrderOfTies()
    {
        WarmUp();
        var zip = new ZipBytes();
        for (var i = 0; i < ZipReader.MostEntries; i++)
        {
            var item = zip.Add($"{i * 7919 % ZipReader.MostEntries}.txt", new string('a', i % 11));
            item.DosDate = 44 << 9 | 5 << 5 | 6;
            item.DosTime = (ushort)(i % 24 << 11 | i / 24 % 60 << 5 | i / 1440 % 30);
        }
        var view = new ZipView(ZipViewTests.Contents(zip));
        var names = view.Rows;
        Assert.Equal(ZipReader.MostEntries, names.Count);
        foreach (var order in new[] { ZipSort.Size, ZipSort.Time })
        {
            long Value(ZipNode node) => order == ZipSort.Size ? node.Size : node.ModifiedUtc;
            Assert.True(names.Min(Value) < names.Max(Value));
            foreach (var descending in new[] { false, true })
            {
                var clock = Stopwatch.StartNew();
                view.Sort(order, descending);
                var result = view.Rows;
                clock.Stop();
                var expected = descending ? names.Reverse().OrderByDescending(Value) : names.OrderBy(Value);
                Assert.True(expected.SequenceEqual(result));
                CheckTime($"varied {order} {descending}", clock);
            }
        }
    }

    [Fact]
    public void TwoHundredThousandItemsAreEnteredSortedFilteredAndCheckedQuickly()
    {
        WarmUp();
        var zip = new ZipBytes();
        for (var i = 0; i < ZipReader.MostEntries; i++) zip.Add($"d/報告_{i * 7919 % ZipReader.MostEntries}.txt", "");
        var view = new ZipView(ZipViewTests.Contents(zip));
        var folder = view.Rows.Single();
        void Timed(string what, Action act)
        {
            var clock = Stopwatch.StartNew();
            act();
            clock.Stop();
            CheckTime(what, clock);
        }
        Timed("enter", () => { view.Enter(folder); Assert.Equal(ZipReader.MostEntries, view.Rows.Count); });
        foreach (var order in Enum.GetValues<ZipSort>())
            foreach (var descending in (bool[])[false, true])
                Timed($"sort {order} {descending}", () => { view.Sort(order, descending); Assert.Equal(ZipReader.MostEntries, view.Rows.Count); });
        Timed("filter", () => { view.Filter = "1999"; Assert.NotEmpty(view.Rows); });
        Timed("clear filter", () => { view.Filter = ""; Assert.Equal(ZipReader.MostEntries, view.Rows.Count); });
        Timed("check all", () => view.CheckAllShown());
        Timed("totals", () => Assert.Equal(ZipReader.MostEntries, view.SelectedTotals.Files));
        Timed("all shown", () => Assert.False(view.HasHiddenChecks));
        Timed("up", () => { view.Up(); Assert.Single(view.Rows); });
        Timed("below this folder", () => Assert.True(view.HasHiddenChecks));
        Timed("check folder", () => view.Toggle(folder));
        Assert.Same(folder, Assert.Single(view.Selected));
        Timed("folder totals", () => Assert.Equal(ZipReader.MostEntries, view.SelectedTotals.Files));
        Timed("repeat totals", () =>
        {
            for (var i = 0; i < 100; i++)
                Assert.Equal(ZipReader.MostEntries, view.SelectedTotals.Files);
        });
    }
}

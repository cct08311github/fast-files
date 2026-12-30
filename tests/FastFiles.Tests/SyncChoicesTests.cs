using System.Diagnostics;
using System.Collections.Immutable;
using FastFiles.App;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class SyncChoicesTests
{
    private const string A = SyncRig.A, B = SyncRig.B;

    private static SyncChoices View(SyncScan scan, SyncDirection direction = SyncDirection.LeftToRight,
        long? leftFree = null, long? rightFree = null, bool sameDisk = true) =>
        new(scan, direction, false, leftFree, rightFree, sameDisk);

    private static int Row(SyncScan scan, string path) =>
        Enumerable.Range(0, scan.Rows.Length).Single(i => scan.PathOf(i) == path);

    private static SyncRig Sample()
    {
        var rig = new SyncRig();
        rig.Disk.AddFolder(A, "top");
        rig.Disk.AddFolder(A + @"\top", "deep");
        rig.Disk.AddFile(A + @"\top\deep", "leaf.txt", "1234567");
        rig.Disk.AddFile(A + @"\top", "twig.txt", "12");
        rig.Disk.AddFile(A, "new.txt", "123");
        rig.Disk.AddFile(A, "newer-here.txt", "source source");
        var old = rig.Disk.AddFile(B, "newer-here.txt", "old");
        old.Modified = rig.Disk.Find(A + @"\newer-here.txt")!.Modified - TimeSpan.TicksPerHour;
        rig.Disk.AddFile(A, "newer-there.txt", "one");
        var newer = rig.Disk.AddFile(B, "newer-there.txt", "other one");
        newer.Modified = rig.Disk.Find(A + @"\newer-there.txt")!.Modified + TimeSpan.TicksPerHour;
        rig.Disk.AddFile(B, "extra.txt", "kept");
        return rig;
    }

    [Fact]
    public void NewItemsAreCheckedAndNothingIsReplacedUntilAsked()
    {
        var scan = Sample().Scan();
        var view = View(scan);
        Assert.Equal(new SyncCounts(2, 3, 0, 0, 0, 12), view.Counts);
        Assert.Equal("建立 2 個資料夾、新增 3 個", view.Action);
        foreach (var i in Enumerable.Range(0, scan.Rows.Length))
            Assert.Equal(scan.Rows[i].Kind is SyncKind.CreateFolder or SyncKind.Add, view.IsChecked(i));
        Assert.Contains("建立 2 個資料夾、新增 3 個檔案、可覆寫 2 個、只在目的地 1 個、其他不能處理 0 個", view.Summary);
        Assert.Equal(SyncFilter.Runnable, view.DefaultFilter);
        Assert.False(view.Toggle(Row(scan, "extra.txt")));

        view.CheckAll(SyncKind.Replace);
        Assert.True(view.IsChecked(Row(scan, "newer-here.txt")));
        Assert.False(view.IsChecked(Row(scan, "newer-there.txt")));
        Assert.Equal((1, 0), (view.Counts.Replaces, view.Counts.Newer));
        Assert.True(view.Toggle(Row(scan, "newer-there.txt")));
        Assert.Equal((2, 1), (view.Counts.Replaces, view.Counts.Newer));
        Assert.Contains("覆寫 2 個（其中 1 個目的地較新）", view.CountText);
        Assert.Throws<ArgumentOutOfRangeException>(() => view.CheckAll(SyncKind.OnlyInTarget));

        view.Clear();
        Assert.Equal(default, view.Counts);
        Assert.Null(view.Freeze());
        Assert.Equal("沒有勾選項目", view.Action);
        Assert.Equal("沒有勾選任何項目", view.CountText);
        view.CheckAll(SyncKind.Add);
        Assert.Equal(new SyncCounts(2, 3, 0, 0, 0, 12), view.Counts);
    }

    [Fact]
    public void AFileTakesItsFoldersWithItAndAFolderTakesAllBelowIt()
    {
        var scan = Sample().Scan();
        var view = View(scan);
        int top = Row(scan, "top"), deep = Row(scan, @"top\deep"), leaf = Row(scan, @"top\deep\leaf.txt"),
            twig = Row(scan, @"top\twig.txt");
        view.Toggle(top);
        Assert.All([top, deep, leaf, twig], row => Assert.False(view.IsChecked(row)));
        Assert.True(view.IsChecked(Row(scan, "new.txt")));
        view.Toggle(leaf);
        Assert.All([top, deep, leaf], row => Assert.True(view.IsChecked(row)));
        Assert.False(view.IsChecked(twig));
        view.Toggle(deep);
        Assert.True(view.IsChecked(top));
        Assert.False(view.IsChecked(leaf));
        Assert.Equal(view.Freeze(), view.Freeze()!.Order());
    }

    [Fact]
    public void WhateverIsToggledTheEngineTakesTheFrozenRows()
    {
        var ran = 0;
        for (var seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            var direction = (SyncDirection)(1 + seed % 3);
            var rig = SyncRunTests.Tree(seed);
            var scan = rig.Scan(direction, seed % 2 == 0, limits: seed % 5 == 0 ? new(Visited: 1 + seed % 29) : null);
            var view = View(scan, direction);
            for (var step = 0; step < 40 && scan.Rows.Length > 0; step++)
                switch (random.Next(12))
                {
                    case 0: view.Clear(); break;
                    case 1: view.CheckAll(SyncKind.Add); break;
                    case 2: view.CheckAll(SyncKind.Replace); break;
                    default: view.Toggle(random.Next(scan.Rows.Length)); break;
                }
            var picked = Enumerable.Range(0, scan.Rows.Length).Where(view.IsChecked).ToArray();
            Assert.All(picked, row =>
            {
                Assert.True(scan.Rows[row].CanRun);
                if (scan.FolderRowOf(row) is { } above) Assert.True(view.IsChecked(above));
            });
            var counts = view.Counts;
            int Count(SyncKind kind) => picked.Count(row => scan.Rows[row].Kind == kind);
            Assert.Equal((Count(SyncKind.CreateFolder), Count(SyncKind.Add), Count(SyncKind.Replace),
                picked.Count(row => scan.Rows[row] is { Kind: SyncKind.Replace, TargetNewer: true })),
                (counts.Folders, counts.Adds, counts.Replaces, counts.Newer));
            long Bytes(bool toRight) => scan.BytesOf(picked.Where(row => scan.Rows[row].ToRight == toRight
                && scan.Rows[row].Kind != SyncKind.CreateFolder));
            Assert.Equal((Bytes(false), Bytes(true)), (counts.ToLeft, counts.ToRight));
            if (view.Freeze() is not { } rows)
            {
                Assert.Empty(picked);
                continue;
            }
            Assert.Equal(picked, rows);
            var result = rig.Sync(scan, rows);
            Assert.Equal(rows, result.Items.Select(item => item.Row));
            Assert.All(result.Items, item => Assert.Equal(SyncOutcome.Done, item.Outcome));
            ran += rows.Length;
        }
        Assert.True(ran > 1000, ran.ToString());
    }

    [Fact]
    public void FiltersKeepTheOrderOfTheScan()
    {
        var scan = Sample().Scan();
        var view = View(scan);
        var all = view.Visible(SyncFilter.All);
        Assert.Equal(Enumerable.Range(0, scan.Rows.Length), all);
        foreach (var filter in Enum.GetValues<SyncFilter>()) Assert.Equal(view.Visible(filter).Order(), view.Visible(filter));
        Assert.Equal(all, view.Visible(SyncFilter.Add).Concat(view.Visible(SyncFilter.Replace))
            .Concat(view.Visible(SyncFilter.OnlyInTarget)).Concat(view.Visible(SyncFilter.Blocked)).Order());
        Assert.Equal(all.Where(row => scan.Rows[row].CanRun), view.Visible(SyncFilter.Runnable));

        var rig = new SyncRig();
        rig.Disk.AddFile(B, "extra.txt", "kept");
        var nothing = View(rig.Scan());
        Assert.Equal(SyncFilter.All, nothing.DefaultFilter);
        Assert.False(nothing.HasAdd);
        Assert.False(nothing.HasReplace);
    }

    [Fact]
    public void LinesSayWhichSideWhatSizeAndWhichIsNewer()
    {
        var rig = Sample();
        var scan = rig.Scan();
        var view = View(scan);
        var add = Row(scan, "new.txt");
        Assert.StartsWith("已勾選　新增　new.txt　3 位元組 ", view.Line(add));
        Assert.Equal("已勾選", view.Mark(add));
        Assert.Equal(view.Line(add), view.Mark(add) + "　" + view.Words(add));
        Assert.StartsWith("新增　new.txt\n", view.Detail(add));
        var newer = Row(scan, "newer-there.txt");
        Assert.StartsWith("覆寫（目的地較新）　newer-there.txt　左窗格 3 位元組 ", view.Line(newer));
        Assert.Contains("／右窗格 9 位元組 ", view.Line(newer));
        Assert.Equal(("", view.Line(newer)), (view.Mark(newer), view.Words(newer)));
        Assert.StartsWith("覆寫（目的地較新）　newer-there.txt\n", view.Detail(newer));
        Assert.Contains("目的地較新", view.Detail(newer));
        Assert.DoesNotContain("目的地較新", view.Line(Row(scan, "newer-here.txt")));
        var extra = Row(scan, "extra.txt");
        Assert.Contains("位於右窗格", view.Detail(extra));
        Assert.Contains("不會刪除", view.Detail(extra));
        Assert.DoesNotContain("→", view.Line(add));

        var both = View(rig.Scan(SyncDirection.Both), SyncDirection.Both);
        var scanned = rig.Scan(SyncDirection.Both);
        Assert.Contains("→ 右窗格", both.Line(Row(scanned, "new.txt")));
        Assert.Contains("→ 左窗格", both.Line(Row(scanned, "extra.txt")));
        var different = Row(scanned, "newer-there.txt");
        Assert.Contains("右窗格較新", both.Line(different));
        Assert.DoesNotContain("目的地", both.Line(different));
    }

    [Fact]
    public void NamesThatDeceiveAreShownAsTheyAreElsewhere()
    {
        var rig = new SyncRig();
        rig.Disk.AddFile(A, "說明.pdf.exe", "x");
        rig.Disk.AddFile(B, "a\u202Ecod.txt", "x");
        var scan = rig.Scan();
        var view = View(scan);
        var program = Row(scan, "說明.pdf.exe");
        Assert.Contains(SafeNames.DisguisedNote, view.Line(program));
        Assert.Contains(SafeNames.DisguisedNote, view.Detail(program));
        var turned = Row(scan, "a\u202Ecod.txt");
        Assert.DoesNotContain('\u202E', view.Line(turned));
        Assert.DoesNotContain('\u202E', view.Detail(turned));
        Assert.Contains("部分字元已替換顯示", view.Detail(turned));
    }

    [Fact]
    public void SpaceIsWarnedOfForEachDiskOrBothTogether()
    {
        var rig = new SyncRig();
        rig.Disk.AddFile(A, "one", new string('a', 60));
        rig.Disk.AddFile(B, "two", new string('b', 60));
        var scan = rig.Scan(SyncDirection.Both);
        string Warning(long? left, long? right, bool same) => View(scan, SyncDirection.Both, left, right, same).SpaceWarning;
        Assert.Equal("", Warning(100, 100, false));
        Assert.Contains("兩側所在磁碟", Warning(100, 100, true));
        Assert.Contains("需要 120 位元組", Warning(100, null, true));
        Assert.Equal("", Warning(null, null, true));
        Assert.Equal("", Warning(120, 120, true));
        Assert.StartsWith("右窗格所在磁碟的可用空間 59 位元組", Warning(null, 59, false));
        Assert.Equal(2, Warning(1, 1, false).Split('\n').Length);
        var none = View(scan, SyncDirection.Both, 1, 1, false);
        none.Clear();
        Assert.Equal("", none.SpaceWarning);
    }

    [Fact]
    public void ALimitedScanSaysSoAndCountsWhatIsNotListed()
    {
        var rig = new SyncRig();
        foreach (var n in Enumerable.Range(0, 5)) rig.Disk.AddFile(B, "x" + n, "x");
        var scan = rig.Scan(limits: new(Others: 2));
        Assert.Contains("還有 3 個不能處理的項目沒有列出。", View(scan).Summary);
        var cut = rig.Scan(limits: new(Visited: 2));
        Assert.Contains("清單不完整", View(cut).Summary);
        Assert.Contains("清單不完整", SyncText.Nothing(cut));
        Assert.DoesNotContain("兩側沒有需要", SyncText.Nothing(cut));
    }

    [Fact]
    public void TwoHundredThousandRowsAreCheckedAndUncheckedAtOnce()
    {
        // One new folder above everything, a thousand new folders in it, and files in those.
        var folders = new List<SyncFolder> { new(-1, "", 0), new(0, "top", 1) { CreateRow = 0 } };
        var rows = ImmutableArray.CreateBuilder<SyncRow>();
        rows.Add(new(0, "top", SyncKind.CreateFolder, true));
        for (var f = 0; f < 1000; f++)
        {
            folders.Add(new(1, "f" + f, 2) { CreateRow = rows.Count });
            rows.Add(new(1, "f" + f, SyncKind.CreateFolder, true));
            for (var i = 0; i < 199; i++) rows.Add(new(folders.Count - 1, "n" + i, SyncKind.Add, true) { Size = 1 });
        }
        var scan = new SyncScan(SyncState.Complete, SyncRefusal.None, A, B, rows.ToImmutable(), folders,
            SyncDirection.LeftToRight);
        var view = View(scan);
        Assert.Equal(200_001, view.Counts.Total);
        var clock = Stopwatch.StartNew();
        view.Toggle(0);
        var off = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(0, view.Counts.Total);
        clock.Restart();
        view.Toggle(rows.Count - 1);
        var one = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(3, view.Counts.Total);
        clock.Restart();
        view.CheckAll(SyncKind.Add);
        var all = clock.Elapsed.TotalMilliseconds;
        Assert.Equal(200_001, view.Counts.Total);
        TestContext.Current.TestOutputHelper?.WriteLine($"200,001 rows: uncheck all {off:F1} ms, one {one:F3} ms, check all {all:F1} ms");
        // Only a growth with the square of the rows is to be caught, and a busy runner must not; the figures are in the output.
        Assert.True(off < 2000 && one < 2000 && all < 2000, $"{off} {one} {all}");
    }
}

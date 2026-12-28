using System.Diagnostics;
using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Folder synchronisation on NTFS, from the scan to the result.</summary>
[SupportedOSPlatform("windows")]
public sealed class SyncFacts : WindowsFacts
{
    private static SyncScan Scan(string left, string right, bool readAll = false) =>
        FileOperations.ForWindows(new MemoryJournal()).ScanFolders(left, right,
            new(SyncDirection.LeftToRight, readAll), null, TestContext.Current.CancellationToken);

    private static int[] Runnable(SyncScan scan) =>
        [.. Enumerable.Range(0, scan.Rows.Length).Where(row => scan.Rows[row].CanRun)];

    private static int Row(SyncScan scan, string path) =>
        Enumerable.Range(0, scan.Rows.Length).Single(row => scan.PathOf(row) == path);

    private static SyncResult Run(SyncScan scan, int[] rows, IOperationJournal journal) =>
        FileOperations.ForWindows(journal).RunSync(scan, rows, FileOperations.ForWindows(new MemoryJournal()), null,
            TestContext.Current.CancellationToken);

    private void ExpectAllDone(string what, SyncResult result)
    {
        var observed = string.Join(", ", result.Items.Select(item => $"{item.Outcome} {item.Reason} {item.WindowsError}"));
        Expect(what, "all done", observed, result.Whole);
        Assert.True(result.Whole, observed);
    }

    private ItemStamp StampOf(string folder, string name)
    {
        var held = Hold(folder);
        using var item = Child(held, name, Native.FileReadAttributes);
        return Stamp(item);
    }

    [Fact]
    public void F129_WhatTheScanSawHoldsAtTheRunAlsoAfterTheFilesWereRead()
    {
        var a = Box.Folder("from");
        var b = Box.Folder("to");
        var changed = Box.File(a, "leaf.txt", "fresh leaf");
        var old = Box.File(b, "leaf.txt", "old");
        var added = Box.File(Box.Folder("from", "branch", "twig"), "bud.txt", "bud");
        var new_ = Box.File(a, "seed.txt", "seed");
        var only = Box.File(b, "stone.txt", "stone");
        var sources = new[] { changed, added, new_ }.ToDictionary(path => path,
            path => (File.ReadAllText(path), File.GetLastWriteTimeUtc(path), File.GetCreationTimeUtc(path)));
        var kept = File.GetLastWriteTimeUtc(only);
        var scan = Scan(a, b);
        var replace = scan.Rows[Row(scan, "leaf.txt")];
        Assert.Equal(SyncKind.Replace, replace.Kind);
        // Reading is not a change: the last time of access is no part of what is compared.
        Thread.Sleep(1100);
        foreach (var path in sources.Keys.Append(old)) _ = File.ReadAllBytes(path);
        foreach (var (what, then, now) in new[]
        {
            ("source stamp", replace.Source!, StampOf(a, "leaf.txt")),
            ("target stamp", replace.Target!, StampOf(b, "leaf.txt")),
        })
            Expect(what, $"{then}", $"{now}", then.Id.IsSameAs(now.Id) && then.Size == now.Size
                && then.Modified == now.Modified && then.Created == now.Created && then.Changed == now.Changed
                && then.Attributes == now.Attributes);
        ExpectAllDone("add, make and replace", Run(scan, Runnable(scan), new MemoryJournal()));
        Assert.Equal("fresh leaf", File.ReadAllText(old));
        Assert.Equal("bud", File.ReadAllText(Path.Combine(b, "branch", "twig", "bud.txt")));
        Assert.Equal("seed", File.ReadAllText(Path.Combine(b, "seed.txt")));
        Assert.Equal("stone", File.ReadAllText(only));
        Assert.Equal(kept, File.GetLastWriteTimeUtc(only));
        foreach (var (path, was) in sources)
            Assert.Equal(was, (File.ReadAllText(path), File.GetLastWriteTimeUtc(path), File.GetCreationTimeUtc(path)));
        Assert.Equal("[branch][leaf.txt][seed.txt]", Names(a));
        Assert.Equal("[branch][leaf.txt][seed.txt][stone.txt]", Names(b));
        Assert.Empty(Runnable(Scan(a, b, readAll: true)));
    }

    [Fact]
    public void F130_AJunctionIsNotEnteredAndAFileChangedAfterTheScanIsNotReplaced()
    {
        var a = Box.Folder("from");
        var b = Box.Folder("to");
        var outside = Box.Folder("outside");
        var away = Box.File(outside, "acorn.txt", "away");
        Box.File(Box.Folder("from", "out"), "in.txt", "in");
        Other.Junction(Path.Combine(b, "out"), outside);
        Other.Junction(Path.Combine(a, "in"), outside);
        Box.File(a, "leaf.txt", "from the source");
        var target = Box.File(b, "leaf.txt", "old");
        var scan = Scan(a, b);
        Assert.Equal(SyncKind.Unsupported, scan.Rows[Row(scan, "out")].Kind);
        Assert.Equal(SyncKind.Unsupported, scan.Rows[Row(scan, "in")].Kind);
        Assert.DoesNotContain(Enumerable.Range(0, scan.Rows.Length), row => scan.PathOf(row).Contains('\\'));
        var leaf = Row(scan, "leaf.txt");
        Assert.Equal([leaf], Runnable(scan));
        File.WriteAllText(target, "changed meanwhile");
        var result = Run(scan, [leaf], new MemoryJournal());
        var item = result.Items[0];
        Expect("changed target", "NotDone, TargetChanged", $"{item.Outcome}, {item.Reason}",
            item is { Outcome: SyncOutcome.NotDone, Reason: Reason.TargetChanged });
        Assert.Equal("changed meanwhile", File.ReadAllText(target));
        Assert.Equal("away", File.ReadAllText(away));
        Assert.Equal("[acorn.txt]", Names(outside));
    }

    [Fact]
    public void F131_OneJournalOfSeveralOperationsIsReadBack()
    {
        FileJournalTests.CreateSettings(Box.Root);
        var a = Box.Folder("from");
        var b = Box.Folder("to");
        Box.File(a, "one.txt", "one");
        Box.File(Box.Folder("from", "deeper"), "two.txt", "two");
        Box.File(a, "three.txt", "new three");
        Box.File(b, "three.txt", "old");
        var scan = Scan(a, b);
        Guid id;
        using (var journal = new FileJournal(Box.Root))
        {
            id = journal.Id;
            ExpectAllDone("several batches", Run(scan, Runnable(scan), journal));
        }
        var pages = JournalBrowser.ReadPages(Box.Root, id).ToArray();
        var records = pages.SelectMany(page => page.Records).ToArray();
        var operations = records.Select(record => record.Operation).Distinct().Count();
        Expect("read back", "no problem, several operations", $"{pages[^1].Problem}, {operations} operations",
            pages.All(page => page.Problem == JournalProblem.None) && operations >= 2);
        foreach (var name in new[] { "one.txt", "two.txt", "three.txt", "deeper" })
            Assert.Contains(records, record => record.TargetName == name);
    }

    [Fact]
    public void F132_MeasureManySmallFiles()
    {
        var files = int.TryParse(Environment.GetEnvironmentVariable("FASTFILES_SYNC_FILES"), out var asked) && asked > 0
            ? asked : 1000;
        FileJournalTests.CreateSettings(Box.Root);
        var a = Box.Folder("from");
        var b = Box.Folder("to");
        for (var i = 0; i < files; i++) Box.File(a, $"note{i:D6}.txt", "small");
        var clock = Stopwatch.StartNew();
        var scan = Scan(a, b);
        var scanned = clock.Elapsed;
        var rows = Runnable(scan);
        Assert.Equal(files, rows.Length);
        Guid id;
        clock.Restart();
        using (var journal = new FileJournal(Box.Root))
        {
            id = journal.Id;
            ExpectAllDone($"{files} small files", Run(scan, rows, journal));
        }
        var ran = clock.Elapsed;
        var size = new FileInfo(Path.Combine(Box.Root, "FastFiles", $"operations-{id:N}.ffj")).Length;
        // Figures to write down, with no limit that a slow disk would miss.
        Note("measured", $"{files} files: scan {scanned.TotalMilliseconds:F0} ms, run {ran.TotalMilliseconds:F0} ms, "
            + $"journal {size} bytes");
        Assert.Equal(files, Directory.GetFiles(b).Length);
    }
}

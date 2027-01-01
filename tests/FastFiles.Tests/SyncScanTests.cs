using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>Two folders on the disk in memory, with the engine that runs and the one that only prepares.</summary>
internal sealed class SyncRig
{
    public const string A = @"C:\meadow", B = @"C:\brook";
    public readonly FakeFiles Disk = new();
    public readonly MemoryJournal Log = new();
    public readonly FileOperations Run, Checking;
    public int Reads;
    /// <summary>Another program, at the moment before a file is opened for comparison.</summary>
    public Action<string>? BeforeOpen;

    public SyncRig()
    {
        Disk.AddFolder(@"C:\", "meadow");
        Disk.AddFolder(@"C:\", "brook");
        Run = new(Disk, Log);
        Checking = new(Disk, new Untouched());
    }

    /// <summary>A journal that shows that nothing was written through it.</summary>
    public sealed class Untouched : IOperationJournal
    {
        public void Write(JournalRecord record) => throw new InvalidOperationException("The checking engine wrote.");
    }

    private sealed class Input(SyncRig rig, FakeFiles.Node file) : FileComparison.IInput
    {
        public string Device => @"\Device\HarddiskVolume3";
        public ItemStamp Inspect() => new(new(file.Volume.Serial, file.Id), file.Data.Length,
            file.Modified, file.Changed, file.Attributes, file.Tag, file.Links) { Created = file.Created };
        public bool PathMatches() => true;
        public void Dispose() { }
        public bool Read(long offset, Span<byte> into, out int read)
        {
            rig.Reads++;
            var available = file.Data.AsSpan(checked((int)offset));
            read = Math.Min(into.Length, available.Length);
            available[..read].CopyTo(into);
            return true;
        }
    }

    public FileComparison.IInput? Open(string folder, string name)
    {
        BeforeOpen?.Invoke(folder + "\\" + name);
        return Disk.Find(folder + "\\" + name) is { } file ? new Input(this, file) : null;
    }

    public Listing List(string folder, CancellationToken stop) =>
        Disk.Find(folder) is { } ? Disk.List(folder) : throw new IOException("gone");

    public SyncScan Scan(SyncDirection direction = SyncDirection.LeftToRight, bool readAll = false,
        string left = A, string right = B, SyncLimits? limits = null, Func<string, bool>? plain = null,
        Func<string, CancellationToken, Listing>? list = null, FileOperations? engine = null,
        CancellationToken stop = default)
    {
        var scan = (engine ?? Run).ScanFolders(left, right, new(direction, readAll), null, stop, plain ?? (_ => true),
            list ?? List, Open, limits);
        Consistent(scan);
        return scan;
    }

    // What holds for every scan: a row that can be run never waits for one that cannot, and a folder that is offered
    // to be made has been read.
    private static void Consistent(SyncScan scan)
    {
        foreach (var row in scan.Rows)
        {
            if (row.Kind == SyncKind.Replace) Assert.Equal(32, row.TargetDigest.Length);
            else Assert.True(row.TargetDigest.IsDefault);
        }
        foreach (var row in Runnable(scan))
            if (scan.FolderRowOf(row) is { } made) Assert.True(scan.Rows[made].CanRun);
        foreach (var folder in scan.Folders)
            if (folder.CreateRow is { } made)
            {
                Assert.Equal(SyncKind.CreateFolder, scan.Rows[made].Kind);
                Assert.NotNull(folder.LeftMissing ? folder.Right : folder.Left);
            }
    }

    public FakeFiles.Node Node(string path) => Disk.Find(path) ?? throw new InvalidOperationException(path);

    public static int[] Runnable(SyncScan scan) =>
        [.. Enumerable.Range(0, scan.Rows.Length).Where(i => scan.Rows[i].CanRun)];

    public static string Path(SyncScan scan, int row, bool source) =>
        (scan.Rows[row].ToRight == source ? scan.LeftRoot : scan.RightRoot).TrimEnd('\\') + "\\" + scan.PathOf(row);

    public static string[] Described(SyncScan scan) =>
        [.. Enumerable.Range(0, scan.Rows.Length).Select(i => $"{scan.PathOf(i)}={scan.Rows[i].Kind}").Order(StringComparer.Ordinal)];

    public SyncResult Sync(SyncScan scan, int[]? rows = null, IProgress<OperationProgress>? progress = null,
        CancellationToken stop = default) => Run.RunSync(scan, rows ?? Runnable(scan), Checking, progress, stop);
}

public sealed class SyncScanTests
{
    private const string A = SyncRig.A, B = SyncRig.B;
    private readonly SyncRig _rig = new();
    private FakeFiles Disk => _rig.Disk;

    private void Mixed()
    {
        Disk.AddFile(A, "add", "1");
        Disk.AddFile(B, "extra", "2");
        Disk.AddFile(A, "change", "left");
        Disk.AddFile(B, "change", "right");
        Disk.AddFile(A, "equal", "same");
        Disk.AddFile(B, "equal", "same");
        var a = Disk.AddFile(A, "timed", "abc");
        Disk.AddFile(B, "timed", "xyz").Modified = a.Modified;
        Disk.AddFile(A, "case", "1");
        Disk.AddFile(B, "CASE", "1");
        Disk.AddFile(A, "type", "1");
        Disk.AddFolder(B, "type");
        Disk.AddFolder(A, "new");
        Disk.AddFile(A + @"\new", "inner", "3");
        Disk.AddFolder(A + @"\new", "empty");
        Disk.AddFolder(B, "only");
        Disk.AddFile(B + @"\only", "unseen", "4");
    }

    private void Untouched(SortedDictionary<string, string> before)
    {
        Assert.Equal(before, Disk.Snapshot());
        Assert.Empty(_rig.Log.Records);
        Assert.Equal(0, Disk.OpenHandles);
    }

    [Theory]
    [InlineData(SyncDirection.LeftToRight)]
    [InlineData(SyncDirection.RightToLeft)]
    [InlineData(SyncDirection.Both)]
    public void EveryDifferenceIsListedAsItsDirectionSays(SyncDirection direction)
    {
        Mixed();
        var before = Disk.Snapshot();
        var scan = _rig.Scan(direction);
        Assert.Equal((SyncState.Complete, SyncRefusal.None), (scan.State, scan.Refusal));
        Assert.Equal((1, 1), (scan.Same, scan.SameTime));
        string[] common = ["case=CaseConflict", "type=TypeConflict"];
        string[] expected = direction switch
        {
            SyncDirection.LeftToRight => ["add=Add", "change=Replace", "extra=OnlyInTarget", "new=CreateFolder",
                @"new\empty=CreateFolder", @"new\inner=Add", "only=OnlyInTarget"],
            SyncDirection.RightToLeft => ["add=OnlyInTarget", "change=Replace", "extra=Add", "new=OnlyInTarget",
                "only=CreateFolder", @"only\unseen=Add"],
            _ => ["add=Add", "change=Different", "extra=Add", "new=CreateFolder", @"new\empty=CreateFolder",
                @"new\inner=Add", "only=CreateFolder", @"only\unseen=Add"],
        };
        Assert.Equal(expected.Concat(common).Order(StringComparer.Ordinal), SyncRig.Described(scan));
        var change = Enumerable.Range(0, scan.Rows.Length).Single(i => scan.PathOf(i) == "change");
        var row = scan.Rows[change];
        var source = _rig.Node((direction == SyncDirection.RightToLeft ? B : A) + @"\change");
        Assert.Equal((source.Data.Length, source.Modified, source.Id), (row.Size, row.Modified, (ulong)row.Source!.Id.File));
        Assert.Equal(direction == SyncDirection.RightToLeft ? false : true, row.TargetNewer);
        foreach (var i in Enumerable.Range(0, scan.Rows.Length))
            Assert.Equal(scan.PathOf(i) == @"new\inner" || scan.PathOf(i) == @"new\empty" || scan.PathOf(i) == @"only\unseen",
                scan.FolderRowOf(i) is not null);
        Assert.Equal(SyncRig.Runnable(scan).Sum(i => scan.Rows[i].Size), scan.BytesOf(SyncRig.Runnable(scan)));
        Untouched(before);
    }

    [Fact]
    public void ReadingAllFindsWhatSizeAndTimeHide()
    {
        Mixed();
        var scan = _rig.Scan(readAll: true);
        Assert.Contains("timed=Replace", SyncRig.Described(scan));
        Assert.Equal(0, scan.SameTime);
    }

    [Theory]
    [InlineData(SyncDirection.LeftToRight)]
    [InlineData(SyncDirection.RightToLeft)]
    [InlineData(SyncDirection.Both)]
    public void DifferentSizesNeedNoByteComparisonAndOnlyAnOldTargetIsReadForReplacement(SyncDirection direction)
    {
        var left = Disk.AddFile(A, "one", "short");
        var right = Disk.AddFile(B, "one", "much longer");
        var opened = new List<FakeFiles.Node>();
        var calls = new Faulty(Disk, _rig.Log) { OpeningContent = (file, _) => opened.Add(((FakeFiles.Handle)file).Node) };
        var scan = _rig.Scan(direction, engine: new(calls, calls));
        if (direction == SyncDirection.Both)
        {
            Assert.Equal(["one=Different"], SyncRig.Described(scan));
            Assert.Empty(opened);
        }
        else
        {
            Assert.Equal(["one=Replace"], SyncRig.Described(scan));
            Assert.Same(direction == SyncDirection.LeftToRight ? right : left, Assert.Single(opened));
            Assert.Contains("Read", calls.Names);
        }
        Assert.Equal(0, _rig.Reads);
        Assert.Equal(0, Disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUnreadableOrCancelledOldStreamCannotLeaveAnOverwriteChoice(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        Disk.AddFile(A, "add", "new file");
        Disk.AddFile(A, "change", "new content");
        var target = Disk.AddFile(B, "change", "old");
        target.Streams[":more:$DATA"] = [1, 2, 3];
        var before = Disk.Snapshot();
        var calls = new Faulty(Disk, _rig.Log);
        var hit = false;
        calls.Meanwhile = _ =>
        {
            if (hit || calls.Names[^1] != "Read" || !target.Open.Any(h => h.Stream == ":more:$DATA")) return;
            hit = true;
            if (cancel) stop.Cancel();
            else calls.Busy = call => call == "Read";
        };
        var scan = _rig.Scan(engine: new(calls, calls), stop: stop.Token);
        Assert.True(hit);
        if (cancel)
        {
            Assert.Equal(SyncState.Cancelled, scan.State);
            Assert.Empty(scan.Rows);
            Assert.Empty(scan.Folders);
        }
        else
        {
            Assert.Equal(SyncState.Complete, scan.State);
            var row = scan.Rows.Single(r => r.Name == "change");
            Assert.Equal((SyncKind.NotReplaceable, false, Reason.InUse), (row.Kind, row.CanRun, row.WhyNot));
            Assert.Equal("add", scan.PathOf(Assert.Single(SyncRig.Runnable(scan))));
        }
        Untouched(before);
    }

    [Fact]
    public void AFullListOrANonReplacementDoesNotReadOldStreams()
    {
        var same = Disk.AddFile(A, "a", "abc");
        Disk.AddFile(B, "a", "xyz").Modified = same.Modified;
        Disk.AddFile(A, "b", "newer");
        Disk.AddFile(B, "b", "old").Attributes |= FileAttributes.ReadOnly;
        Disk.AddFile(A, "c", "add");
        Disk.AddFile(A, "d", "newer");
        Disk.AddFile(B, "d", "old");
        var before = Disk.Snapshot();
        var calls = new Faulty(Disk, _rig.Log);
        var scan = _rig.Scan(limits: new(Runnable: 1), engine: new(calls, calls));
        Assert.Equal(SyncState.Limited, scan.State);
        Assert.Equal(1, scan.SameTime);
        Assert.Equal(["b=NotReplaceable", "c=Add"], SyncRig.Described(scan));
        Assert.Equal(0, _rig.Reads);
        Assert.DoesNotContain("OpenContent", calls.Names);
        Assert.DoesNotContain("Read", calls.Names);
        Untouched(before);
    }

    [Theory]
    [InlineData("target read only", SyncKind.NotReplaceable, Reason.ReadOnlyTarget)]
    [InlineData("target encrypted", SyncKind.NotReplaceable, Reason.NotSupported)]
    [InlineData("target links", SyncKind.NotReplaceable, Reason.NotSupported)]
    [InlineData("source links", SyncKind.NotReplaceable, Reason.NotSupported)]
    [InlineData("source encrypted", SyncKind.NotReplaceable, Reason.NotSupported)]
    public void WhatTheEngineWouldNotReplaceCannotBeRun(string what, SyncKind kind, Reason why)
    {
        var a = Disk.AddFile(A, "one", "left");
        var b = Disk.AddFile(B, "one", "right");
        switch (what)
        {
            case "target read only": b.Attributes |= FileAttributes.ReadOnly; break;
            case "target encrypted": b.Attributes |= FileAttributes.Encrypted; break;
            case "target links": Disk.HardLink(@"C:\", "second", b); break;
            case "source links": Disk.HardLink(@"C:\", "second", a); break;
            case "source encrypted": a.Attributes |= FileAttributes.Encrypted; break;
        }
        var scan = _rig.Scan();
        var row = Assert.Single(scan.Rows);
        Assert.Equal((kind, why, false), (row.Kind, row.WhyNot, row.CanRun));
    }

    [Fact]
    public void ASourceWithTwoNamesCanStillBeAdded()
    {
        var a = Disk.AddFile(A, "one", "left");
        Disk.HardLink(@"C:\", "second", a);
        Assert.Equal(["one=Add"], SyncRig.Described(_rig.Scan()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFileThatChangesAfterTheListingCannotBeRun(bool target)
    {
        Disk.AddFile(A, "one", "left");
        Disk.AddFile(B, "one", "right");
        _rig.BeforeOpen = path =>
        {
            if (path != (target ? B : A) + @"\one") return;
            var node = _rig.Node(path);
            node.Data = "rewritten!"u8.ToArray();
            node.Modified = Disk.Now();
        };
        var row = Assert.Single(_rig.Scan().Rows);
        Assert.Equal((SyncKind.ChangedWhileReading, false), (row.Kind, row.CanRun));
        Assert.Equal(0, Disk.OpenHandles);
    }

    [Theory]
    [InlineData(false, false, "never")]
    [InlineData(false, true, "never")]
    [InlineData(true, false, "never")]
    [InlineData(true, true, "never")]
    [InlineData(false, false, "read")]
    [InlineData(false, true, "read")]
    [InlineData(true, false, "read")]
    [InlineData(true, true, "read")]
    [InlineData(false, false, "restore")]
    [InlineData(false, true, "restore")]
    [InlineData(true, false, "restore")]
    [InlineData(true, true, "restore")]
    public void AFailedRestoreDropsAllActionsAndStopsBeforeVisitingAnotherFolder(bool child, bool throws, string cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        if (cancel == "read") _rig.BeforeOpen = _ => stop.Cancel();
        Disk.AddFolder(A, "sub");
        Disk.AddFolder(B, "sub");
        Disk.AddFile(A, "add", "a");
        var left = child ? A + @"\sub" : A;
        var right = child ? B + @"\sub" : B;
        if (child) Disk.AddFolder(left, "later");
        Disk.AddFile(left, "one", "left");
        Disk.AddFile(right, "one", "also");
        var before = Disk.Snapshot();
        var listed = new List<string>();
        var modes = new List<sbyte>();
        var scan = _rig.Run.ScanFolders(A, B, new(SyncDirection.LeftToRight, true), null, stop.Token, _ => true,
            (folder, token) => { listed.Add(folder); return _rig.List(folder, token); }, _rig.Open, mode: Change);
        Assert.Equal((SyncState.Unavailable, SyncRefusal.RestoreFailed), (scan.State, scan.Refusal));
        Assert.Equal(cancel != "never", stop.IsCancellationRequested);
        Assert.Equal(child ? new[] { A, B, left, right } : [A, B], listed);
        Assert.Equal(new sbyte[] { 2, 1 }, modes);
        if (cancel == "read") Assert.Equal(0, _rig.Reads);
        else Assert.True(_rig.Reads > 0);
        Assert.Empty(scan.Rows);
        Assert.Empty(scan.Folders);
        Assert.Throws<InvalidOperationException>(() => _rig.Sync(scan, [0]));
        Untouched(before);

        sbyte Change(sbyte value)
        {
            modes.Add(value);
            if (value == 2) return 1;
            if (cancel == "restore") stop.Cancel();
            if (throws) throw new EntryPointNotFoundException();
            return -1;
        }
    }

    [Theory]
    [InlineData(A, "failed")]
    [InlineData(B, "throws")]
    [InlineData(A, "cancel on restore")]
    [InlineData(B, "cancel during read")]
    [InlineData(A, "cancel only")]
    public void AFailedRootRestoreStopsBeforeListingEvenWhenCancelled(string target, string step)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var before = Disk.Snapshot();
        var roots = new List<string>();
        var restores = 0;
        var scan = _rig.Run.ScanFolders(A, B, new(SyncDirection.LeftToRight, true), null, stop.Token, folder =>
        {
            roots.Add(folder);
            if (folder == target && step is "cancel during read" or "cancel only") stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return true;
        }, (_, _) => throw new InvalidOperationException(), _rig.Open, rootMode: value =>
        {
            if (value == 2) return 1;
            restores++;
            if (roots[^1] != target || step == "cancel only") return 2;
            if (step == "throws") throw new EntryPointNotFoundException();
            if (step == "cancel on restore") stop.Cancel();
            return -1;
        });
        Assert.Equal(target == A ? new[] { A } : [A, B], roots);
        Assert.Equal(roots.Count, restores);
        Assert.Equal(step == "cancel only" ? (SyncState.Cancelled, SyncRefusal.None)
            : (SyncState.Unavailable, SyncRefusal.RestoreFailed), (scan.State, scan.Refusal));
        Assert.Empty(scan.Rows);
        Assert.Empty(scan.Folders);
        Untouched(before);
    }

    [Fact]
    public void WhatCannotBeOpenedIsUnverified()
    {
        Disk.AddFile(A, "one", "left");
        Disk.AddFile(B, "one", "right");
        var scan = _rig.Run.ScanFolders(A, B, new(SyncDirection.LeftToRight, false), null, default, _ => true, _rig.List,
            (_, _) => null);
        Assert.Equal(["one=Unverified"], SyncRig.Described(scan));
        // Without Windows there is no reading mode to enter, so nothing is opened at all.
        if (OperatingSystem.IsWindows()) return;
        scan = _rig.Run.ScanFolders(A, B, new(SyncDirection.LeftToRight, false), null, default, _ => true, _rig.List, null);
        Assert.Equal(["one=Unverified"], SyncRig.Described(scan));
    }

    [Theory]
    [InlineData("unspecified", SyncRefusal.None)]
    [InlineData("same", SyncRefusal.SameFolder)]
    [InlineData("other spelling", SyncRefusal.SameFolder)]
    [InlineData("right inside", SyncRefusal.Nested)]
    [InlineData("left inside", SyncRefusal.Nested)]
    [InlineData("whole disk", SyncRefusal.Nested)]
    [InlineData("through a link", SyncRefusal.Nested)]
    [InlineData("cloned disk", SyncRefusal.ClonedVolumes)]
    [InlineData("server", SyncRefusal.NotLocalNtfs)]
    [InlineData("not ntfs", SyncRefusal.NotLocalNtfs)]
    [InlineData("no streams", SyncRefusal.NotLocalNtfs)]
    [InlineData("no identity", SyncRefusal.NotLocalNtfs)]
    [InlineData("not plain", SyncRefusal.NotLocalNtfs)]
    [InlineData("missing", SyncRefusal.Unreadable)]
    [InlineData("unreadable root", SyncRefusal.Unreadable)]
    public void PlacesThatAreNotSupportedAreRefusedBeforeTheScan(string what, SyncRefusal refusal)
    {
        Disk.AddFile(A, "one", "left");
        Disk.AddFolder(A, "sub");
        var (left, right) = (A, B);
        var direction = SyncDirection.LeftToRight;
        Func<string, bool>? plain = null;
        Func<string, CancellationToken, Listing>? list = null;
        switch (what)
        {
            case "unspecified": direction = SyncDirection.Unspecified; break;
            case "same": right = A; break;
            case "other spelling": right = @"C:\MEADOW\"; break;
            case "right inside": right = A + @"\sub"; break;
            case "left inside": (left, right) = (A + @"\sub", A); break;
            case "whole disk": right = @"C:\"; break;
            case "through a link":
                Disk.MakeJunction(Disk.AddFolder(B, "link"), _rig.Node(A + @"\sub"));
                right = B + @"\link";
                break;
            case "cloned disk":
                Disk.AddVolume(@"D:\", 1);
                Disk.AddFolder(@"D:\", "copy");
                right = @"D:\copy";
                break;
            case "server": Disk.MakeServer(B); break;
            case "not ntfs": _rig.Node(B).Volume.FileSystem = "FAT32"; break;
            case "no streams": _rig.Node(B).Volume.KeepsStreams = false; break;
            case "no identity": _rig.Node(B).Volume.GivesIds = false; break;
            case "not plain": plain = folder => folder != B; break;
            case "missing": right = @"C:\nowhere"; break;
            case "unreadable root": list = (folder, stop) => folder == B ? throw new IOException() : _rig.List(folder, stop); break;
        }
        var before = Disk.Snapshot();
        var scan = _rig.Scan(direction, left: left, right: right, plain: plain, list: list);
        Assert.Equal((SyncState.Unavailable, refusal), (scan.State, scan.Refusal));
        Assert.Empty(scan.Rows);
        Untouched(before);
    }

    [Fact]
    public void ADiskRootKeepsItsSeparator()
    {
        Disk.AddVolume(@"D:\", 2);
        Disk.AddFile(A, "one", "1");
        var scan = _rig.Scan(right: @"D:\");
        Assert.Equal((SyncState.Complete, @"D:\"), (scan.State, scan.RightRoot));
        Assert.Equal(["one=Add"], SyncRig.Described(scan));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LinksAreNotEntered(bool both)
    {
        Disk.AddFolder(@"C:\", "far");
        Disk.AddFile(@"C:\far", "secret", "1");
        Disk.AddFolder(A, "way");
        Disk.AddFile(A + @"\way", "one", "2");
        if (both) Disk.AddFolder(B, "way");
        Disk.MakeJunction(_rig.Node((both ? B : A) + @"\way"), _rig.Node(@"C:\far"));
        var scan = _rig.Scan(SyncDirection.Both);
        Assert.Equal(["way=Unsupported"], SyncRig.Described(scan));
        Assert.Equal(0, Disk.OpenHandles);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("partly read")]
    [InlineData("replaced by a link")]
    public void AFolderThatCannotBeReadOrConfirmedIsNotEntered(string what)
    {
        Disk.AddFolder(@"C:\", "far");
        Disk.AddFile(@"C:\far", "secret", "1");
        Disk.AddFolder(A, "both");
        Disk.AddFolder(B, "both");
        Disk.AddFile(A + @"\both", "one", "2");
        Disk.AddFolder(A, "fresh");
        Disk.AddFile(A + @"\fresh", "two", "3");
        Listing List(string folder, CancellationToken stop)
        {
            var bad = folder == B + @"\both" || folder == A + @"\fresh";
            if (bad && what == "unreadable") throw new UnauthorizedAccessException();
            var listing = _rig.List(folder, stop);
            if (bad && what == "partly read") return listing.AsEarlier();
            // Another program exchanges the folders for links once their parents were listed.
            if (folder is A or B && what == "replaced by a link")
                foreach (var path in new[] { B + @"\both", A + @"\fresh" })
                    if (folder == path[..path.LastIndexOf('\\')]) Disk.MakeJunction(_rig.Node(path), _rig.Node(@"C:\far"));
            return listing;
        }
        var scan = _rig.Scan(list: List);
        Assert.Equal(["both=Unreadable", "fresh=Unreadable"], SyncRig.Described(scan));
        Assert.Empty(SyncRig.Runnable(scan));
        Assert.Equal(0, Disk.OpenHandles);
    }

    [Fact]
    public void TemporaryAndSystemNamesAreOnlyListed()
    {
        var hex = new string('a', 32);
        Disk.AddFile(A, $"~ff-{hex}.tmp");
        Disk.AddFile(A, $"~ff-{hex}.hold");
        Disk.AddFile(A, $"~ff-{hex}.txt");
        Disk.AddFile(A, "~ff-short.tmp");
        Disk.AddVolume(@"D:\", 2);
        Disk.AddFolder(@"D:\", "$recycle.bin");
        Disk.AddFolder(@"D:\", "System Volume Information");
        Disk.AddFolder(A, "$RECYCLE.BIN");
        var scan = _rig.Scan(SyncDirection.Both, right: @"D:\");
        Assert.Equal(new[] { "$RECYCLE.BIN=SystemFolder", "System Volume Information=SystemFolder",
            $"~ff-{hex}.hold=Temporary", $"~ff-{hex}.tmp=Temporary", $"~ff-{hex}.txt=Add", "~ff-short.tmp=Add" }
            .Order(StringComparer.Ordinal), SyncRig.Described(scan));
        // Below a folder that is no disk root these are ordinary names.
        Assert.Contains("$RECYCLE.BIN=CreateFolder", SyncRig.Described(_rig.Scan()));
    }

    [Fact]
    public void NamesThatCannotBeMadeOrToldApartAreOnlyListed()
    {
        Disk.AddFolder(A, "bad\u202Ename");
        Disk.AddFile(A, "dot.", "1");
        Disk.AddFile(A, "twin", "1");
        Disk.AddFile(B, "twin", "1");
        _rig.Node(A).Children.Add(new() { Name = "TWIN", Parent = _rig.Node(A), Body = _rig.Node(A + @"\twin").Body });
        var scan = _rig.Scan();
        Assert.Equal(["TWIN=Ambiguous", "bad\u202Ename=NameNotCreatable", "dot.=Unsupported", "twin=Ambiguous", "twin=Ambiguous"],
            SyncRig.Described(scan));
    }

    [Fact]
    public void TheLimitsSayThatTheListIsNotComplete()
    {
        for (var i = 0; i < 5; i++) Disk.AddFile(A, "new" + i);
        for (var i = 0; i < 5; i++) Disk.AddFile(B, "old" + i);
        var scan = _rig.Scan(limits: new(Runnable: 3));
        Assert.Equal((SyncState.Limited, 3), (scan.State, SyncRig.Runnable(scan).Length));
        scan = _rig.Scan(limits: new(Runnable: 5));
        Assert.Equal((SyncState.Complete, 5), (scan.State, SyncRig.Runnable(scan).Length));
        scan = _rig.Scan(limits: new(Others: 2));
        Assert.Equal((SyncState.Complete, 7, 3), (scan.State, scan.Rows.Length, scan.NotListed));
        scan = _rig.Scan(limits: new(Visited: 4));
        Assert.Equal((SyncState.Limited, 4, 4), (scan.State, scan.Visited, scan.Rows.Length));
        Disk.AddFolder(A, "a");
        Disk.AddFolder(A + @"\a", "b");
        Disk.AddFolder(A + @"\a\b", "c");
        scan = _rig.Scan(limits: new(Folders: 2));
        Assert.Equal(SyncState.Limited, scan.State);
        Assert.DoesNotContain(@"a\b\c=CreateFolder", SyncRig.Described(scan));
        scan = _rig.Scan(limits: new(Depth: 2));
        Assert.Equal(SyncState.Limited, scan.State);
        Assert.Contains(@"a\b\c=TooDeep", SyncRig.Described(scan));
        Assert.Equal(0, Disk.OpenHandles);
    }

    [Theory]
    [InlineData("folders", new[] { "a=Unverified", @"a\b=Unverified" })]
    [InlineData("visited", new[] { "a=Unverified", @"a\b=Unverified", "z=Unverified" })]
    [InlineData("runnable", new[] { "a=Unverified" })]
    [InlineData("depth", new[] { "a=Unverified", @"a\b=TooDeep", "z=CreateFolder" })]
    public void AFolderThatALimitLeftUnreadIsNotOfferedToBeMade(string which, string[] expected)
    {
        Disk.AddFolder(A, "a");
        Disk.AddFolder(A + @"\a", "b");
        Disk.AddFile(A + @"\a\b", "one");
        if (which == "visited") Disk.AddFolder(A + @"\a", "c");
        if (which != "folders") Disk.AddFolder(A, "z");
        var scan = _rig.Scan(limits: which switch
        {
            "folders" => new(Folders: 2),
            "visited" => new(Visited: 3),
            "runnable" => new(Runnable: 1),
            _ => new(Depth: 1),
        });
        Assert.Equal(SyncState.Limited, scan.State);
        Assert.Equal(expected, SyncRig.Described(scan));
        Assert.Equal(expected.Count(line => line.EndsWith("=CreateFolder", StringComparison.Ordinal)),
            SyncRig.Runnable(scan).Length);
    }

    // A folder that a limit cut short is made only when something that can be run in it was listed.
    [Theory]
    [InlineData("visited, nothing listed", SyncState.Limited, new[] { "a=Unverified" })]
    [InlineData("runnable, nothing listed", SyncState.Limited, new[] { "a=Unverified" })]
    [InlineData("visited, one file listed", SyncState.Limited, new[] { "a=CreateFolder", @"a\one=Add" })]
    [InlineData("empty, the limit just used up", SyncState.Complete, new[] { "a=CreateFolder" })]
    public void AFolderThatALimitCutShortNeedsSomethingInIt(string which, SyncState state, string[] expected)
    {
        Disk.AddFolder(A, "a");
        if (!which.StartsWith("empty", StringComparison.Ordinal))
        {
            Disk.AddFile(A + @"\a", "one");
            Disk.AddFile(A + @"\a", "two");
        }
        var scan = _rig.Scan(limits: which switch
        {
            "visited, one file listed" => new(Visited: 2),
            "runnable, nothing listed" => new(Runnable: 1),
            _ => new(Visited: 1),
        });
        Assert.Equal(state, scan.State);
        Assert.Equal(expected, SyncRig.Described(scan));
        Assert.Equal(expected.Count(line => !line.EndsWith("=Unverified", StringComparison.Ordinal)),
            SyncRig.Runnable(scan).Length);
    }

    // What a limit left unread takes the folders above it along, as far as nothing else in them can be run.
    [Theory]
    [InlineData("alone", new[] { "a=Unverified", @"a\b=Unverified", @"a\b\c=Unverified" })]
    [InlineData("a file above", new[] { "a=CreateFolder", @"a\b=Unverified", @"a\b\c=Unverified", @"a\one=Add" })]
    public void AFolderWithNothingButWhatALimitLeftUnreadIsNotOfferedToBeMade(string which, string[] expected)
    {
        Disk.AddFolder(A, "a");
        Disk.AddFolder(A + @"\a", "b");
        Disk.AddFolder(A + @"\a\b", "c");
        Disk.AddFile(A + @"\a\b\c", "deep");
        if (which == "a file above") Disk.AddFile(A + @"\a", "one");
        // The root, a and b.
        var scan = _rig.Scan(limits: new(Folders: 3));
        Assert.Equal(SyncState.Limited, scan.State);
        Assert.Equal(expected.Order(StringComparer.Ordinal), SyncRig.Described(scan));
        Assert.Equal(expected.Count(line => line.EndsWith("=Add", StringComparison.Ordinal)
            || line.EndsWith("=CreateFolder", StringComparison.Ordinal)), SyncRig.Runnable(scan).Length);
    }

    [Fact]
    public void AFolderBesideOneThatALimitLeftUnreadKeepsTheFolderAbove()
    {
        Disk.AddFolder(A, "a");
        Disk.AddFolder(A + @"\a", "b");
        Disk.AddFolder(A + @"\a\b", "c");
        Disk.AddFile(A + @"\a\b\c", "deep");
        Disk.AddFolder(A + @"\a", "beside");
        // Names are read in the order of the listing, so b and what is below it come before "beside".
        var scan = _rig.Scan(limits: new(Folders: 3));
        Assert.Equal(SyncState.Limited, scan.State);
        Assert.Equal(new[] { "a=Unverified", @"a\b=Unverified", @"a\b\c=Unverified", @"a\beside=Unverified" }
            .Order(StringComparer.Ordinal), SyncRig.Described(scan));
        Assert.Empty(SyncRig.Runnable(scan));
        scan = _rig.Scan(limits: new(Depth: 2));
        Assert.Equal(SyncState.Limited, scan.State);
        Assert.Equal(new[] { "a=CreateFolder", @"a\b=Unverified", @"a\b\c=TooDeep", @"a\beside=CreateFolder" }
            .Order(StringComparer.Ordinal), SyncRig.Described(scan));
        Assert.Equal(2, SyncRig.Runnable(scan).Length);
    }

    [Fact]
    public void AFolderThatIsTooDeepCountsAlsoWhenItIsNotListed()
    {
        Disk.AddFolder(A, "a");
        Disk.AddFolder(A + @"\a", "b");
        var scan = _rig.Scan(limits: new(Others: 0, Depth: 1));
        Assert.Equal(["a=Unverified"], SyncRig.Described(scan));
        Assert.Equal(1, scan.NotListed);
    }

    // Over random trees: what is offered to be made with nothing in it that can be run was seen whole.
    [Fact]
    public void WhateverTheLimitsAFolderWithNothingToRunInItWasSeenWhole()
    {
        var looked = 0;
        for (var seed = 0; seed < 320; seed++)
        {
            var rig = SyncRunTests.Tree(seed);
            foreach (var direction in new[] { SyncDirection.LeftToRight, SyncDirection.RightToLeft, SyncDirection.Both })
                foreach (var limits in new SyncLimits[] { new(Folders: 1 + seed % 5), new(Visited: 1 + seed % 23),
                    new(Runnable: seed % 7), new(Depth: seed % 3) })
                {
                    var scan = rig.Scan(direction, readAll: true, limits: limits);
                    for (var row = 0; row < scan.Rows.Length; row++)
                    {
                        if (scan.Rows[row].Kind != SyncKind.CreateFolder) continue;
                        var path = scan.PathOf(row);
                        var inside = Enumerable.Range(0, scan.Rows.Length)
                            .Where(i => scan.PathOf(i) == path + "\\" + scan.Rows[i].Name).ToArray();
                        if (inside.Any(i => scan.Rows[i].CanRun)) continue;
                        looked++;
                        var listing = rig.Disk.List(SyncRig.Path(scan, row, source: true));
                        Assert.Equal(Enumerable.Range(0, listing.Count).Select(i => listing[i].Name).Order(StringComparer.Ordinal),
                            inside.Select(i => scan.Rows[i].Name).Order(StringComparer.Ordinal));
                        Assert.DoesNotContain(inside, i => scan.Rows[i].Kind is SyncKind.TooDeep or SyncKind.Unverified);
                    }
                }
        }
        Assert.True(looked > 0);
    }

    [Fact]
    public void CancellingThrowsAwayAllThatWasFound()
    {
        Mixed();
        var before = Disk.Snapshot();
        var lists = 0;
        _rig.Scan(list: (folder, stop) => { lists++; return _rig.List(folder, stop); });
        for (var at = 1; at <= lists; at++)
        {
            using var stop = new CancellationTokenSource();
            var seen = 0;
            var scan = _rig.Scan(stop: stop.Token, list: (folder, _) =>
            {
                if (++seen == at) stop.Cancel();
                return Disk.List(folder);
            });
            Assert.Equal(SyncState.Cancelled, scan.State);
            Assert.Empty(scan.Rows);
            Assert.Throws<InvalidOperationException>(() => _rig.Sync(scan, [0]));
        }
        Untouched(before);
    }

    [Fact]
    public void EveryCallThatFailsOrIsCancelledLeavesNothingOpenOrChanged()
    {
        Mixed();
        // A pair of folders with a difference below them, which a failure at the folders must not hide.
        Disk.AddFolder(A, "both");
        Disk.AddFolder(B, "both");
        Disk.AddFile(A + @"\both", "below", "left");
        Disk.AddFile(B + @"\both", "below", "right");
        var before = Disk.Snapshot();
        var counting = new Faulty(Disk, _rig.Log);
        var clean = _rig.Scan(engine: new(counting, counting));
        var listed = SyncRig.Described(clean);
        var runnable = SyncRig.Runnable(clean).Select(i => $"{clean.PathOf(i)}={clean.Rows[i].Kind}").ToHashSet();
        Assert.Contains(@"both\below=Replace", runnable);
        foreach (var fault in new[] { Fault.Refused, Fault.InUse, Fault.Lost })
        {
            // Some failures are only a part of the tree, which the checks below are about.
            var complete = 0;
            for (var at = 1; at <= counting.Calls; at++)
            {
                var faulty = new Faulty(Disk, _rig.Log, at, fault);
                var scan = _rig.Scan(engine: new(faulty, faulty));
                Assert.True(scan.State is SyncState.Complete or SyncState.Unavailable);
                if (scan.State == SyncState.Complete)
                {
                    complete++;
                    NothingLeftOut(scan, listed, runnable, $"{fault} at call {at}");
                }
                Untouched(before);
            }
            Assert.True(complete > 0, $"{fault}");
        }
        for (var at = 1; at <= counting.Calls; at++)
        {
            using var stop = new CancellationTokenSource();
            var number = at;
            var faulty = new Faulty(Disk, _rig.Log) { Meanwhile = call => { if (call == number) stop.Cancel(); } };
            var scan = _rig.Scan(engine: new(faulty, faulty), stop: stop.Token);
            Assert.Equal(SyncState.Cancelled, scan.State);
            Assert.Empty(scan.Rows);
            Untouched(before);
        }
    }

    // Every difference that a scan without a fault lists is still listed, or it or a folder above it is listed as
    // one that cannot be run. Nothing can be run that could not be run without the fault.
    private static void NothingLeftOut(SyncScan scan, string[] listed, HashSet<string> runnable, string when)
    {
        var rows = Enumerable.Range(0, scan.Rows.Length).ToDictionary(scan.PathOf, i => scan.Rows[i]);
        foreach (var line in listed)
        {
            var path = line[..line.LastIndexOf('=')];
            var told = rows.ContainsKey(path);
            for (var end = path.LastIndexOf('\\'); !told && end > 0; end = path.LastIndexOf('\\', end - 1))
                told = rows.TryGetValue(path[..end], out var above) && !above.CanRun;
            Assert.True(told, $"{when}: left out {line}");
        }
        foreach (var i in SyncRig.Runnable(scan))
            Assert.Contains($"{scan.PathOf(i)}={scan.Rows[i].Kind}", runnable);
    }
}

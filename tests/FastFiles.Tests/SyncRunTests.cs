using System.Diagnostics;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class SyncRunTests
{
    private const string A = SyncRig.A, B = SyncRig.B;

    private static readonly string[] Names = ["a", "A", "b", "c.txt", "d", "e", "f"];
    private static readonly string[] Contents = ["", "one", "two", "three", "a longer content"];

    private static void Grow(Random random, SyncRig rig, string left, string right, int depth)
    {
        foreach (var name in Names.OrderBy(_ => random.Next()))
        {
            var sides = random.Next(5);
            if (sides == 0) continue;
            var folder = depth < 3 && random.Next(4) == 0;
            FakeFiles.Node? first = null;
            if (left.Length > 0 && sides != 2 && rig.Disk.Find(left + "\\" + name) is null)
                first = rig.Disk.Add(left, name, folder, folder ? "" : Contents[random.Next(Contents.Length)]);
            var otherFolder = random.Next(10) == 0 ? !folder : folder;
            FakeFiles.Node? second = null;
            if (right.Length > 0 && sides != 1 && rig.Disk.Find(right + "\\" + name) is null)
            {
                second = rig.Disk.Add(right, name, otherFolder,
                    otherFolder ? "" : Contents[random.Next(Contents.Length)]);
                if (first is not null && random.Next(3) == 0) second.Modified = first.Modified;
            }
            foreach (var node in new[] { first, second })
                if (node is { IsFolder: false } && random.Next(12) == 0) node.Attributes |= FileAttributes.ReadOnly;
            var below = first is { IsFolder: true } ? left + "\\" + name : "";
            var other = second is { IsFolder: true } ? right + "\\" + name : "";
            if (below.Length > 0 || other.Length > 0) Grow(random, rig, below, other, depth + 1);
        }
    }

    internal static SyncRig Tree(int seed)
    {
        var rig = new SyncRig();
        Grow(new Random(seed), rig, A, B, 0);
        return rig;
    }

    private static string Content(string line) => line[..line.IndexOf('|')];

    /// <summary>
    /// Nothing is gone, and each name that is new or different is the target of a row that was asked for and holds
    /// exactly what its source held.
    /// </summary>
    private static void OnlyTheAsked(SyncRig rig, SyncScan scan, int[] rows, SortedDictionary<string, string> before)
    {
        var after = rig.Disk.Snapshot();
        var targets = rows.ToDictionary(row => SyncRig.Path(scan, row, source: false), StringComparer.Ordinal);
        Assert.All(before.Keys, path => Assert.True(after.ContainsKey(path), "gone: " + path));
        foreach (var (path, now) in after)
        {
            if (before.TryGetValue(path, out var was) && was == now) continue;
            Assert.True(targets.TryGetValue(path, out var row), "changed without being asked: " + path);
            if (scan.Rows[row].Kind == SyncKind.CreateFolder) Assert.StartsWith("<folder>", now);
            else
            {
                // A source whose name only changed its case is still that file, and is added as it was listed.
                var from = SyncRig.Path(scan, row, source: true);
                var held = before.Single(p => p.Key.Equals(from, StringComparison.OrdinalIgnoreCase)).Value;
                Assert.Equal(Content(held), Content(now));
            }
            if (scan.Rows[row].Kind != SyncKind.Replace) Assert.False(before.ContainsKey(path), "overwritten: " + path);
        }
    }

    /// <summary>
    /// What the result says of each row is what is on the disk: a complete one holds what its source holds, and one
    /// that was not done or not started is as it was before the run. Nothing is said of a result that is not known.
    /// </summary>
    /// <param name="changedMeanwhile">Paths that another program wrote during the run.</param>
    private static void AsTold(SyncRig rig, SyncScan scan, SyncResult result, SortedDictionary<string, string> before,
        params string[] changedMeanwhile)
    {
        var after = rig.Disk.Snapshot();
        foreach (var item in result.Items)
        {
            var target = SyncRig.Path(scan, item.Row, source: false);
            var folder = scan.Rows[item.Row].Kind == SyncKind.CreateFolder;
            if (item.Outcome is SyncOutcome.Done or SyncOutcome.DoneWhileOpen)
            {
                Assert.True(after.TryGetValue(target, out var now), "told as done, not there: " + target);
                if (folder) Assert.StartsWith("<folder>", now);
                else
                {
                    var from = SyncRig.Path(scan, item.Row, source: true);
                    if (changedMeanwhile.Contains(from) || changedMeanwhile.Contains(target)) continue;
                    var held = after.Single(p => p.Key.Equals(from, StringComparison.OrdinalIgnoreCase)).Value;
                    Assert.Equal(Content(held), Content(now));
                }
            }
            else if (item.Outcome is SyncOutcome.NotDone or SyncOutcome.NotStarted && !changedMeanwhile.Contains(target))
                Assert.Equal((target, before.GetValueOrDefault(target)), (target, after.GetValueOrDefault(target)));
        }
    }

    [Fact]
    public void RunningAllOfRandomTreesLeavesNothingToRunAndTheSourceAsItWas()
    {
        var ran = new int[3];
        for (var seed = 0; seed < 320; seed++)
            foreach (var direction in new[] { SyncDirection.LeftToRight, SyncDirection.RightToLeft, SyncDirection.Both })
            {
                var rig = Tree(seed);
                var readAll = seed % 2 == 0;
                var scan = rig.Scan(direction, readAll);
                // Every scan is checked to be consistent, so these only have to be made.
                rig.Scan(direction, readAll, limits: new(Folders: 1 + seed % 5));
                rig.Scan(direction, readAll, limits: new(Visited: 1 + seed % 23));
                rig.Scan(direction, readAll, limits: new(Runnable: seed % 7, Others: seed % 3));
                rig.Scan(direction, readAll, limits: new(Depth: seed % 3));
                var rows = SyncRig.Runnable(scan);
                if (rows.Length == 0) continue;
                var before = rig.Disk.Snapshot();
                var result = rig.Sync(scan);
                Assert.True(result.Whole, $"seed {seed} {direction}: " + string.Join(", ",
                    result.Items.Where(i => i.Outcome != SyncOutcome.Done).Select(i => $"{scan.PathOf(i.Row)} {i.Reason}")));
                OnlyTheAsked(rig, scan, rows, before);
                AsTold(rig, scan, result, before);
                Assert.All(rows, row => Assert.True(rig.Disk.Snapshot().ContainsKey(SyncRig.Path(scan, row, source: false))));
                if (direction == SyncDirection.Both) Assert.DoesNotContain(scan.Rows, row => row.Kind == SyncKind.Replace);
                Assert.Empty(SyncRig.Runnable(rig.Scan(direction, readAll)));
                Assert.Equal(0, rig.Disk.OpenHandles);
                ran[(int)direction - 1] += rows.Length;
            }
        Assert.All(ran, count => Assert.True(count > 1000, count.ToString()));
    }

    // What another program can do between the scan and the run.
    private static void Disturb(Random random, SyncRig rig, SyncScan scan, int row)
    {
        var source = SyncRig.Path(scan, row, source: true);
        var target = SyncRig.Path(scan, row, source: false);
        var file = random.Next(2) == 0 ? rig.Disk.Find(source) : rig.Disk.Find(target);
        var parent = target[..target.LastIndexOf('\\')];
        switch (random.Next(8))
        {
            case 0 when file is { IsFolder: false }:
                file.Data = Encoding.UTF8.GetBytes("changed meanwhile");
                file.Modified = rig.Disk.Now();
                break;
            case 1 when file is { IsFolder: false }: file.Id += 100_000; break;
            case 2 when file is { IsFolder: false }: file.Attributes ^= FileAttributes.Hidden; break;
            case 3 when file is { IsFolder: false }: file.Name = file.Name.ToUpperInvariant() == file.Name
                ? file.Name.ToLowerInvariant() : file.Name.ToUpperInvariant(); break;
            case 4 when rig.Disk.Find(target) is null && rig.Disk.Find(parent) is { IsFolder: true }:
                rig.Disk.AddFile(parent, target[(parent.Length + 1)..], "somebody else's");
                break;
            case 5 when rig.Disk.Find(source) is { IsFolder: false } gone: FakeFiles.Remove(gone); break;
            case 6 or 7 when parent != A && parent != B && rig.Disk.Find(parent) is { IsFolder: true } folder:
                var above = folder.Parent!.Path;
                var name = folder.Name;
                folder.Name = "moved-" + folder.Id;
                var fresh = rig.Disk.AddFolder(above, name);
                if (random.Next(2) == 0) break;
                rig.Disk.MakeJunction(fresh, rig.Disk.Find(@"C:\far")!);
                break;
        }
    }

    [Fact]
    public void OnlyWhatWasAskedForAndIsAsItWasIsWritten()
    {
        int done = 0, refused = 0, unknown = 0;
        for (var seed = 0; seed < 600; seed++)
        {
            var random = new Random(seed * 7919);
            var rig = Tree(seed);
            rig.Disk.AddFolder(@"C:\", "far");
            rig.Disk.AddFile(@"C:\far", "a", "far away");
            var direction = (SyncDirection)(1 + seed % 3);
            var scan = rig.Scan(direction, readAll: true);
            var picked = new HashSet<int>();
            foreach (var row in SyncRig.Runnable(scan))
                if (random.Next(3) > 0 && (scan.FolderRowOf(row) is not { } made || picked.Contains(made))) picked.Add(row);
            if (picked.Count == 0) continue;
            var rows = picked.OrderBy(_ => random.Next()).ToArray();
            // Also rows that were not asked for are disturbed.
            foreach (var row in SyncRig.Runnable(scan))
                if (random.Next(5) == 0) Disturb(random, rig, scan, row);
            var before = rig.Disk.Snapshot();
            var result = rig.Sync(scan, rows);
            Assert.Equal(rows, result.Items.Select(item => item.Row));
            OnlyTheAsked(rig, scan, rows, before);
            AsTold(rig, scan, result, before);
            var after = rig.Disk.Snapshot();
            foreach (var item in result.Items)
            {
                if (item.Outcome == SyncOutcome.Done)
                {
                    done++;
                    Assert.True(after.ContainsKey(SyncRig.Path(scan, item.Row, source: false)), $"seed {seed}");
                }
                else if (item.Outcome is SyncOutcome.NotDone or SyncOutcome.NotStarted) refused++;
                else if (item.Outcome == SyncOutcome.Unknown) unknown++;
            }
            Assert.All(after.Keys.Where(path => path.StartsWith(@"C:\far\", StringComparison.Ordinal)),
                path => Assert.Equal(before[path], after[path]));
            Assert.Equal(0, rig.Disk.OpenHandles);
        }
        Assert.True(done > 500 && refused > 200, $"{done} {refused}");
        // No call fails here, so every result is known.
        Assert.Equal(0, unknown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARunWithTheRootOfADiskOnOneSideAddsReplacesAndMakesFolders(bool rootIsTarget)
    {
        const string disk = @"D:\";
        var rig = new SyncRig();
        rig.Disk.AddVolume(disk, 2);
        var (source, target) = rootIsTarget ? (A, disk) : (disk, B);
        rig.Disk.AddFile(source, "add", "new file");
        rig.Disk.AddFile(source, "change", "new content");
        rig.Disk.AddFile(target, "change", "old");
        rig.Disk.AddFolder(source, "made");
        rig.Disk.AddFile(source.TrimEnd('\\') + @"\made", "inner", "inside");
        var scan = rig.Scan(left: source, right: target);
        var rows = SyncRig.Runnable(scan);
        Assert.Equal(["add=Add", "change=Replace", "made=CreateFolder", @"made\inner=Add"], SyncRig.Described(scan));
        var before = rig.Disk.Snapshot();
        var result = rig.Sync(scan);
        Assert.True(result.Whole, string.Join(", ", result.Items.Select(i => $"{scan.PathOf(i.Row)} {i.Outcome} {i.Reason}")));
        OnlyTheAsked(rig, scan, rows, before);
        AsTold(rig, scan, result, before);
        var under = target.TrimEnd('\\') + @"\";
        Assert.Equal("new content", rig.Disk.Text(rig.Node(under + "change")));
        Assert.Equal("inside", rig.Disk.Text(rig.Node(under + @"made\inner")));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    private static SyncRig Two()
    {
        var rig = new SyncRig();
        rig.Disk.AddFile(A, "add", "new file");
        rig.Disk.AddFile(A, "change", "new content");
        rig.Disk.AddFile(B, "change", "old");
        return rig;
    }

    private static int Row(SyncScan scan, string path) =>
        Enumerable.Range(0, scan.Rows.Length).Single(i => scan.PathOf(i) == path);

    [Theory]
    [InlineData("content", Reason.TargetChanged)]
    [InlineData("same stamp", Reason.TargetChanged)]
    [InlineData("another file", Reason.TargetChanged)]
    [InlineData("attributes", Reason.TargetChanged)]
    [InlineData("change time", Reason.TargetChanged)]
    [InlineData("case", Reason.TargetChanged)]
    [InlineData("read only", Reason.TargetChanged)]
    [InlineData("removed", Reason.TargetChanged)]
    [InlineData("source content", Reason.SourceChanged)]
    [InlineData("source change time", Reason.SourceChanged)]
    public void AFileThatIsNotAsItWasSeenIsNotReplaced(string what, Reason why)
    {
        var rig = Two();
        var scan = rig.Scan();
        var target = rig.Node(B + @"\change");
        var source = rig.Node(A + @"\change");
        switch (what)
        {
            case "content": target.Data = "xyz"u8.ToArray(); target.Changed = rig.Disk.Now(); break;
            case "same stamp": target.Data[0] ^= 1; break;
            case "another file": target.Id += 1000; break;
            case "attributes": target.Attributes |= FileAttributes.Hidden; break;
            case "change time": target.Changed++; break;
            case "case": target.Name = "CHANGE"; break;
            case "read only": target.Attributes |= FileAttributes.ReadOnly; break;
            case "removed": FakeFiles.Remove(target); break;
            case "source content": source.Data = "other words"u8.ToArray(); source.Modified = rig.Disk.Now(); break;
            case "source change time": source.Changed++; break;
        }
        var before = rig.Disk.Snapshot();
        var result = rig.Sync(scan);
        var item = result.Items.Single(i => i.Row == Row(scan, "change"));
        Assert.Equal((SyncOutcome.NotDone, why), (item.Outcome, item.Reason));
        Assert.Equal(SyncOutcome.Done, result.Items.Single(i => i.Row == Row(scan, "add")).Outcome);
        Assert.False(result.Whole);
        OnlyTheAsked(rig, scan, [Row(scan, "add")], before);
        AsTold(rig, scan, result, before);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(SyncDirection.LeftToRight, "bytes")]
    [InlineData(SyncDirection.RightToLeft, "bytes")]
    [InlineData(SyncDirection.RightToLeft, "name")]
    [InlineData(SyncDirection.LeftToRight, "boundary")]
    [InlineData(SyncDirection.LeftToRight, "empty")]
    public void OnlyTheOldStreamsSeenInTheScanMayBeReplaced(SyncDirection direction, string change)
    {
        const string first = ":a:$DATA", last = ":z:$DATA";
        var rig = new SyncRig();
        var toRight = direction == SyncDirection.LeftToRight;
        var source = rig.Disk.AddFile(toRight ? A : B, "one", "new");
        var target = rig.Disk.AddFile(toRight ? B : A, "one", "old");
        target.Streams[last] = [3];
        target.Streams[first] = [1, 2];
        var scan = rig.Scan(direction, readAll: true);
        var row = Assert.Single(scan.Rows);
        Assert.Equal((SyncKind.Replace, toRight), (row.Kind, row.ToRight));
        Assert.Equal(0, rig.Disk.OpenHandles);
        switch (change)
        {
            case "bytes": target.Streams[first][0] ^= 1; break;
            case "name": target.Streams[":b:$DATA"] = target.Streams[first]; target.Streams.Remove(first); break;
            case "boundary": target.Streams[first] = [1]; target.Streams[last] = [2, 3]; break;
            case "empty": target.Streams[":empty:$DATA"] = []; break;
        }
        Assert.True(rig.Disk.LookAt(target.Path, out var now).Ok);
        Assert.Equal(row.Target, now);
        var before = rig.Disk.Snapshot();
        var result = Assert.Single(rig.Sync(scan).Items);
        Assert.Equal((SyncOutcome.NotDone, Reason.TargetChanged), (result.Outcome, result.Reason));
        Assert.Equal(before, rig.Disk.Snapshot());
        Assert.Same(source, rig.Node(source.Path));
        Assert.Same(target, rig.Node(target.Path));
        Assert.Empty(rig.Log.Records);
        Assert.Empty(rig.Disk.Changes);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void ASecondPlanAlsoChecksTheTargetAsSeenInTheScan()
    {
        var rig = Two();
        var target = rig.Node(B + @"\change");
        var scan = rig.Scan();
        rig.Disk.AddFile(B, "add", "appeared"); // Drop this item and prepare the rest again.
        var changed = false;
        var calls = new Faulty(rig.Disk, new SyncRig.Untouched());
        calls.OpeningContent = (file, key) =>
        {
            if (changed || key.Length != 0 || file is not FakeFiles.Handle guard || guard.Node != target) return;
            guard.OnClose += () => { target.Data[0] ^= 1; changed = true; };
        };
        var result = rig.Run.RunSync(scan, SyncRig.Runnable(scan), new(calls, calls), null, default);
        Assert.True(changed);
        Assert.Equal(Reason.NameTaken, result.Items.Single(i => i.Row == Row(scan, "add")).Reason);
        var item = result.Items.Single(i => i.Row == Row(scan, "change"));
        Assert.Equal((SyncOutcome.NotDone, Reason.TargetChanged), (item.Outcome, item.Reason));
        Assert.Equal("nld", rig.Disk.Text(rig.Node(B + @"\change")));
        Assert.Equal("new content", rig.Disk.Text(rig.Node(A + @"\change")));
        Assert.Equal("appeared", rig.Disk.Text(rig.Node(B + @"\add")));
        Assert.Empty(rig.Log.Records);
        Assert.Empty(rig.Disk.Changes);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void ANameThatAppearsAfterThePlanIsNotReplaced()
    {
        var rig = Two();
        var scan = rig.Scan();
        var appeared = false;
        var journal = new Listening(rig.Log, _ =>
        {
            if (appeared) return;
            appeared = true;
            rig.Disk.AddFile(B, "add", "somebody else's");
        });
        var result = new FileOperations(rig.Disk, journal).RunSync(scan, [Row(scan, "add")], rig.Checking, null, default);
        Assert.True(appeared);
        Assert.Equal((SyncOutcome.NotDone, Reason.NameTaken), (result.Items[0].Outcome, result.Items[0].Reason));
        Assert.Equal("somebody else's", rig.Disk.Text(rig.Node(B + @"\add")));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    private sealed class Listening(IOperationJournal journal, Action<JournalRecord> before) : IOperationJournal
    {
        public void Write(JournalRecord record)
        {
            before(record);
            journal.Write(record);
        }
    }

    // Another program strikes before any one of the calls of the run, those of both preparations among them.
    [Theory]
    [InlineData("target")]
    [InlineData("source")]
    [InlineData("new name")]
    public void WhateverChangesDuringTheRunNothingUnagreedIsReplaced(string what)
    {
        SyncRig Make()
        {
            var rig = Two();
            rig.Disk.AddFile(A, "other", "more");
            rig.Disk.AddFile(B, "other", "less!");
            rig.Disk.AddFile(A, "stale", "fresh words");
            rig.Disk.AddFile(B, "stale", "x");
            return rig;
        }

        var struck = new List<int>();
        int Once(int at)
        {
            var rig = Make();
            var scan = rig.Scan();
            // One item is stale from the start, so that the rest is prepared a second time.
            rig.Node(B + @"\stale").Changed++;
            var agreed = "agreed";
            var before = rig.Disk.Snapshot();
            var faulty = new Faulty(rig.Disk, rig.Log);
            faulty.Meanwhile = call =>
            {
                if (call != at) return;
                // Between the last look and the rename a change to the old file is lost, which is accepted.
                if (what == "target" && faulty.Names[^1] == "Replace") return;
                if (what == "new name")
                {
                    if (rig.Disk.Find(B + @"\add") is null)
                    {
                        rig.Disk.AddFile(B, "add", agreed = "somebody else's");
                        struck.Add(at);
                    }
                    return;
                }
                if (rig.Disk.Find((what == "target" ? B : A) + @"\change") is not { } node
                    || !FakeFiles.Allows(node, FakeFiles.Right.Write)) return;
                node.Data = Encoding.UTF8.GetBytes(agreed = "somebody else's");
                node.Changed = node.Modified = rig.Disk.Now();
                struck.Add(at);
            };
            var result = new FileOperations(faulty, faulty).RunSync(scan, SyncRig.Runnable(scan),
                new FileOperations(faulty, new SyncRig.Untouched()), null, default);
            // What the other program wrote is not as it was before, whatever the run did.
            AsTold(rig, scan, result, before, agreed == "agreed" ? []
                : what == "new name" ? [B + @"\add"] : [(what == "target" ? B : A) + @"\change"]);
            var change = rig.Disk.Text(rig.Node(B + @"\change"));
            var copied = result.Items.Single(i => i.Row == Row(scan, "change")).Outcome == SyncOutcome.Done;
            if (what == "source")
            {
                // All of one or of the other; done is what the source held when it was copied, never a mixture.
                Assert.Contains(change, new[] { "old", "new content", agreed });
                if (agreed == "agreed") Assert.Equal(copied ? "new content" : "old", change);
                else if (copied) Assert.Contains(change, new[] { "new content", agreed });
                else Assert.Equal("old", change);
            }
            if (what == "target" && agreed != "agreed")
            {
                var now = rig.Disk.Text(rig.Node(B + @"\change"));
                // Changed before it was replaced it stays; changed afterwards it is the other program's.
                Assert.Equal(agreed, now);
            }
            if (what == "new name" && agreed != "agreed") Assert.Equal(agreed, rig.Disk.Text(rig.Node(B + @"\add")));
            Assert.Equal("x", rig.Disk.Text(rig.Node(B + @"\stale")));
            Assert.Equal(0, rig.Disk.OpenHandles);
            return faulty.Calls;
        }

        var calls = Once(0);
        for (var at = 1; at <= calls; at++)
        {
            try { Once(at); }
            catch (Exception e) { Assert.Fail($"call {at}: {e.Message}"); }
        }
        // The other program got its way early in the run and late in it, not only in calls where it could do nothing.
        // A new name is free only until the run takes it itself, which it does before it replaces anything.
        Assert.True(struck.Count > calls / 3, $"{struck.Count} of {calls}");
        Assert.Contains(struck, at => at <= calls / 4);
        Assert.Contains(struck, at => at > (what == "new name" ? calls / 3 : calls * 3 / 4));
    }

    [Fact]
    public void AnotherChangeBeforeTheStartIsNotToldAsAChangeOfThisItem()
    {
        var told = 0;
        for (var at = 1; at <= 200; at++)
        {
            var rig = Two();
            rig.Disk.AddFile(A, "stale", "fresh words");
            rig.Disk.AddFile(B, "stale", "x");
            var scan = rig.Scan();
            // Stale from the start, so that the rest is prepared a second time.
            rig.Node(B + @"\stale").Changed++;
            var faulty = new Faulty(rig.Disk, rig.Log);
            var moment = at;
            faulty.Meanwhile = call => { if (call == moment) rig.Node(B + @"\change").Changed++; };
            var result = rig.Run.RunSync(scan, SyncRig.Runnable(scan),
                new FileOperations(faulty, new SyncRig.Untouched()), null, default);
            var add = result.Items.Single(i => i.Row == Row(scan, "add"));
            if (add.Reason != Reason.PriorItemChanged) continue;
            told++;
            Assert.Equal(SyncOutcome.NotDone, add.Outcome);
            Assert.Equal(Reason.TargetChanged, result.Items.Single(i => i.Row == Row(scan, "change")).Reason);
            Assert.Null(rig.Disk.Find(B + @"\add"));
            Assert.Equal("old", rig.Disk.Text(rig.Node(B + @"\change")));
        }
        Assert.True(told > 0);
    }

    [Fact]
    public void ASourceThatChangedAfterItsCopyIsTheReasonThatTheRunStops()
    {
        var rig = Two();
        rig.Disk.AddFile(A, "later", "newer words");
        rig.Disk.AddFile(B, "later", "x");
        var scan = rig.Scan();
        rig.Disk.AtChange = point =>
        {
            if (point == ChangePoint.Replaced) rig.Node(A + @"\change").Changed++;
            return default;
        };
        var result = rig.Sync(scan);
        Assert.True(result.Items.Single(i => i.Row == Row(scan, "change")).SourceChangedAfter);
        Assert.Equal((true, Reason.SourceChanged), (result.Stopped, result.StopReason));
        Assert.Contains("停止原因：" + FastFiles.App.OperationText.ReasonText(Reason.SourceChanged) + "\n",
            FastFiles.App.SyncText.Summary(scan, result));
    }

    private static SyncRig Deep()
    {
        var rig = new SyncRig();
        rig.Disk.AddFolder(A, "one");
        rig.Disk.AddFolder(A + @"\one", "two");
        rig.Disk.AddFolder(A + @"\one\two", "three");
        rig.Disk.AddFile(A + @"\one", "high", "1");
        rig.Disk.AddFile(A + @"\one\two", "middle", "2");
        rig.Disk.AddFile(A + @"\one\two\three", "low", "3");
        rig.Disk.AddFolder(@"C:\", "far");
        return rig;
    }

    private sealed class Heard(Action<OperationProgress> hear) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => hear(value);
    }

    [Theory]
    [InlineData("another folder")]
    [InlineData("junction")]
    [InlineData("file")]
    public void AFolderThatIsExchangedAfterItWasMadeGetsNothing(string what)
    {
        var rig = Deep();
        var scan = rig.Scan();
        var exchanged = false;
        var progress = new Heard(_ =>
        {
            if (exchanged || rig.Disk.Find(B + @"\one\two") is not { } made || made.Open.Count > 0) return;
            exchanged = true;
            made.Name = "moved";
            if (what == "file") rig.Disk.AddFile(B + @"\one", "two", "a file");
            else
            {
                var fresh = rig.Disk.AddFolder(B + @"\one", "two");
                if (what == "junction") rig.Disk.MakeJunction(fresh, rig.Node(@"C:\far"));
            }
        });
        var result = rig.Sync(scan, progress: progress);
        Assert.True(exchanged);
        var outcomes = result.Items.ToDictionary(i => scan.PathOf(i.Row), i => (i.Outcome, i.Reason));
        foreach (var path in new[] { "one", @"one\two", @"one\high" }) Assert.Equal(SyncOutcome.Done, outcomes[path].Outcome);
        foreach (var path in new[] { @"one\two\three", @"one\two\middle", @"one\two\three\low" })
            Assert.Equal((SyncOutcome.NotDone, Reason.TargetChanged), outcomes[path]);
        Assert.Empty(rig.Node(B + @"\one\moved").Children);
        Assert.Empty(rig.Node(@"C:\far").Children);
        if (what == "another folder") Assert.Empty(rig.Node(B + @"\one\two").Children);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData("folder")]
    [InlineData("file")]
    [InlineData("junction")]
    public void ANameForANewFolderThatIsTakenIsNotUsed(string what)
    {
        var rig = Deep();
        var scan = rig.Scan();
        if (what == "file") rig.Disk.AddFile(B, "one", "taken");
        else
        {
            var taken = rig.Disk.AddFolder(B, "one");
            if (what == "junction") rig.Disk.MakeJunction(taken, rig.Node(@"C:\far"));
        }
        var before = rig.Disk.Snapshot();
        var result = rig.Sync(scan);
        Assert.Equal((SyncOutcome.NotDone, Reason.NameTaken),
            (result.Items.Single(i => i.Row == Row(scan, "one")).Outcome, result.Items.Single(i => i.Row == Row(scan, "one")).Reason));
        Assert.All(result.Items, item => Assert.Equal(SyncOutcome.NotDone, item.Outcome));
        Assert.Equal(before, rig.Disk.Snapshot());
        Assert.Empty(rig.Log.Records);
    }

    // The new folder loses its identity before the engine records it, so what was made cannot be told.
    private static (SyncScan, SyncResult) RunWithoutRecordOf(SyncRig rig, string name)
    {
        var scan = rig.Scan();
        var faulty = new Faulty(rig.Disk, rig.Log);
        var made = false;
        faulty.Meanwhile = _ =>
        {
            if (!made && faulty.Names[^1] == "Stamp" && faulty.Names.Count > 1 && rig.Disk.Find(B + "\\" + name) is { } folder)
            {
                made = true;
                folder.Id = 0;
            }
        };
        var result = new FileOperations(faulty, faulty).RunSync(scan, SyncRig.Runnable(scan), rig.Checking, null, default);
        Assert.True(made);
        Assert.Equal(0, rig.Disk.OpenHandles);
        return (scan, result);
    }

    [Fact]
    public void WithoutARecordOfTheNewFolderNothingGoesIntoIt()
    {
        var rig = Deep();
        var (scan, result) = RunWithoutRecordOf(rig, "one");
        var first = result.Items.Single(i => scan.PathOf(i.Row) == "one");
        Assert.Equal((SyncOutcome.Unknown, Reason.TargetChanged), (first.Outcome, first.Reason));
        Assert.All(result.Items.Where(i => i != first),
            item => Assert.Equal((SyncOutcome.NotDone, Reason.TargetChanged), (item.Outcome, item.Reason)));
        Assert.False(result.Stopped);
        Assert.Empty(rig.Node(B + @"\one").Children);
    }

    [Fact]
    public void AnEmptyFolderThatCannotBeConfirmedDoesNotMakeTheRunWhole()
    {
        var rig = new SyncRig();
        rig.Disk.AddFolder(A, "empty");
        rig.Disk.AddFile(A, "file", "1");
        var (scan, result) = RunWithoutRecordOf(rig, "empty");
        var folder = result.Items.Single(i => scan.PathOf(i.Row) == "empty");
        Assert.Equal((SyncOutcome.Unknown, Reason.TargetChanged), (folder.Outcome, folder.Reason));
        // It does not stop the rest.
        Assert.Equal(SyncOutcome.Done, result.Items.Single(i => i != folder).Outcome);
        Assert.False(result.Stopped);
        Assert.False(result.Whole);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASubfolderThatIsNoLongerTheOneThatWasSeenGetsNothing(bool target)
    {
        var rig = new SyncRig();
        rig.Disk.AddFolder(A, "sub");
        rig.Disk.AddFolder(B, "sub");
        rig.Disk.AddFile(A + @"\sub", "add", "1");
        rig.Disk.AddFolder(A + @"\sub", "folder");
        var scan = rig.Scan();
        var side = target ? B : A;
        rig.Node(side + @"\sub").Name = "moved";
        var fresh = rig.Disk.AddFolder(side, "sub");
        if (!target) rig.Disk.AddFile(side + @"\sub", "add", "1");
        var before = rig.Disk.Snapshot();
        var result = rig.Sync(scan);
        var file = result.Items.Single(i => i.Row == Row(scan, @"sub\add"));
        Assert.Equal((SyncOutcome.NotDone, target ? Reason.TargetChanged : Reason.SourceChanged), (file.Outcome, file.Reason));
        Assert.False(before.ContainsKey(B + @"\sub\add"));
        Assert.False(rig.Disk.Snapshot().ContainsKey(B + @"\sub\add"));
        // A folder is made only for the one that was seen in the source, in the folder that was seen in the target.
        var made = result.Items.Single(i => i.Row == Row(scan, @"sub\folder"));
        Assert.Equal((SyncOutcome.NotDone, target ? Reason.TargetChanged : Reason.SourceChanged),
            (made.Outcome, made.Reason));
        Assert.Null(rig.Disk.Find(B + @"\sub\folder"));
        AsTold(rig, scan, result, before);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("another folder")]
    [InlineData("a file")]
    public void AFolderThatIsNoLongerInTheSourceIsNotMade(string now)
    {
        var rig = new SyncRig();
        rig.Disk.AddFolder(A, "empty");
        rig.Disk.AddFolder(A + @"\empty", "below");
        rig.Disk.AddFile(A, "beside", "1");
        var scan = rig.Scan();
        FakeFiles.Remove(rig.Node(A + @"\empty"));
        if (now == "another folder") rig.Disk.AddFolder(A, "empty");
        else if (now == "a file") rig.Disk.AddFile(A, "empty", "1");
        var before = rig.Disk.Snapshot();
        var result = rig.Sync(scan);
        var made = result.Items.Single(i => i.Row == Row(scan, "empty"));
        Assert.Equal((SyncOutcome.NotDone, Reason.SourceChanged), (made.Outcome, made.Reason));
        var below = result.Items.Single(i => i.Row == Row(scan, @"empty\below"));
        Assert.Equal((SyncOutcome.NotDone, Reason.SourceChanged), (below.Outcome, below.Reason));
        Assert.Null(rig.Disk.Find(B + @"\empty"));
        // What is beside it is not held back by it.
        Assert.Equal(SyncOutcome.Done, result.Items.Single(i => i.Row == Row(scan, "beside")).Outcome);
        Assert.False(result.Whole);
        Assert.NotEqual("同步完成", FastFiles.App.SyncText.Title(result));
        AsTold(rig, scan, result, before);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARootThatIsExchangedStopsTheRun(bool target)
    {
        var rig = Two();
        var scan = rig.Scan();
        rig.Node(target ? B : A).Name = "moved";
        rig.Disk.AddFolder(@"C:\", target ? "brook" : "meadow");
        var before = rig.Disk.Snapshot();
        var result = rig.Sync(scan);
        Assert.Equal((true, false, target ? Reason.TargetChanged : Reason.SourceChanged),
            (result.Stopped, result.Cancelled, result.StopReason));
        Assert.All(result.Items, item => Assert.Equal(SyncOutcome.NotStarted, item.Outcome));
        Assert.Equal(before, rig.Disk.Snapshot());
        Assert.Empty(rig.Log.Records);
    }

    [Fact]
    public void WhatIsAskedForIsCheckedBeforeAnythingIsDone()
    {
        var rig = Deep();
        rig.Disk.AddFile(B, "extra", "1");
        var scan = rig.Scan();
        var before = rig.Disk.Snapshot();
        var all = SyncRig.Runnable(scan);
        foreach (var rows in new int[][] { [], [all[0], all[0]], [-1], [scan.Rows.Length], [Row(scan, "extra")],
            [Row(scan, @"one\high")], [Row(scan, "one"), Row(scan, @"one\two\three")] })
            Assert.Throws<ArgumentException>(() => rig.Sync(scan, rows));
        Assert.Equal(before, rig.Disk.Snapshot());
        Assert.Empty(rig.Log.Records);
        // A refused call does not use up the scan; a run does.
        var asked = all.ToArray();
        var result = rig.Sync(scan, asked, new Heard(_ => Array.Fill(asked, 0)));
        Assert.True(result.Whole);
        Assert.Equal(all, result.Items.Select(item => item.Row));
        Assert.Throws<InvalidOperationException>(() => rig.Sync(scan, all));
        Assert.Throws<InvalidOperationException>(() => rig.Sync(rig.Scan(SyncDirection.Unspecified), [0]));
    }

    [Fact]
    public void OnlyAFileThatWasChosenToBeReplacedIsAnsweredWithOverwrite()
    {
        var rig = Two();
        var plan = rig.Checking.PrepareInteractive(
            new(OperationKind.Copy, rig.Disk.Choose(A, "add", "change"), B, null), default);
        Assert.Empty(FileOperations.Overwrites(plan, [SyncKind.Add, SyncKind.Add]));
        Assert.Equal([1], FileOperations.Overwrites(plan, [SyncKind.Add, SyncKind.Replace]).Keys);
    }

    [Theory]
    [InlineData(Outcome.Done, Reason.None, "", SyncOutcome.Done, false)]
    [InlineData(Outcome.Done, Reason.CopiedWhileOpen, "", SyncOutcome.DoneWhileOpen, false)]
    [InlineData(Outcome.Done, Reason.JournalFailed, "", SyncOutcome.Done, true)]
    [InlineData(Outcome.Failed, Reason.JournalFailed, "", SyncOutcome.NotDone, true)]
    [InlineData(Outcome.Done, Reason.None, "not recorded", SyncOutcome.Done, true)]
    [InlineData(Outcome.Unknown, Reason.None, "not recorded", SyncOutcome.Unknown, true)]
    [InlineData(Outcome.Done, Reason.None, "source changed", SyncOutcome.Done, true)]
    [InlineData(Outcome.Failed, Reason.PriorSourceChanged, "", SyncOutcome.NotStarted, true)]
    [InlineData(Outcome.Failed, Reason.SystemError, "temp left", SyncOutcome.NotDone, true)]
    [InlineData(Outcome.Done, Reason.None, "retention", SyncOutcome.Done, true)]
    [InlineData(Outcome.Unknown, Reason.SystemError, "", SyncOutcome.Unknown, true)]
    [InlineData(Outcome.CopiedSourceKept, Reason.None, "", SyncOutcome.Unknown, true)]
    [InlineData(Outcome.Failed, Reason.ConnectionLost, "", SyncOutcome.NotDone, true)]
    [InlineData(Outcome.Failed, Reason.DiskFull, "", SyncOutcome.NotDone, true)]
    [InlineData(Outcome.Refused, Reason.NotConfirmed, "", SyncOutcome.NotDone, true)]
    [InlineData(Outcome.Done, Reason.None, "worker", SyncOutcome.Done, true)]
    [InlineData(Outcome.Cancelled, Reason.Cancelled, "", SyncOutcome.NotDone, true)]
    [InlineData(Outcome.Skipped, Reason.None, "", SyncOutcome.NotDone, false)]
    [InlineData(Outcome.Refused, Reason.NameTaken, "", SyncOutcome.NotDone, false)]
    [InlineData(Outcome.Failed, Reason.SystemError, "", SyncOutcome.NotDone, false)]
    public void TheTableOfWhatStops(Outcome outcome, Reason reason, string with, SyncOutcome counted, bool stops)
    {
        var result = new ItemResult(0, outcome, reason, 0, null)
        {
            NotRecorded = with == "not recorded", SourceChangedAfterCopy = with == "source changed",
            TempLeft = with == "temp left" ? "~ff-left.tmp" : null,
            Retention = with == "retention" ? new FolderRetention("kept", null, null) : null,
        };
        Assert.Equal((counted, stops), FileOperations.Judge(result, with == "worker"));
    }

    private static SyncRig Mixture()
    {
        var rig = new SyncRig();
        rig.Disk.AddFile(A, "add", "added file");
        rig.Disk.AddFile(A, "change", "new content of change");
        rig.Disk.AddFile(B, "change", "old");
        rig.Disk.AddFolder(A, "sub");
        rig.Disk.AddFile(A + @"\sub", "inner", "inner file");
        rig.Disk.AddFile(A + @"\sub", "second", "second file");
        return rig;
    }

    // Each name holds what it held or all of its source; only a temporary file may be left over.
    private static void Whole(SyncRig rig, SortedDictionary<string, string> before)
    {
        var after = rig.Disk.Snapshot();
        foreach (var (path, was) in before)
        {
            Assert.True(after.TryGetValue(path, out var now), "gone: " + path);
            if (path.StartsWith(A, StringComparison.Ordinal) || !path.EndsWith(@"\change", StringComparison.Ordinal))
                Assert.Equal(was, now);
            else Assert.Contains(Content(now), new[] { Content(was), Content(before[A + @"\change"]) });
        }
        foreach (var (path, now) in after)
        {
            if (before.ContainsKey(path) || path.EndsWith(".tmp", StringComparison.Ordinal) || now.StartsWith("<folder>")) continue;
            Assert.Equal(Content(before[A + path[B.Length..]]), Content(now));
        }
    }

    // A temporary file that a run leaves is told with its full path, and what is told as left is there. Gives the number
    // of temporary files that are left.
    private static int LeftBehind(SyncRig rig, SyncResult result, SortedDictionary<string, string> before)
    {
        var temporary = rig.Disk.Snapshot().Keys
            .Where(path => path.EndsWith(".tmp", StringComparison.Ordinal) && !before.ContainsKey(path)).ToArray();
        var told = result.Items.Select(item => item.Left).OfType<string>().ToArray();
        Assert.All(temporary, path => Assert.Contains(path, told));
        // With the connection gone nobody can look whether the file was made or removed, so it is told as left though
        // it may not be there. That is the only case in which the place can be empty.
        foreach (var item in result.Items.Where(item => item.Left is not null && item.Reason != Reason.ConnectionLost))
            Assert.True(rig.Disk.Find(item.Left!) is not null, $"told as left, not there: {item.Outcome} {item.Reason} {item.Left}");
        return temporary.Length;
    }

    // Which part of a run the call that is being made belongs to.
    private static string Part()
    {
        var stack = new StackTrace().ToString();
        if (stack.Contains("SyncRunner.StillAt", StringComparison.Ordinal))
            return stack.Contains("SyncRunner.Make", StringComparison.Ordinal) ? "the source folder" : "the roots";
        if (stack.Contains(".PrepareInteractive(", StringComparison.Ordinal)) return "preparing";
        return stack.Contains("SyncRunner.Execute", StringComparison.Ordinal) ? "running" : "another";
    }

    [Theory]
    [InlineData("")]
    [InlineData("CrashBefore")]
    [InlineData("CrashAfter")]
    [InlineData("Refused")]
    [InlineData("InUse")]
    [InlineData("DiskFull")]
    [InlineData("Lost")]
    [InlineData("LostAfter")]
    [InlineData("LostFrom")]
    public void EveryCallOfARunCanFailOrBeCancelled(string how)
    {
        // Without a fault the run is cancelled at each call instead.
        Fault? fault = how.Length == 0 ? null : Enum.Parse<Fault>(how);
        var temporary = 0;
        var cancelledIn = new Dictionary<string, int>();
        (Faulty, SyncResult) Once(int at)
        {
            var rig = Mixture();
            var scan = rig.Scan();
            var before = rig.Disk.Snapshot();
            using var stop = new CancellationTokenSource();
            var faulty = new Faulty(rig.Disk, rig.Log, fault is null ? 0 : at, fault ?? default);
            string? part = null;
            if (fault is null) faulty.Meanwhile = call =>
            {
                if (call != at) return;
                part = Part();
                stop.Cancel();
            };
            var result = new FileOperations(faulty, faulty).RunSync(scan, SyncRig.Runnable(scan),
                new FileOperations(faulty, new SyncRig.Untouched()), null, stop.Token);
            if (part is not null)
            {
                cancelledIn[part] = cancelledIn.GetValueOrDefault(part) + 1;
                // A cancelled run says so; it is only whole when everything was done before it could be stopped.
                Assert.DoesNotContain(result.Items, item => item.Reason == Reason.SystemError);
                if (!result.Whole)
                    Assert.Equal((true, true, Reason.Cancelled), (result.Cancelled, result.Stopped, result.StopReason));
                else Assert.All(result.Items, item => Assert.Equal(SyncOutcome.Done, item.Outcome));
                // Nothing is changed by looking and preparing, so a cancel there always stops the run.
                if (part is "preparing" or "the source folder") Assert.True(result.Cancelled, part);
            }
            Assert.Equal(0, rig.Disk.OpenHandles);
            Whole(rig, before);
            // A program that ended tells nothing, also not where it left a temporary file.
            if (!faulty.Crashed)
            {
                AsTold(rig, scan, result, before);
                temporary += LeftBehind(rig, result, before);
            }
            return (faulty, result);
        }

        var (counted, clean) = Once(0);
        Assert.True(clean.Whole);
        for (var at = 1; at <= counted.Calls; at++)
        {
            try { Once(at); }
            catch (Exception e) { Assert.Fail($"{fault} at call {at} ({counted.Names[at - 1]}): {e.Message}"); }
        }
        // A connection that stays lost cannot take back what was begun, so this case has to be among them.
        if (fault == Fault.LostFrom) Assert.True(temporary > 0);
        if (fault is null)
            Assert.All(new[] { "the source folder", "preparing", "running" },
                part => Assert.True(cancelledIn.GetValueOrDefault(part) > 0, part));
    }

    [Fact]
    public void ACancelWhileTheSourceFolderIsLookedAtIsNotToldAsAChange()
    {
        var rig = Mixture();
        var scan = rig.Scan();
        using var stop = new CancellationTokenSource();
        var faulty = new Faulty(rig.Disk, rig.Log);
        faulty.Meanwhile = _ =>
        {
            if (stop.IsCancellationRequested || Part() != "the source folder") return;
            // The look then fails, and the cancel is what counts.
            FakeFiles.Remove(rig.Node(A + @"\sub"));
            stop.Cancel();
        };
        var result = new FileOperations(faulty, faulty).RunSync(scan, SyncRig.Runnable(scan),
            new FileOperations(faulty, new SyncRig.Untouched()), null, stop.Token);
        Assert.Equal((true, true, Reason.Cancelled), (result.Cancelled, result.Stopped, result.StopReason));
        var folder = result.Items.Single(i => i.Row == Row(scan, "sub"));
        Assert.Equal((SyncOutcome.NotStarted, Reason.Cancelled), (folder.Outcome, folder.Reason));
        Assert.Null(rig.Disk.Find(B + @"\sub"));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    // Before the rename nothing is done; after it only the answer is wrong, which a look settles.
    [Theory]
    [InlineData(ChangePoint.Replace, false)]
    [InlineData(ChangePoint.Replaced, true)]
    public void AFailingRenameLeavesOneOfTheTwoContents(ChangePoint point, bool done)
    {
        var rig = Mixture();
        var scan = rig.Scan();
        var before = rig.Disk.Snapshot();
        rig.Disk.AtChange = at => at == point ? new(FsKind.Other, 1) : default;
        var result = rig.Sync(scan);
        Assert.Contains(point, rig.Disk.Changes);
        var item = result.Items.Single(i => i.Row == Row(scan, "change"));
        Assert.Equal(done, item.Outcome == SyncOutcome.Done);
        Whole(rig, before);
        AsTold(rig, scan, result, before);
        LeftBehind(rig, result, before);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    private sealed class Failing(int at) : IOperationJournal
    {
        public int Writes;
        public Action<int>? Written;
        public readonly MemoryJournal Log = new();
        public void Write(JournalRecord record)
        {
            if (++Writes >= at) throw new IOException("full");
            Log.Write(record);
            Written?.Invoke(Writes);
        }
    }

    [Fact]
    public void OnceTheJournalFailsNoNameIsChangedAnyMore()
    {
        var total = new Failing(int.MaxValue);
        var rig = Mixture();
        var scan = rig.Scan();
        Assert.True(new FileOperations(rig.Disk, total).RunSync(scan, SyncRig.Runnable(scan), rig.Checking, null, default).Whole);
        for (var at = 1; at <= total.Writes; at++)
        {
            rig = Mixture();
            scan = rig.Scan();
            var before = rig.Disk.Snapshot();
            var journal = new Failing(at);
            var last = before;
            journal.Written = _ => last = rig.Disk.Snapshot();
            var result = new FileOperations(rig.Disk, journal).RunSync(scan, SyncRig.Runnable(scan), rig.Checking, null, default);
            Assert.True(result.Stopped, $"write {at}");
            Assert.Equal(Reason.JournalFailed, result.StopReason);
            Whole(rig, before);
            LeftBehind(rig, result, before);
            var after = rig.Disk.Snapshot();
            // After the failed write at most the change that was recorded as intended by the writes before it is there.
            var changed = after.Where(p => !p.Key.EndsWith(".tmp", StringComparison.Ordinal)
                && (!last.TryGetValue(p.Key, out var was) || was != p.Value)).Select(p => p.Key).ToArray();
            Assert.True(changed.Length <= 1, $"write {at}: {string.Join(", ", changed)}");
            Assert.Equal(0, rig.Disk.OpenHandles);
        }
    }

    private sealed class Written(TaskCompletionSource<string> ready) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) ready.TrySetResult(Encoding.ASCII.GetString(ToArray()));
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData("roots", "Planning")]
    [InlineData("prepare", "Planning")]
    [InlineData("run", "Copying")]
    public async Task AnExceptionThatEndsTheRunLeavesAReportWithoutNames(string where, string stage)
    {
        var rig = Two();
        var scan = rig.Scan();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new DiagnosticEvents(() =>
            new DiagnosticLog(@"C:\Grove\Seed", new Version(1, 2, 3), _ => new Written(received)));
        var faulty = new Faulty(rig.Disk, rig.Log);
        faulty.Meanwhile = _ =>
        {
            if (faulty.Names[^1] == (where == "roots" ? "HoldFolder" : "Open Read") && where != "run")
                throw new InvalidOperationException(B + @"\change");
        };
        // A handle that fails to close is met after the engine's own guard around each item.
        var journal = new Listening(rig.Log, _ =>
        {
            if (where != "run") return;
            foreach (var handle in rig.Node(B).Open)
                handle.OnClose = () => throw new InvalidOperationException(B + @"\change");
        });
        var result = new FileOperations(rig.Disk, journal, reports: events).RunSync(scan, SyncRig.Runnable(scan),
            new FileOperations(faulty, new SyncRig.Untouched()), null, default);
        Assert.Equal((true, Reason.SystemError), (result.Stopped, result.StopReason));
        var report = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("stage=" + stage, report);
        Assert.Contains("exception=InvalidOperationException", report);
        Assert.DoesNotContain("brook", report);
        Assert.DoesNotContain("change", report);
    }

    [Fact]
    public void AListenerThatFailsDecidesNothing()
    {
        var rig = Mixture();
        var scan = rig.Scan();
        var heard = 0;
        var result = rig.Sync(scan, progress: new Heard(_ =>
        {
            heard++;
            throw new InvalidOperationException();
        }));
        Assert.True(heard > 0);
        Assert.True(result.Whole);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    private static SyncRig Many(int count)
    {
        var rig = new SyncRig();
        for (var i = 0; i < count; i++) rig.Disk.AddFile(A, $"file{i:D4}", "content " + i);
        for (var i = 0; i < count; i += 100)
        {
            rig.Disk.AddFile(B, $"file{i:D4}", "old");
        }
        return rig;
    }

    [Fact]
    public void MoreThanABatchIsRunAsSeveralOperationsOfOneJournal()
    {
        var rig = Many(600);
        var scan = rig.Scan();
        var heard = new List<OperationProgress>();
        var result = rig.Sync(scan, progress: new Heard(heard.Add));
        Assert.True(result.Whole);
        Assert.Equal(3, rig.Log.Records.Select(r => r.Operation).Distinct().Count());
        Assert.Equal((600, 600L), (heard[^1].Number, heard[^1].Files));
        Assert.Equal(scan.ProgressBytesOf(SyncRig.Runnable(scan)), heard[^1].Bytes);
        Assert.Equal(heard.Select(h => h.Number), heard.Select(h => h.Number).Order());
        Assert.Equal(heard.Select(h => h.Bytes), heard.Select(h => h.Bytes).Order());
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void CancellingInTheSecondBatchLeavesARecordThatCanBeReadAndStartsNoMore()
    {
        var rig = Many(600);
        var scan = rig.Scan();
        using var stop = new CancellationTokenSource();
        var result = rig.Sync(scan, progress: new Heard(h => { if (h.Number == 300) stop.Cancel(); }), stop: stop.Token);
        Assert.Equal((true, true, Reason.Cancelled), (result.Stopped, result.Cancelled, result.StopReason));
        Assert.Equal(300, result.Items.Count(i => i.Outcome == SyncOutcome.Done));
        Assert.Equal(212, result.Items.Count(i => i.Outcome == SyncOutcome.NotDone));
        Assert.Equal(88, result.Items.Count(i => i.Outcome == SyncOutcome.NotStarted));
        Assert.Equal(2, rig.Log.Records.Select(r => r.Operation).Distinct().Count());
        Assert.All(rig.Log.Records.GroupBy(r => (r.Operation, r.Number)),
            item => Assert.Contains(item.Last().Step, new[] { JournalStep.Finished, JournalStep.Failed }));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void CancelledBeforeItStartsNothingIsDone()
    {
        var rig = Two();
        var scan = rig.Scan();
        var before = rig.Disk.Snapshot();
        var result = rig.Sync(scan, stop: new CancellationToken(true));
        Assert.True(result.Cancelled);
        Assert.All(result.Items, item => Assert.Equal((SyncOutcome.NotStarted, Reason.Cancelled), (item.Outcome, item.Reason)));
        Assert.Equal(before, rig.Disk.Snapshot());
    }

    [Fact]
    public void RetiringTheUndoListKeepsNothingToTakeBack()
    {
        var disk = new SyncRig();
        disk.Disk.AddFile(A, "one", "1");
        var history = new UndoHistory();
        var plan = disk.Run.Prepare(new(OperationKind.Rename, disk.Disk.Choose(A, "one"), null, "two"), default);
        Assert.True(history.Begin(plan));
        Assert.Throws<InvalidOperationException>(history.Retire);
        Assert.True(history.Finish(plan, disk.Run.Execute(plan, new(new Dictionary<int, ConflictChoice>()), null, default)));
        var row = history.Next;
        Assert.NotNull(row);
        history.Retire();
        Assert.Null(history.Next);
        Assert.Empty(history.Batch);
        Assert.False(row.Available);
    }
}

using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>A source folder, a target folder with things that must stay, and what every run of packing has to keep.</summary>
internal sealed class PackRig
{
    public const string In = @"C:\src", Out = @"C:\out", Stream = ":Zone.Identifier:$DATA", Name = "a.zip";

    public readonly FakeFiles Disk = new();
    public readonly MemoryJournal Journal = new();
    public readonly List<TimeSpan> Waits = [];
    public Func<string, CancellationToken, Listing> List;
    private SortedDictionary<string, string> _before = [];

    public PackRig()
    {
        Disk.AddFolder(@"C:\", "src");
        Disk.AddFolder(@"C:\", "out");
        Disk.AddFile(Out, "kept.txt", "kept");
        Disk.AddFolder(Out, "kept");
        List = (path, _) => Disk.List(path);
    }

    /// <summary>A small tree with a folder of content, an empty one and one with only what is left out.</summary>
    public static PackRig Tree(bool marked = false)
    {
        var rig = new PackRig();
        var first = rig.Disk.AddFile(In, "a.txt", "first content");
        if (marked) first.Streams[Stream] = Encoding.ASCII.GetBytes(ExtractRig.Mark);
        rig.Disk.AddFolder(In, "dir");
        rig.Disk.AddFile(In + @"\dir", "b.txt", "second content, longer");
        rig.Disk.AddFolder(In + @"\dir", "deep");
        rig.Disk.AddFile(In + @"\dir\deep", "c.txt", "third");
        rig.Disk.AddFolder(In + @"\dir", "empty");
        rig.Disk.AddFolder(In + @"\dir", "links");
        rig.Disk.AddFile(In + @"\dir\links", "link", "x").Attributes |= FileAttributes.ReparsePoint;
        rig.Remember();
        return rig;
    }

    public static readonly Dictionary<string, string> TreeEntries = new()
    {
        ["a.txt"] = "first content",
        ["dir/b.txt"] = "second content, longer",
        ["dir/deep/c.txt"] = "third",
        ["dir/empty/"] = "",
        ["dir/links/"] = "",
    };

    public void Remember() => _before = Disk.Snapshot();

    public void Unchanged()
    {
        Assert.Equal(_before, Disk.Snapshot());
        Assert.Empty(Journal.Records);
        Assert.Equal(0, Disk.OpenHandles);
    }

    public FileOperations Engine(IFileSystem? files = null, IOperationJournal? journal = null) =>
        new(files ?? Disk, journal ?? Journal) { Pause = Waits.Add };

    public Selection Choose(params string[] names) =>
        Disk.Choose(In, names.Length > 0 ? names : [.. Disk.Find(In)!.Children.Select(c => c.Name)]);

    public PackPlan Plan(FileOperations engine, Selection? items = null, string name = Name, CancellationToken stop = default) =>
        engine.PreparePack(items ?? Choose(), Out, name, null, stop, List);

    /// <summary>Prepare and run; null where it did not come to a run.</summary>
    public (PackPlan Plan, PackResult? Result) Pack(FileOperations engine, CancellationToken stop = default,
        Selection? items = null, IProgress<OperationProgress>? progress = null)
    {
        var plan = Plan(engine, items, stop: stop);
        return (plan, plan.Refused != Reason.None ? null : engine.RunPack(plan, progress, stop));
    }

    public PackResult Pack()
    {
        var result = Pack(Engine()).Result;
        Assert.NotNull(result);
        Kept();
        Assert.Equal(0, Disk.OpenHandles);
        return result;
    }

    /// <summary>What is new anywhere.</summary>
    public List<FakeFiles.Node> Made => [.. Disk.Snapshot().Keys.Where(p => !_before.ContainsKey(p)).Select(p => Disk.Find(p)!)];

    /// <summary>Nothing that was there is gone or different.</summary>
    public void Kept()
    {
        var after = Disk.Snapshot();
        foreach (var (path, was) in _before)
        {
            Assert.True(after.TryGetValue(path, out var now), "gone: " + path);
            Assert.Equal((path, was), (path, now));
        }
    }

    public static Dictionary<string, string> Entries(FakeFiles.Node zip)
    {
        using var archive = new ZipArchive(new MemoryStream(zip.Data), ZipArchiveMode.Read);
        return archive.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var content = new StreamReader(e.Open(), Encoding.UTF8);
            return content.ReadToEnd();
        }, StringComparer.Ordinal);
    }
}

public sealed class CreateArchiveTests
{
    private const string In = PackRig.In, Out = PackRig.Out, Stream = PackRig.Stream;

    private static FakeFiles.Node Retained(PackRig rig, PackResult result, Faulty? calls = null)
    {
        var temp = Assert.Single(rig.Made);
        var intended = Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended);
        Assert.Equal(intended.TempName, temp.Name);
        Assert.StartsWith("~ff-", temp.Name);
        Assert.Null(result.Location);
        Assert.Equal(temp.Path, result.Left);
        if (calls is not null) Assert.DoesNotContain("Delete", calls.Names);
        return temp;
    }

    private static void Same(Dictionary<string, string> expected, Dictionary<string, string> actual) =>
        Assert.Equal(expected.OrderBy(e => e.Key, StringComparer.Ordinal), actual.OrderBy(e => e.Key, StringComparer.Ordinal));

    [Fact]
    public void WhatIsChosenIsPackedAndTheJournalTellsIt()
    {
        var rig = PackRig.Tree();
        var engine = rig.Engine();
        var (plan, result) = rig.Pack(engine);
        Assert.Equal((3L, 4L, (long)"first contentsecond content, longerthird".Length),
            (plan.Files, plan.Folders, plan.Bytes));
        Assert.Equal([new PackLeftOut(@"dir\links\link", Reason.UnsupportedLink)], plan.LeftOut);
        Assert.Equal(PackOutcome.Complete, result!.Outcome);
        Assert.Equal(Out + @"\a.zip", result.Location);
        var zip = Assert.Single(rig.Made);
        Assert.Equal(result.Location, zip.Path);
        Same(PackRig.TreeEntries, PackRig.Entries(zip));
        Assert.Equal((3L, plan.Bytes, (long)zip.Data.Length), (result.Files, result.Bytes, result.Size));
        Assert.Empty(zip.Streams);
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);

        Assert.Equal([JournalStep.Intended, JournalStep.Finished], rig.Journal.Records.Select(r => r.Step));
        var first = rig.Journal.Records[0];
        Assert.Equal((In, "", "a.zip"), (first.SourceFolder.FinalPath, first.SourceName, first.TargetName));
        Assert.Matches("^~ff-[0-9a-f]{32}\\.tmp$", first.TempName!);
        Assert.True(first.Source.IsFolder);
        Assert.Equal(rig.Disk.Find(In)!.Id, (ulong)first.Source.Id.File);
        Assert.Equal((ulong)rig.Journal.Records[1].Result!.Id.File, zip.Id);
    }

    [Fact]
    public void PackingInTheSourceOrBelowItNeverPacksItsOwnOutput()
    {
        foreach (var target in new[] { In, In + @"\dir", In + @"\dir\deep", In + @"\dir\empty" })
        {
            var rig = PackRig.Tree();
            var engine = rig.Engine();
            var listed = new List<string>();
            bool writing = false;
            rig.Disk.Added = _ => writing = true;
            var plan = engine.PreparePack(rig.Choose(), target, PackRig.Name, null, default,
                (path, stop) =>
                {
                    listed.Add(path);
                    return rig.List(path, stop);
                });
            Assert.Equal(Reason.None, plan.Refused);
            rig.Unchanged();
            Assert.False(writing);
            var scans = listed.Count;
            Assert.Equal(4, scans);
            var result = engine.RunPack(plan, null, default);
            Assert.True(writing);
            Assert.Equal(scans, listed.Count);
            Assert.Equal(PackOutcome.Complete, result.Outcome);
            Assert.Equal(target + @"\a.zip", result.Location);
            var zip = Assert.Single(rig.Made);
            Assert.Equal(result.Location, zip.Path);
            Same(PackRig.TreeEntries, PackRig.Entries(zip));
            Assert.Equal(0, rig.Disk.OpenHandles);
            rig.Kept();
        }
    }

    [Fact]
    public void PackingDoesNotChangeTheConfirmedListWhenMoreFilesArrive()
    {
        var rig = PackRig.Tree();
        var engine = rig.Engine();
        var plan = rig.Plan(engine);
        Assert.Equal(Reason.None, plan.Refused);
        rig.Disk.AddFile(In + @"\dir", "later.txt", "new");
        rig.Disk.AddFile(In + @"\dir\empty", "later.txt", "new too");
        rig.Remember();
        var result = engine.RunPack(plan, null, default);
        Assert.Equal(PackOutcome.Complete, result.Outcome);
        Same(PackRig.TreeEntries, PackRig.Entries(Assert.Single(rig.Made)));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void OneChosenItemIsNamedInTheJournalAndAPlanRunsOnce()
    {
        var rig = PackRig.Tree();
        var engine = rig.Engine();
        var plan = rig.Plan(engine, rig.Choose("dir"));
        Assert.Equal(PackOutcome.Complete, engine.RunPack(plan, null, default).Outcome);
        Assert.Equal("dir", rig.Journal.Records[0].SourceName);
        Assert.Throws<InvalidOperationException>(() => engine.RunPack(plan, null, default));
        Assert.Throws<InvalidOperationException>(() => engine.RunPack(plan with { Name = "b.zip" }, null, default));
        Assert.Single(rig.Made);
    }

    [Theory]
    [InlineData("additional")]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("busy")]
    [InlineData("unmarked")]
    [InlineData("marked")]
    public void CancellingDuringPackingPreservesTheOpenOutput(string scenario)
    {
        var rig = PackRig.Tree();
        if (scenario != "unmarked")
            rig.Disk.Find(In + @"\a.txt")!.Streams[Stream] = Encoding.ASCII.GetBytes(ExtractRig.Mark);
        rig.Remember();
        var faulty = new Faulty(rig.Disk, rig.Journal);
        using var stop = new CancellationTokenSource();
        FakeFiles.Node? temp = null;
        var result = rig.Pack(rig.Engine(faulty, faulty), stop.Token, progress: new Listener<OperationProgress>(value =>
        {
            if (temp is not null || value.Phase != OperationPhase.Copying || value.Files != 1) return;
            temp = rig.Made.Single();
            switch (scenario)
            {
                case "additional": temp.Streams.Add(":note:$DATA", [5]); break;
                case "changed": temp.Streams[Stream][^3] = (byte)'4'; break;
                case "missing": temp.Streams.Clear(); break;
                case "unknown": faulty.Busy = call => call == "Streams"; break;
                case "busy": faulty.Busy = call => call == "OpenContent"; break;
            }
            stop.Cancel();
        })).Result;
        Assert.NotNull(temp);
        Assert.NotNull(result);
        Assert.Equal((PackOutcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
        Assert.Null(result.Location);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
        Assert.DoesNotContain("Delete", faulty.Names);
        Assert.DoesNotContain("Rename", faulty.Names);
        if (scenario is "marked" or "unmarked") CheckMark(temp, scenario == "marked");
        Assert.Same(temp, Assert.Single(rig.Made));
        Assert.Equal(temp.Path, result.Left);
        Assert.StartsWith("~ff-", temp.Name);
        if (scenario == "additional") Assert.Equal((byte)5, Assert.Single(temp.Streams[":note:$DATA"]));
        if (scenario == "changed") Assert.Equal((byte)'4', temp.Streams[Stream][^3]);
        if (scenario == "missing") Assert.Empty(temp.Streams);
    }

    [Fact]
    public void CancellationAfterTheLastReadBackStillPrecedesPlacement()
    {
        var rig = PackRig.Tree();
        using var stop = new CancellationTokenSource();
        var calls = new Faulty(rig.Disk, rig.Journal);
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] == "Delete") rig.Made.Single().Streams.Add(":note:$DATA", [9]);
        };
        var engine = rig.Engine(calls, calls);
        var plan = rig.Plan(engine);
        var result = engine.RunPack(plan, new Listener<OperationProgress>(value =>
        {
            if (value.Phase == OperationPhase.Comparing && value.Bytes == 2 * plan.Bytes) stop.Cancel();
        }), stop.Token);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(PackOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Location);
        Assert.DoesNotContain("Delete", calls.Names);
        Assert.DoesNotContain("Rename", calls.Names);
        var temp = Assert.Single(rig.Made);
        Assert.Equal(temp.Path, result.Left);
        Assert.StartsWith("~ff-", temp.Name);
        Same(PackRig.TreeEntries, PackRig.Entries(temp));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CancelAtTheLastProgressReportDoesNotReturnAPackingPlan(bool emptyFolder, bool brokenListener)
    {
        var rig = new PackRig();
        if (emptyFolder) rig.Disk.AddFolder(In, "one");
        else rig.Disk.AddFile(In, "one", "content");
        rig.Remember();
        var selection = rig.Choose();
        var engine = rig.Engine();
        using var stop = new CancellationTokenSource();
        var heard = new List<int>();
        var found = new Listener<int>(count =>
        {
            heard.Add(count);
            stop.Cancel();
            if (brokenListener) throw new IOException();
        });
        var error = Assert.Throws<OperationCanceledException>(() =>
            engine.PreparePack(selection, Out, PackRig.Name, found, stop.Token, rig.List));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal([1], heard);
        Assert.Equal(0, rig.Disk.OpenHandles);
        var retry = engine.PreparePack(selection, Out, PackRig.Name,
            new Listener<int>(_ => throw new IOException()), default, rig.List);
        Assert.Equal(Reason.None, retry.Refused);
        Assert.Equal((emptyFolder ? 0L : 1L, emptyFolder ? 1L : 0L), (retry.Files, retry.Folders));
        Assert.Empty(rig.Made);
        Assert.Empty(rig.Journal.Records);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("FinalPath", 1, false)]
    [InlineData("KeepsStreams", 1, false)]
    [InlineData("FinalPath", 2, false)]
    [InlineData("KeepsStreams", 2, false)]
    [InlineData("KeepsStreams", 2, true)]
    [InlineData("FinalPath", 3, false)]
    [InlineData("Close", 1, false)]
    public void CancelPreparingADirectoryDoesNotContinueToReadIt(string when, int occurrence, bool fail)
    {
        var rig = PackRig.Tree();
        var calls = new Faulty(rig.Disk, rig.Journal);
        using var stop = new CancellationTokenSource();
        var hooked = false;
        calls.Meanwhile = _ =>
        {
            var call = calls.Names[^1];
            if (call == when && --occurrence == 0) stop.Cancel();
            if (when == "Close" && !hooked && call == "Open Look" && rig.Disk.Find(In)!.Open is [var handle])
            {
                handle.OnClose += stop.Cancel;
                hooked = true;
            }
        };
        calls.Busy = name => fail && name == when && stop.IsCancellationRequested;
        var reads = 0;
        var reports = 0;
        var engine = rig.Engine(calls);
        var error = Assert.Throws<OperationCanceledException>(() => engine.PreparePack(
            rig.Choose("dir"), Out, PackRig.Name, new Listener<int>(_ => reports++), stop.Token,
            (path, cancel) => { reads++; return rig.List(path, cancel); }));
        Assert.Equal(stop.Token, error.CancellationToken);
        if (when != "Close")
        {
            Assert.Equal(when, calls.Names[^1]);
            Assert.Equal(0, reads);
            Assert.Equal(0, reports);
        }
        else Assert.True(hooked && reads > 0 && reports > 0);
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.Empty(rig.Made);
        Assert.Empty(rig.Journal.Records);
        rig.Kept();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancelJustAfterTheListingDoesNotReportTheFolder(bool failedRead)
    {
        var rig = PackRig.Tree();
        var calls = new Faulty(rig.Disk, rig.Journal);
        using var stop = new CancellationTokenSource();
        var reports = 0;
        var engine = rig.Engine(calls);
        var error = Assert.Throws<OperationCanceledException>(() => engine.PreparePack(
            rig.Choose("dir"), Out, PackRig.Name, new Listener<int>(_ => reports++), stop.Token,
            (path, cancel) =>
            {
                if (failedRead)
                {
                    stop.Cancel();
                    throw new IOException();
                }
                var listing = rig.List(path, cancel);
                calls.Meanwhile = _ => { if (calls.Names[^1] == "FinalPath") stop.Cancel(); };
                return listing;
            }));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(0, reports);
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.Empty(rig.Made);
        Assert.Empty(rig.Journal.Records);
        rig.Kept();
    }

    [Fact]
    public void ProgressRunsOverTheSourcesAndThenOverTheReadingBack()
    {
        var rig = new PackRig();
        rig.Disk.AddFile(In, "big.bin", "").Data = new byte[1_000_000];
        rig.Remember();
        var seen = new List<OperationProgress>();
        var found = new List<int>();
        var engine = rig.Engine();
        var plan = engine.PreparePack(rig.Choose(), Out, "a.zip", new Listener<int>(found.Add), default, rig.List);
        engine.RunPack(plan, new Listener<OperationProgress>(seen.Add), default);
        Assert.Equal([1], found);
        Assert.Equal(seen.Select(p => p.Bytes).Order(), seen.Select(p => p.Bytes));
        Assert.Equal(2 * plan.Bytes, seen[^1].Bytes);
        Assert.Equal([OperationPhase.Copying, OperationPhase.Comparing], seen.Select(p => p.Phase).Distinct());
        Assert.All(seen.Where(p => p.Phase == OperationPhase.Copying), p => Assert.True(p.Bytes <= plan.Bytes));
    }

    private sealed class Listener<T>(Action<T> heard) : IProgress<T>
    {
        public void Report(T value) => heard(value);
    }

    [Fact]
    public void ExtractionWarningCountsOnlyActualEntriesAndIncludesEveryBadAncestor()
    {
        var rig = new PackRig();
        rig.Disk.AddFile(In, "ok.txt", "safe");
        rig.Disk.AddFile(In, "first\uE000.txt", "first");
        rig.Disk.AddFile(In, "last\uF8FF.txt", "last");
        rig.Disk.AddFile(In, "near\uF900.txt", "ordinary");
        rig.Disk.AddFolder(In, "p\uE001");
        var folder = In + "\\p\uE001";
        rig.Disk.AddFile(folder, "one.txt", "one");
        rig.Disk.AddFolder(folder, "sub");
        rig.Disk.AddFile(folder + @"\sub", "two.txt", "two");
        rig.Disk.AddFolder(folder, "empty");
        rig.Disk.AddFolder(In, "q\u202E");
        var other = In + "\\q\u202E";
        rig.Disk.AddFile(other, "three.txt", "three");
        rig.Disk.AddFile(other, "four.txt", "four");
        rig.Disk.AddFolder(other, "skipped");
        rig.Disk.AddFile(other + @"\skipped", "cloud", "offline").Attributes |= FileAttributes.Offline;
        rig.Remember();
        var engine = rig.Engine();
        var plan = rig.Plan(engine);
        rig.Unchanged();
        Assert.Equal(Reason.None, plan.Refused);
        Assert.Equal(Reason.OnlineOnly, Assert.Single(plan.LeftOut).Why);
        Assert.Equal(8, plan.Unextractable);
        Assert.Equal(PackOutcome.Complete, engine.RunPack(plan, null, default).Outcome);
        var zip = Assert.Single(rig.Made);
        Same(new()
        {
            ["ok.txt"] = "safe", ["near\uF900.txt"] = "ordinary", ["first\uE000.txt"] = "first",
            ["last\uF8FF.txt"] = "last", ["p\uE001/one.txt"] = "one", ["p\uE001/sub/two.txt"] = "two",
            ["p\uE001/empty/"] = "", ["q\u202E/three.txt"] = "three", ["q\u202E/four.txt"] = "four",
            ["q\u202E/skipped/"] = "",
        }, PackRig.Entries(zip));
        var opening = engine.OpenArchive(rig.Disk.Choose(Out, "a.zip"), default);
        using (var held = Assert.IsType<HeldArchive>(opening.Archive))
        {
            var contents = ExtractRig.Contents(held);
            Assert.Equal(plan.Unextractable, contents.LeftOut.Count);
            Assert.Equal(5, contents.LeftOut.Count(entry => entry.Why == ZipRefusal.Undecodable));
            Assert.Equal(3, contents.LeftOut.Count(entry => entry.Why == ZipRefusal.Name));
            var result = engine.RunExtract(engine.PrepareExtract(held, contents, null, Out, default), null, default);
            Assert.Equal(ExtractOutcome.Complete, result.Outcome);
            Assert.Equal(plan.Unextractable, result.LeftOut.Count);
            var made = rig.Disk.Find(result.Location!)!;
            Assert.Equal(2, made.Children.Count);
            Assert.Equal("safe", rig.Disk.Text(rig.Disk.Find(made.Path + @"\ok.txt")!));
            Assert.Equal("ordinary", rig.Disk.Text(rig.Disk.Find(made.Path + "\\near\uF900.txt")!));
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    private static (PackRig Rig, FakeFiles.Node Zip, Dictionary<string, string> Expected) PackForReaders()
    {
        var rig = new PackRig();
        var expected = new Dictionary<string, string>
        {
            ["中文檔名.txt"] = "內容",
            ["🎉.txt"] = "party",
            ["nothing.txt"] = "",
            ["many/"] = "",
            ["空資料夾/"] = "",
            ["only/"] = "",
            ["早.txt"] = "1970",
            ["晚.txt"] = "2200",
        };
        rig.Disk.AddFile(In, "中文檔名.txt", "內容");
        rig.Disk.AddFile(In, "🎉.txt", "party");
        rig.Disk.AddFile(In, "nothing.txt", "");
        rig.Disk.AddFolder(In, "many");
        for (var i = 0; i < 300; i++)
        {
            rig.Disk.AddFile(In + @"\many", $"{i}.txt", new string('x', i));
            expected[$"many/{i}.txt"] = new string('x', i);
        }
        expected.Remove("many/");
        rig.Disk.AddFolder(In, "空資料夾");
        rig.Disk.AddFolder(In, "only");
        rig.Disk.AddFile(In + @"\only", "cloud.txt", "x").Attributes |= FileAttributes.Offline;
        var early = new DateTime(1970, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        rig.Disk.AddFile(In, "早.txt", "1970").Modified = early.Ticks;
        rig.Disk.AddFile(In, "晚.txt", "2200").Modified = new DateTime(2200, 1, 2, 3, 4, 5, DateTimeKind.Utc).Ticks;
        rig.Remember();

        var result = rig.Pack();
        Assert.Equal(PackOutcome.Complete, result.Outcome);
        var zip = Assert.Single(rig.Made);
        return (rig, zip, expected);
    }

    [Fact]
    public void WhatIsPackedComesBackByOurOwnUnpackingAndByOthers()
    {
        var (rig, zip, expected) = PackForReaders();
        Same(expected, PackRig.Entries(zip));
        using (var archive = new ZipArchive(new MemoryStream(zip.Data), ZipArchiveMode.Read))
        {
            Assert.All(archive.Entries, e => Assert.Equal(0, e.ExternalAttributes));
            foreach (var name in (string[])["早.txt", "晚.txt"])
                Assert.Equal(new DateTime(1980, 1, 1), archive.GetEntry(name)!.LastWriteTime.DateTime);
        }
        var engine = rig.Engine();
        var opening = engine.OpenArchive(rig.Disk.Choose(Out, "a.zip"), default);
        using var held = opening.Archive!;
        var contents = ExtractRig.Contents(held);
        Assert.Empty(contents.LeftOut);
        var unpack = engine.PrepareExtract(held, contents, null, Out, default);
        var unpacked = engine.RunExtract(unpack, null, default);
        Assert.Equal(ExtractOutcome.Complete, unpacked.Outcome);
        var made = rig.Disk.Find(unpacked.Location!)!;
        var back = new Dictionary<string, string>(StringComparer.Ordinal);
        Walk(made, "");
        Same(expected, back);
        foreach (var (name, file) in ExtractRig.Below(made))
        {
            var source = rig.Disk.Find(In + '\\' + name)!;
            var was = source.Name is "早.txt" or "晚.txt"
                ? TimeZoneInfo.ConvertTimeToUtc(new DateTime(1980, 1, 1), TimeZoneInfo.Local).Ticks : source.Modified;
            Assert.True(Math.Abs(file.Modified - was) <= 2 * TimeSpan.TicksPerSecond, name);
        }

        void Walk(FakeFiles.Node at, string path)
        {
            foreach (var child in at.Children)
                if (!child.IsFolder) back.Add(path + child.Name, rig.Disk.Text(child));
                else if (child.Children.Count == 0) back.Add(path + child.Name + '/', "");
                else Walk(child, path + child.Name + '/');
        }
    }

    // A separate result keeps a missing optional local interpreter distinct from a successful read.
    // Windows acceptance requires Python. A working interpreter must read every entry on any platform.
    [Fact]
    public async Task PythonReadsThePackedNamesAndContents()
    {
        const string script = """
            import sys, io, zipfile, json, struct, zlib
            data = sys.stdin.buffer.read()
            z = zipfile.ZipFile(io.BytesIO(data))
            entries = {}
            for item in z.infolist():
                name = item.filename
                assert name not in entries
                flags = struct.unpack_from('<H', data, item.header_offset + 6)[0]
                assert flags == item.flag_bits
                if any(ord(c) > 127 for c in name):
                    assert flags & 0x800
                content = z.read(item)
                assert zlib.crc32(content) == item.CRC
                if not flags & 8:
                    assert struct.unpack_from('<I', data, item.header_offset + 14)[0] == item.CRC
                entries[name] = content.decode('utf-8')
            assert z.testzip() is None
            print(json.dumps(entries))
            """;
        string[] commands = OperatingSystem.IsWindows() ? ["python.exe", "python3.exe"] : ["python3"];
        foreach (var command in commands)
        {
            var version = await Run(command, "import sys; print(sys.version_info.major)", null);
            if (version?.Trim() != "3") continue;
            var (_, zip, expected) = PackForReaders();
            var output = await Run(command, script, zip.Data);
            Assert.False(string.IsNullOrWhiteSpace(output), "The ZIP reader returned no data.");
            Same(expected, JsonSerializer.Deserialize<Dictionary<string, string>>(output)!);
            return;
        }
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FASTFILES_SYSTEM_TESTS") == "1")
            Assert.Fail("Windows ZIP acceptance requires an isolated Python 3 reader.");
        Assert.Skip("No isolated Python 3 interpreter. The .NET and FastFiles readers run separately.");

        static async Task<string?> Run(string command, string code, byte[]? input)
        {
            var cancel = TestContext.Current.CancellationToken;
            cancel.ThrowIfCancellationRequested();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            stop.CancelAfter(TimeSpan.FromSeconds(30));
            using var python = new Process
            {
                StartInfo = new ProcessStartInfo(command, ["-I", "-S", "-c", code])
                {
                    UseShellExecute = false, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                },
            };
            try { Assert.True(python.Start()); }
            catch (System.ComponentModel.Win32Exception e) when (input is null && e.NativeErrorCode is 2 or 3)
            {
                return null; // Missing executable during the probe only.
            }
            try
            {
                var output = python.StandardOutput.ReadToEndAsync(stop.Token);
                var error = python.StandardError.ReadToEndAsync(stop.Token);
                if (input is not null) await python.StandardInput.BaseStream.WriteAsync(input, stop.Token);
                python.StandardInput.Close();
                await python.WaitForExitAsync(stop.Token);
                var text = await output.WaitAsync(stop.Token);
                var diagnostic = await error.WaitAsync(stop.Token);
                // A launcher or an older interpreter may not support the isolated invocation.
                if (input is null && python.ExitCode != 0) return null;
                Assert.True(python.ExitCode == 0,
                    $"Python exited with {python.ExitCode} during {(input is null ? "probe" : "ZIP validation")} ({diagnostic.Length} characters on stderr).");
                return text;
            }
            catch (OperationCanceledException) when (input is null && stop.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                // A stalled launcher is not an interpreter. Never skip the actual archive check.
                return null;
            }
            finally
            {
                if (!python.HasExited)
                {
                    try { python.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (python.HasExited) { }
                    await python.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
        }
    }

    [Fact]
    public void WhatCannotBeTakenSurelyIsLeftOutAndListed()
    {
        var rig = new PackRig();
        var d = In + @"\d";
        rig.Disk.AddFolder(In, "d");
        rig.Disk.AddFile(d, "ok.txt", "ok");
        rig.Disk.AddFile(d, "junction", "x").Attributes |= FileAttributes.ReparsePoint;
        rig.Disk.AddFile(d, "cloud", "x").Attributes |= (FileAttributes)0x0040_0000;
        foreach (var name in (string[])["dot.", "NUL", "a*b", "half\uD800", "Twin", "twin", "TWIN"])
            rig.Disk.AddFile(d, name, "x");
        rig.Disk.AddFile(d, "secret", "x").Attributes |= FileAttributes.Encrypted;
        rig.Disk.AddFile(d, "odd\u202Egpj.txt", "odd");
        rig.Disk.AddFolder(d, "unread");
        rig.Disk.AddFile(d + @"\unread", "in.txt", "x");
        rig.Disk.AddFolder(d, "half");
        rig.Disk.AddFile(d + @"\half", "in.txt", "x");
        var elsewhere = rig.Disk.AddFolder(@"C:\", "elsewhere");
        rig.Disk.AddFile(@"C:\elsewhere", "theirs.txt", "theirs");
        // Listed as a folder, and a junction by the time it is read.
        var swapped = rig.Disk.AddFolder(d, "swapped");
        var earlier = rig.Disk.List(d);
        rig.Disk.MakeJunction(swapped, elsewhere);
        rig.Remember();
        rig.List = (path, _) =>
        {
            if (path == d) return earlier;
            var listing = rig.Disk.List(path);
            if (path == d + @"\half") return Listing.Create(listing.Entries, listing.Order, false, "gone", path);
            if (path == d + @"\unread") throw new UnauthorizedAccessException();
            return listing;
        };

        var engine = rig.Engine();
        var plan = rig.Plan(engine);
        Assert.Equal(Reason.None, plan.Refused);
        Assert.Equal(new (string, Reason)[]
        {
            (@"d\NUL", Reason.InvalidName), (@"d\TWIN", Reason.CaseTwin), (@"d\Twin", Reason.CaseTwin),
            (@"d\a*b", Reason.InvalidName), (@"d\cloud", Reason.OnlineOnly), (@"d\dot.", Reason.InvalidName),
            (@"d\half", Reason.IncompleteListing), ("d\\half\uD800", Reason.InvalidName),
            (@"d\junction", Reason.UnsupportedLink), (@"d\secret", Reason.NotSupported),
            (@"d\swapped", Reason.SourceChanged), (@"d\twin", Reason.CaseTwin), (@"d\unread", Reason.IncompleteListing),
        }.OrderBy(e => e.Item1, StringComparer.Ordinal),
            plan.LeftOut.Select(l => (l.Path, l.Why)).OrderBy(e => e.Path, StringComparer.Ordinal));
        Assert.Equal([@"d\half", @"d\swapped", @"d\unread"],
            plan.LeftOut.Where(l => l.IsFolder).Select(l => l.Path).Order(StringComparer.Ordinal));
        Assert.Equal(1, plan.Unextractable);
        Assert.Equal((2L, 1L), (plan.Files, plan.Folders));

        rig.Unchanged();
        Assert.Equal(PackOutcome.Complete, engine.RunPack(plan, null, default).Outcome);
        Same(new() { ["d/ok.txt"] = "ok", ["d/odd\u202Egpj.txt"] = "odd" }, PackRig.Entries(Assert.Single(rig.Made)));
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void AFolderThatCannotBeListedHasItsOwnReasonAndNoEntriesInThePlan()
    {
        Check(Reason.SourceChanged, _ => throw new DirectoryNotFoundException());
        Check(Reason.IncompleteListing, _ => throw new IOException());
        Check(Reason.IncompleteListing, rig => Listing.Create([], default, false, folder: In + @"\dir"));
        Check(Reason.InUse, rig => rig.Disk.List(In + @"\dir"), blockFinalPath: true);

        static void Check(Reason expected, Func<PackRig, Listing> list, bool blockFinalPath = false)
        {
            var rig = PackRig.Tree();
            var calls = new Faulty(rig.Disk, rig.Journal);
            var listed = new List<string>();
            rig.List = (path, _) =>
            {
                listed.Add(path);
                if (blockFinalPath) calls.Busy = call => call == "FinalPath";
                return list(rig);
            };
            var plan = rig.Plan(rig.Engine(calls));
            Assert.Equal([In + @"\dir"], listed);
            Assert.Equal(Reason.None, plan.Refused);
            Assert.Equal(new PackLeftOut("dir", expected) { IsFolder = true }, Assert.Single(plan.LeftOut));
            Assert.Equal("a.txt", Assert.Single(Assert.Single(plan.Tree).Files).Name);
            rig.Unchanged();
        }
    }

    [Fact]
    public void RefusedBeforeAnythingIsMade()
    {
        foreach (var name in (string[])["a:b.zip", @"..\a.zip", "sub/a.zip", "NUL.zip", "\u200C.zip", "\uFE0F.zip"])
            Refused(Reason.InvalidName, rig => rig.Plan(rig.Engine(), name: name));
        Refused(Reason.NameTaken, rig => rig.Plan(rig.Engine(), name: "kept.txt"));
        Refused(Reason.NameTaken, rig => rig.Plan(rig.Engine(), name: "Kept"));
        Refused(Reason.NotSupported, rig =>
        {
            rig.Disk.Find(Out)!.Volume.FileSystem = "exFAT";
            return rig.Plan(rig.Engine());
        });
        Refused(Reason.NotSupported, rig =>
        {
            var items = rig.Choose();
            rig.Disk.MakeServer(In);
            return rig.Plan(rig.Engine(), items);
        });
        Refused(Reason.NotSupported, rig =>
        {
            rig.Disk.MakeServer(Out);
            return rig.Plan(rig.Engine());
        });
        Refused(Reason.NothingSelected, rig =>
        {
            rig.Disk.Find(In + @"\a.txt")!.Attributes |= FileAttributes.Offline;
            rig.Remember();
            return rig.Plan(rig.Engine(), rig.Choose("a.txt"));
        });

        static void Refused(Reason why, Func<PackRig, PackPlan> prepare)
        {
            var rig = PackRig.Tree();
            var plan = prepare(rig);
            rig.Unchanged();
            Assert.Equal(why, plan.Refused);
            var result = rig.Engine().RunPack(plan, null, default);
            Assert.Equal((PackOutcome.Refused, why), (result.Outcome, result.Reason));
            rig.Unchanged();
        }
    }

    private static Listing Files(string folder, IEnumerable<string> names) => Listing.Create(
        [.. names.Select(n => new FileEntry(n, 1, 638_000_000_000_000_000, FileAttributes.Archive))],
        new SortOrder(SortColumn.Unsorted, false), true, folder: folder);

    private static PackPlan Listed(IEnumerable<string> names)
    {
        var rig = new PackRig();
        rig.Disk.AddFolder(In, "d");
        rig.List = (path, _) => Files(path, names);
        var plan = rig.Plan(rig.Engine());
        Assert.Equal(0, rig.Disk.OpenHandles);
        return plan;
    }

    [Fact]
    public void WhatOurOwnReaderWouldNotTakeIsNotBegun()
    {
        var most = Listed(Enumerable.Range(0, ZipReader.MostEntries).Select(i => $"{i}"));
        Assert.Equal((Reason.None, (long)ZipReader.MostEntries), (most.Refused, most.Files));

        var entries = Listed(Enumerable.Range(0, ZipReader.MostEntries + 1).Select(i => $"{i}"));
        Assert.Equal((Reason.NotSupported, $@"d\{ZipReader.MostEntries}"), (entries.Refused, entries.Problem));

        // 65,535 bytes with the folder before it, and one more.
        var fits = new string('中', 21_844) + "a";
        Assert.Equal(Reason.None, Listed([fits]).Refused);
        var longer = Listed([fits + "a"]);
        Assert.Equal((Reason.NotSupported, @"d\" + fits + "a"), (longer.Refused, longer.Problem));

        // Each record has a 46-byte header, space for Zip64 and the 1002 bytes of "d/" and the name.
        const int fit = ZipReader.MostDirectory / (46 + 32 + 1002);
        Assert.True(fit + 1 < ZipReader.MostEntries);
        var directory = Listed(Enumerable.Range(0, 70_000).Select(i => $"{i:D1000}"));
        Assert.Equal(Reason.NotSupported, directory.Refused);
        Assert.Equal($@"d\{fit:D1000}", directory.Problem);
    }

    [Fact]
    public void FoldersDeeperThanTheReaderTakesAreNotBegun()
    {
        var rig = new PackRig();
        var path = In;
        for (var i = 1; i <= ZipContents.MostDepth; i++)
        {
            rig.Disk.AddFolder(path, "d");
            path += @"\d";
        }
        var engine = rig.Engine();
        Assert.Equal(Reason.None, rig.Plan(engine).Refused);
        rig.Disk.AddFile(path, "f", "x");
        rig.Remember();
        var plan = rig.Plan(engine);
        Assert.Equal((Reason.NotSupported, path[(In.Length + 1)..] + @"\f"), (plan.Refused, plan.Problem));
        var result = engine.RunPack(plan, null, default);
        Assert.Equal((PackOutcome.Refused, plan.Refused, plan.Problem), (result.Outcome, result.Reason, result.Item));
        rig.Unchanged();
    }

    [Theory]
    [InlineData(1), InlineData(3), InlineData(4)]
    public void TheInternetMarkOfASourceIsThatOfTheArchive(int zone)
    {
        var rig = PackRig.Tree();
        rig.Disk.Find(In + @"\dir\b.txt")!.Streams[Stream] = Encoding.ASCII.GetBytes($"[ZoneTransfer]\r\nZoneId={zone}\r\n");
        rig.Remember();
        Assert.Equal(PackOutcome.Complete, rig.Pack().Outcome);
        var zip = Assert.Single(rig.Made);
        if (zone < 3) Assert.Empty(zip.Streams);
        else Assert.Equal($"[ZoneTransfer]\r\nZoneId={zone}\r\n", Encoding.ASCII.GetString(zip.Streams[Stream]));
    }

    [Fact]
    public void ASourceMarkInASubfolderDeterminesTheArchiveMark()
    {
        var utf16 = Encoding.Unicode.GetBytes(ExtractRig.Mark);
        foreach (var (bytes, zone) in new (byte[], int)[]
        {
            ([], 4), ("[ZoneTransfer]\r\n"u8.ToArray(), 4), (Mark(5), 4),
            (utf16, 4), ([0xFF, 0xFE, .. utf16], 3), (Mark(0), 0),
        })
        {
            var rig = PackRig.Tree();
            rig.Disk.Find(In + @"\dir\b.txt")!.Streams[Stream] = bytes;
            rig.Remember();
            Assert.Equal(PackOutcome.Complete, rig.Pack().Outcome);
            var streams = Assert.Single(rig.Made).Streams;
            if (zone == 0) Assert.Empty(streams);
            else
            {
                var mark = Assert.Single(streams);
                Assert.Equal(Stream, mark.Key);
                Assert.Equal(Mark(zone), mark.Value);
            }
        }
    }

    [Fact]
    public void AnUnreadableEncodingInALaterMarkCannotLowerTheArchiveZone()
    {
        var rig = PackRig.Tree();
        rig.Disk.Find(In + @"\a.txt")!.Streams[Stream] = Mark(3);
        rig.Disk.Find(In + @"\dir\b.txt")!.Streams[Stream] = [.. Mark(4), 0xff];
        rig.Remember();
        Assert.Equal(PackOutcome.Complete, rig.Pack().Outcome);
        Assert.Equal(Mark(4), Assert.Single(rig.Made).Streams[Stream]);
        rig.Kept();
    }

    [Fact]
    public void TheStrongestSourceMarkIsIndependentOfOrderAndFolder()
    {
        foreach (var nested in new[] { true, false })
        foreach (var (first, next) in new[] { (3, 4), (4, 3), (3, 3), (4, 4), (2, 4), (3, 2) })
        {
            var rig = PackRig.Tree();
            var second = nested ? rig.Disk.Find(In + @"\dir\deep\c.txt")! : rig.Disk.AddFile(In, "z.txt");
            rig.Disk.Find(In + @"\a.txt")!.Streams[Stream] = Mark(first);
            second.Streams[Stream] = Mark(next);
            rig.Remember();
            var calls = new Faulty(rig.Disk, rig.Journal);
            var result = rig.Pack(rig.Engine(calls, calls)).Result!;
            Assert.Equal(PackOutcome.Complete, result.Outcome);
            var made = Assert.Single(rig.Made);
            Assert.Equal(Mark(Math.Max(first, next)), made.Streams[Stream]);
            Assert.Equal(1, calls.Names.Count(n => n == "WriteStream"));
            Assert.Equal(0, rig.Disk.OpenHandles);
            rig.Kept();
        }
    }

    private static byte[] Mark(int zone) => Encoding.ASCII.GetBytes($"[ZoneTransfer]\r\nZoneId={zone}\r\n");

    [Fact]
    public void TheFirstMarkIsRecheckedAfterLookingAheadAndProtectedThroughRename()
    {
        var rig = PackRig.Tree();
        var first = rig.Disk.Find(In + @"\a.txt")!;
        first.Streams[Stream] = Mark(3);
        var second = rig.Disk.Find(In + @"\dir\b.txt")!;
        var calls = new Faulty(rig.Disk, rig.Journal);
        var changed = false;
        var protectedAtRename = false;
        calls.Meanwhile = n =>
        {
            if (!changed && calls.Names[n - 1] == "Streams" && second.Open.Any(h => h.Use == Use.Read))
            {
                first.Streams[Stream] = Mark(4);
                changed = true;
            }
            if (calls.Names[n - 1] == "Rename")
                protectedAtRename = rig.Made.Single().Open.Any(h => h.Stream == Stream && h.Alive
                    && !h.Share.HasFlag(FakeFiles.Right.Write));
        };
        var result = rig.Pack(rig.Engine(calls, calls)).Result!;
        Assert.True(changed);
        Assert.True(protectedAtRename);
        Assert.Equal(PackOutcome.Complete, result.Outcome);
        Assert.Equal(Mark(4), Assert.Single(rig.Made).Streams[Stream]);
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancellingOrLosingAccessDuringLookAheadNeverStartsTheMarkedEntry(bool cancel)
    {
        var rig = PackRig.Tree();
        rig.Disk.Find(In + @"\a.txt")!.Streams[Stream] = Mark(3);
        var second = rig.Disk.Find(In + @"\dir\b.txt")!;
        rig.Remember();
        using var stop = new CancellationTokenSource();
        var calls = new Faulty(rig.Disk, rig.Journal);
        var checkedLater = false;
        calls.Busy = name =>
        {
            if (name != "Streams" || !second.Open.Any(h => h.Use == Use.Read)) return false;
            checkedLater = true;
            if (cancel) stop.Cancel();
            return !cancel;
        };
        var result = rig.Pack(rig.Engine(calls, calls), stop.Token).Result!;
        Assert.True(checkedLater);
        Assert.Equal(cancel ? PackOutcome.Cancelled : PackOutcome.Refused, result.Outcome);
        if (!cancel) Assert.Equal(@"dir\b.txt", result.Item);
        Assert.DoesNotContain("WriteStream", calls.Names);
        Assert.DoesNotContain("Write", calls.Names);
        Assert.Empty(Retained(rig, result, calls).Data);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void AnUnavailableRootDuringLookAheadHasNoEntryName()
    {
        var rig = new PackRig();
        var first = rig.Disk.AddFile(In, "a.txt", "first");
        first.Streams[Stream] = Mark(3);
        rig.Disk.AddFile(In, "b.txt", "second");
        rig.Remember();
        var calls = new Faulty(rig.Disk, rig.Journal)
        {
            Busy = name => name == "HoldFolder" && first.Open.Any(h => h.Stream == Stream),
        };
        var result = rig.Pack(rig.Engine(calls, calls)).Result!;
        Assert.Equal((PackOutcome.Refused, Reason.InUse, 32), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Null(result.Item);
        Assert.Null(result.Location);
        Assert.DoesNotContain("WriteStream", calls.Names);
        Assert.DoesNotContain("Write", calls.Names);
        Assert.Empty(Retained(rig, result, calls).Data);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void NeitherExcludedNorUnselectedFilesDecideTheMark()
    {
        var rig = PackRig.Tree();
        rig.Disk.Find(In + @"\a.txt")!.Streams[Stream] = Mark(4);
        rig.Disk.Find(In + @"\dir\links\link")!.Streams[Stream] = Mark(4);
        rig.Disk.Find(In + @"\dir\b.txt")!.Streams[Stream] = Mark(3);
        rig.Remember();
        var result = rig.Pack(rig.Engine(), items: rig.Choose("dir")).Result!;
        Assert.Equal(PackOutcome.Complete, result.Outcome);
        Assert.Equal(Mark(3), Assert.Single(rig.Made).Streams[Stream]);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    public void ANewRestrictionOnALaterSourceMustBeAppliedBeforePackingItOrStopTheArchive(bool marked, int zone)
    {
        var rig = PackRig.Tree(marked);
        var second = rig.Disk.Find(In + @"\dir\b.txt")!;
        var changed = false;
        var calls = new Faulty(rig.Disk, rig.Journal);
        var markAtRead = new List<byte[]?>();
        calls.OpeningContent = (file, stream) =>
        {
            if (stream.Length == 0 && ((FakeFiles.Handle)file).Node == second)
                markAtRead.Add(rig.Made.Single().Streams.GetValueOrDefault(Stream)?.ToArray());
        };
        var result = rig.Pack(rig.Engine(calls, calls), progress: new Listener<OperationProgress>(value =>
        {
            if (changed || value.Phase != OperationPhase.Copying || value.Files != 1) return;
            second.Streams[Stream] = Mark(zone);
            changed = true;
        })).Result!;
        Assert.True(changed);
        Assert.Equal(Mark(zone), second.Streams[Stream]);
        Assert.Equal(1, calls.Names.Count(call => call == "WriteStream"));
        if (marked)
        {
            Assert.Empty(markAtRead);
            Assert.Equal((PackOutcome.Failed, Reason.SourceChanged, @"dir\b.txt"), (result.Outcome, result.Reason, result.Item));
            CheckMark(Retained(rig, result, calls), true);
        }
        else
        {
            Assert.Equal(PackOutcome.Complete, result.Outcome);
            var zip = Assert.Single(rig.Made);
            Assert.Equal(zip.Path, result.Location);
            Assert.Equal(Mark(zone), zip.Streams[Stream]);
            Same(PackRig.TreeEntries, PackRig.Entries(zip));
            Assert.Equal(Mark(zone), Assert.Single(markAtRead));
            Assert.Null(result.Left);
        }
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData("additional")]
    [InlineData("changed")]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("unmarked")]
    [InlineData("corrupt read")]
    public void DoNotRenameAnArchiveWithUnconfirmedStreamContents(string scenario)
    {
        var rig = PackRig.Tree();
        if (scenario != "unmarked") rig.Disk.Find(In + @"\a.txt")!.Streams[Stream] = Mark(4);
        rig.Remember();
        var faulty = new Faulty(rig.Disk, rig.Journal);
        FakeFiles.Node? temp = null;
        var result = rig.Pack(rig.Engine(faulty, faulty), progress: new Listener<OperationProgress>(value =>
        {
            if (temp is not null || value.Phase != OperationPhase.Comparing) return;
            temp = rig.Made.Single();
            switch (scenario)
            {
                case "additional": temp.Streams.Add(":origin:$DATA", [7]); break;
                case "changed": temp.Streams[Stream] = Mark(3); break;
                case "missing": temp.Streams.Clear(); break;
                case "unmarked": temp.Streams.Add(Stream, Mark(1)); break;
                case "unknown": faulty.Busy = call => call == "Streams"; break;
                case "corrupt read": faulty.WrongFirstBit = (_, stream) => stream == Stream; break;
            }
        })).Result!;
        Assert.NotNull(temp);
        Assert.Equal(PackOutcome.Failed, result.Outcome);
        Assert.Equal(scenario == "unknown" ? Reason.InUse : Reason.CannotKeepStreams, result.Reason);
        Assert.Null(result.Location);
        Assert.Same(temp, Assert.Single(rig.Made));
        Assert.Equal(temp.Path, result.Left);
        Assert.StartsWith("~ff-", temp.Name);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        if (scenario == "additional") Assert.Equal((byte)7, Assert.Single(temp.Streams[":origin:$DATA"]));
        if (scenario == "changed") Assert.Equal(Mark(3), temp.Streams[Stream]);
        if (scenario == "missing") Assert.Empty(temp.Streams);
        if (scenario == "unmarked") Assert.Equal(Mark(1), temp.Streams[Stream]);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void AFailedMarkWritePreventsPackingAndRetainsTheFileAndAnyStream()
    {
        var probe = PackRig.Tree(marked: true);
        var counting = new Faulty(probe.Disk, probe.Journal);
        Assert.Equal(PackOutcome.Complete, probe.Pack(probe.Engine(counting, counting)).Result!.Outcome);
        var at = counting.Names.IndexOf("WriteStream") + 1;
        Assert.True(at > 0);
        Check(Fault.Refused, Reason.CannotKeepStreams, 5);
        Check(Fault.DiskFull, Reason.DiskFull, 112);
        Check(Fault.Lost, Reason.ConnectionLost, 59);
        Check(Fault.LostAfter, Reason.ConnectionLost, 59);
        Check(null, Reason.Cancelled, 1235);

        void Check(Fault? fault, Reason reason, int code)
        {
            var rig = PackRig.Tree(marked: true);
            var faulty = fault.HasValue ? new Faulty(rig.Disk, rig.Journal, at, fault.Value)
                : new Faulty(rig.Disk, rig.Journal) { CancelCall = call => call == "WriteStream" };
            var result = rig.Pack(rig.Engine(faulty, faulty)).Result!;
            Assert.Equal(fault.HasValue ? PackOutcome.Failed : PackOutcome.Cancelled, result.Outcome);
            Assert.Equal((reason, code, fault.HasValue ? "a.txt" : null), (result.Reason, result.WindowsError, result.Item));
            Assert.Null(result.Location);
            Assert.DoesNotContain("Write", faulty.Names);
            Assert.DoesNotContain("Rename", faulty.Names);
            var left = Retained(rig, result, faulty);
            Assert.Empty(left.Data);
            CheckMark(left, fault == Fault.LostAfter);
            Assert.Equal(0, rig.Disk.OpenHandles);
            rig.Kept();
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("[ZoneTransfer]", true)]
    [InlineData("[ZoneTransfer]\r\nZoneId=3\r\n", false)]
    public void AnUnexpectedStreamIsNotOursToRemove(string value, bool failWrite)
    {
        var rig = PackRig.Tree();
        rig.Disk.Find(In + @"\a.txt")!.Streams[Stream] = Mark(3);
        rig.Remember();
        var calls = new Faulty(rig.Disk, rig.Journal);
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] != "WriteStream") return;
            Assert.Single(rig.Made).Streams.Add(Stream, Encoding.UTF8.GetBytes(value));
            if (failWrite) calls.Busy = name => name == "WriteStream";
        };
        var result = rig.Pack(rig.Engine(calls, calls)).Result!;
        Assert.Equal((PackOutcome.Failed, Reason.CannotKeepStreams), (result.Outcome, result.Reason));
        Assert.Null(result.Location);
        var temp = Assert.Single(rig.Made);
        Assert.Equal(temp.Path, result.Left);
        Assert.StartsWith("~ff-", temp.Name);
        Assert.Equal(value, Encoding.UTF8.GetString(temp.Streams[Stream]));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void AnArchiveThatIsNotReadBackAsWrittenIsRetainedButNotPlaced()
    {
        // As read, and as it is on the disk: a byte of content, of a name, of the directory and of its end.
        var rig = PackRig.Tree();
        var faulty = new Faulty(rig.Disk, rig.Journal)
        {
            WrongFirstBit = (file, stream) => stream.Length == 0 && ((FakeFiles.Handle)file).Node.Name.StartsWith("~ff-"),
        };
        Differs(rig, faulty);

        var probe = PackRig.Tree();
        probe.Pack();
        var zip = probe.Made[0].Data;
        var name = zip.AsSpan().LastIndexOf("dir/b.txt"u8);
        // The very first bit of packed data only says whether a block is the last, which changes no content.
        foreach (var at in (int[])[30 + "a.txt".Length + 2, 30, name, name - 46 + 16, zip.Length - 22])
        {
            var other = PackRig.Tree();
            var meddled = new Faulty(other.Disk, other.Journal);
            meddled.Meanwhile = n =>
            {
                // The first open after the flush is the one that reads the archive back.
                if (n < 2 || meddled.Names[n - 1] != "OpenContent" || meddled.Names[n - 2] != "Stamp"
                    || !meddled.Names.Contains("Flush") || other.Made is not [var temp]) return;
                meddled.Meanwhile = null;
                temp.Data = [.. temp.Data];
                temp.Data[at] ^= 1;
            };
            try
            {
                Differs(other, meddled);
                Assert.Null(meddled.Meanwhile);
            }
            catch (Exception e) { throw new Xunit.Sdk.XunitException($"byte {at}: {e.Message}", e); }
        }

        static void Differs(PackRig rig, Faulty faulty)
        {
            var result = rig.Pack(rig.Engine(faulty, faulty)).Result!;
            Assert.Equal((PackOutcome.Failed, Reason.ContentsDiffer), (result.Outcome, result.Reason));
            Assert.NotEmpty(Retained(rig, result, faulty).Data);
            Assert.DoesNotContain("Rename", faulty.Names);
            rig.Kept();
            Assert.Equal(0, rig.Disk.OpenHandles);
            Assert.Equal(JournalStep.Failed, rig.Journal.Records[^1].Step);
        }
    }

    [Theory]
    [InlineData("new")]
    [InlineData("stronger")]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("cancelled")]
    [InlineData("unchanged")]
    public void CheckTheSourceZoneThroughReadingTheMainStream(string scenario)
    {
        var rig = PackRig.Tree();
        var source = rig.Disk.Find(In + @"\a.txt")!;
        if (scenario != "new") source.Streams[Stream] = Mark(3);
        var faulty = new Faulty(rig.Disk, rig.Journal);
        using var stop = new CancellationTokenSource();
        var reached = false;
        var blocked = false;
        faulty.Meanwhile = n =>
        {
            if (faulty.Names[n - 1] != "Read" || !source.Open.Any(h => h.ReaderOf is not null && h.Stream == "")) return;
            faulty.Meanwhile = null;
            reached = true;
            blocked = !rig.Disk.MayWrite(source.Path, Stream);
            switch (scenario)
            {
                case "new" or "stronger": source.Streams[Stream] = Mark(4); break;
                case "missing": source.Streams.Clear(); break;
                case "unreadable": faulty.Busy = call => call == "Streams" && source.Open.Count > 0; break;
                case "cancelled": stop.Cancel(); break;
            }
        };
        var result = rig.Pack(rig.Engine(faulty, faulty), stop.Token, items: rig.Choose("a.txt")).Result!;
        Assert.True(reached);
        Assert.Equal(scenario != "new", blocked);
        Assert.True(rig.Disk.MayWrite(source.Path, Stream));
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.Equal("first content", rig.Disk.Text(source));
        if (scenario == "missing") Assert.Empty(source.Streams);
        else Assert.Equal(Mark(scenario is "new" or "stronger" ? 4 : 3), source.Streams[Stream]);
        if (scenario == "unchanged")
        {
            Assert.Equal(PackOutcome.Complete, result.Outcome);
            Assert.Equal(Mark(3), Assert.Single(rig.Made).Streams[Stream]);
            return;
        }
        var expected = scenario switch
        {
            "cancelled" => (PackOutcome.Cancelled, Reason.Cancelled),
            "unreadable" => (PackOutcome.Refused, Reason.InUse),
            _ => (PackOutcome.Failed, Reason.SourceChanged),
        };
        Assert.Equal(expected, (result.Outcome, result.Reason));
        Retained(rig, result, faulty);
        Assert.DoesNotContain("Rename", faulty.Names);
    }

    [Fact]
    public void ASourceThatChangesWhileItIsReadStopsTheRun()
    {
        var rig = PackRig.Tree();
        var source = rig.Disk.Find(In + @"\dir\b.txt")!;
        var faulty = new Faulty(rig.Disk, rig.Journal);
        var changed = false;
        faulty.Meanwhile = n =>
        {
            // As a writer through a mapping would, whom sharing does not stop.
            if (changed || faulty.Names[n - 1] != "Read" || !source.Open.Any(h => h.ReaderOf is not null)) return;
            changed = true;
            source.Changed = rig.Disk.Now();
        };
        var result = rig.Pack(rig.Engine(faulty, faulty)).Result!;
        Assert.True(changed);
        Assert.Equal((PackOutcome.Failed, Reason.SourceChanged, @"dir\b.txt"), (result.Outcome, result.Reason, result.Item));
        Retained(rig, result, faulty);
        Assert.Equal(0, rig.Disk.OpenHandles);
        Assert.Equal("second content, longer", rig.Disk.Text(source));
    }

    [Theory]
    [InlineData("a.txt", false, false)]
    [InlineData(@"dir\b.txt", false, false)]
    [InlineData(@"dir\b.txt", true, false)]
    [InlineData(@"dir\b.txt", false, true)]
    public void SameLengthAndLastWriteDoNotAdmitAReplacement(string name, bool lookAhead, bool invalid)
    {
        var rig = PackRig.Tree();
        if (lookAhead) rig.Disk.Find(In + @"\a.txt")!.Streams[Stream] = Mark(3);
        var calls = new Faulty(rig.Disk, rig.Journal);
        var engine = rig.Engine(calls, calls);
        var plan = rig.Plan(engine);
        var original = rig.Disk.Find(In + @"\" + name)!;
        var folder = name == "a.txt" ? In : In + @"\dir";
        FakeFiles.Remove(original);
        var other = rig.Disk.AddFile(folder, original.Name, new string('x', original.Data.Length));
        other.Modified = original.Modified;
        if (invalid) other.Created = 0;
        Assert.NotEqual(original.Created, other.Created);
        rig.Remember();

        var result = engine.RunPack(plan, null, default);
        Assert.Equal((PackOutcome.Refused, invalid ? Reason.NoValidTime : Reason.SourceChanged, name),
            (result.Outcome, result.Reason, result.Item));
        if (lookAhead) Assert.DoesNotContain("WriteStream", calls.Names);
        Retained(rig, result, calls);
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void AnUnknownCreationTimeInThePackingListDoesNotForbidTheFile()
    {
        var rig = new PackRig();
        var file = rig.Disk.AddFile(In, "a.txt", "first");
        file.Created = 0;
        var items = rig.Choose("a.txt");
        file.Created = rig.Disk.Now();
        rig.Remember();
        var result = rig.Pack(rig.Engine(), items: items).Result;
        Assert.Equal(PackOutcome.Complete, result!.Outcome);
        rig.Kept();
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Fact]
    public void ASourceThatIsNotAsListedOrIsBeingWrittenStopsTheRun()
    {
        Stops(Reason.SourceChanged, PackOutcome.Refused, (rig, file) => file.Modified = rig.Disk.Now());
        Stops(Reason.SourceChanged, PackOutcome.Failed, (_, file) => FakeFiles.Remove(file));
        Stops(Reason.OnlineOnly, PackOutcome.Refused, (_, file) => file.Attributes |= FileAttributes.Offline);
        Stops(Reason.InUse, PackOutcome.Refused,
            (_, file) => new FakeFiles.Handle(file, FakeFiles.Right.Write, FakeFiles.Right.All));

        static void Stops(Reason why, PackOutcome outcome, Action<PackRig, FakeFiles.Node> meddle)
        {
            var rig = PackRig.Tree();
            var engine = rig.Engine();
            var plan = rig.Plan(engine);
            rig.Unchanged();
            var file = rig.Disk.Find(In + @"\dir\b.txt")!;
            meddle(rig, file);
            var open = file.Open.ToArray();
            rig.Remember();
            var result = engine.RunPack(plan, null, default);
            Assert.Equal((outcome, why, @"dir\b.txt"), (result.Outcome, result.Reason, result.Item));
            Retained(rig, result);
            rig.Kept();
            foreach (var handle in open) handle.Dispose();
            Assert.Equal(0, rig.Disk.OpenHandles);
        }
    }

    [Fact]
    public void ANameTakenMeanwhileIsNumberedBeforeTheEnding()
    {
        var rig = PackRig.Tree();
        var engine = rig.Engine();
        var plan = rig.Plan(engine);
        rig.Unchanged();
        rig.Disk.AddFile(Out, "a.zip", "theirs");
        rig.Disk.AddFile(Out, "a (2).zip", "theirs too");
        rig.Remember();
        var result = engine.RunPack(plan, null, default);
        Assert.Equal((PackOutcome.Complete, Out + @"\a (3).zip"), (result.Outcome, result.Location));
        var made = Assert.Single(rig.Made);
        Assert.Equal(result.Location, made.Path);
        Same(PackRig.TreeEntries, PackRig.Entries(made));
        Assert.Equal("a (3).zip", rig.Journal.Records[^1].TargetName);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void AnArchiveThatCannotBeRenamedIsKept()
    {
        var rig = PackRig.Tree();
        var faulty = new Faulty(rig.Disk, rig.Journal) { Busy = name => name == "Rename" };
        var result = rig.Pack(rig.Engine(faulty, faulty)).Result!;
        Assert.Equal((PackOutcome.NotRenamed, Reason.InUse), (result.Outcome, result.Reason));
        Assert.Null(result.Location);
        var temp = Assert.Single(rig.Made);
        Assert.Equal(result.Left, temp.Path);
        Same(PackRig.TreeEntries, PackRig.Entries(temp));
        Assert.Equal(5, rig.Waits.Count);
        Assert.Equal(JournalStep.Failed, rig.Journal.Records[^1].Step);
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Fact]
    public void LostRenameOfAZipWithAnIncompleteIdentityIsStillPending()
    {
        var measure = PackRig.Tree();
        var calls = new Faulty(measure.Disk, measure.Journal);
        Assert.Equal(PackOutcome.Complete, measure.Pack(measure.Engine(calls)).Result!.Outcome);
        var rename = calls.Names.IndexOf("Rename") + 1;
        Assert.True(rename > 0);
        var rig = PackRig.Tree();
        var faulty = new Faulty(rig.Disk, rig.Journal, rename, Fault.LostAfter);
        faulty.Meanwhile = n =>
        {
            if (n == rename + 1) rig.Disk.Find(Out)!.Volume.GivesIds = false;
        };
        var result = rig.Pack(rig.Engine(faulty)).Result;
        Assert.NotNull(result);
        Assert.Equal((PackOutcome.Unknown, Reason.ConnectionLost, 59), (result.Outcome, result.Reason, result.WindowsError));
        Assert.Null(result.Location);
        var intended = Assert.Single(rig.Journal.Records);
        Assert.Equal(JournalStep.Intended, intended.Step);
        Assert.Equal(Out + "\\" + intended.TempName, result.Left);
        var made = Assert.Single(rig.Made);
        Assert.Equal(Out + @"\a.zip", made.Path);
        Same(PackRig.TreeEntries, PackRig.Entries(made));
        Assert.Equal(0, rig.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public void CancellationWithADefinitelyBusyRenameDoesNotStartAnotherWait(int cancelAt)
    {
        var rig = PackRig.Tree(marked: true);
        using var stop = new CancellationTokenSource();
        var tries = 0;
        var calls = new Faulty(rig.Disk, rig.Journal)
        {
            Busy = call =>
            {
                if (call != "Rename") return false;
                if (++tries == cancelAt) stop.Cancel();
                return true;
            },
        };
        var result = rig.Pack(rig.Engine(calls), stop.Token).Result!;
        Assert.Equal(cancelAt, tries);
        Assert.Equal(cancelAt - 1, rig.Waits.Count);
        Assert.Equal((PackOutcome.Cancelled, Reason.Cancelled), (result.Outcome, result.Reason));
        Assert.Null(result.Location);
        var temp = Assert.Single(rig.Made);
        Assert.Equal(temp.Path, result.Left);
        Assert.StartsWith("~ff-", temp.Name);
        Same(PackRig.TreeEntries, PackRig.Entries(temp));
        CheckMark(temp, true);
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    [Theory]
    [InlineData("stream", 1, Reason.CannotKeepStreams)]
    [InlineData("unreadable", 2, Reason.InUse)]
    [InlineData("stamp busy", 1, Reason.InUse)]
    [InlineData("stamp cancelled", 3, Reason.Cancelled)]
    [InlineData("streams cancelled", 4, Reason.Cancelled)]
    [InlineData("wait failed", 2, Reason.SystemError)]
    [InlineData("check failed", 3, Reason.SystemError)]
    [InlineData("identity", 3, Reason.TargetChanged)]
    [InlineData("link", 4, Reason.TargetChanged)]
    [InlineData("cancel", 5, Reason.Cancelled)]
    public void AStoppedRetryKeepsTheArchiveAndAnyAdditionalData(string change, int at, Reason reason)
    {
        var rig = PackRig.Tree();
        rig.Disk.Find(In + @"\a.txt")!.Streams.Add(Stream, Encoding.ASCII.GetBytes(ExtractRig.Mark));
        rig.Remember();
        using var stop = new CancellationTokenSource();
        var tries = 0;
        var faulty = new Faulty(rig.Disk, rig.Journal) { Busy = call => call == "Rename" && ++tries <= at };
        var engine = new FileOperations(faulty, faulty)
        {
            Pause = delay =>
            {
                rig.Waits.Add(delay);
                if (rig.Waits.Count != at) return;
                var zip = rig.Made.Single();
                switch (change)
                {
                    case "stream": zip.Streams.Add(":note:$DATA", [7]); break;
                    case "unreadable": faulty.Busy = call => call == "Streams"; break;
                    case "stamp busy": faulty.Busy = call => call == "Stamp"; break;
                    case "stamp cancelled": faulty.CancelCall = call => call == "Stamp"; break;
                    case "streams cancelled": faulty.CancelCall = call => call == "Streams"; break;
                    case "wait failed": throw new InvalidOperationException();
                    case "check failed":
                        faulty.Meanwhile = _ =>
                        {
                            if (faulty.Names[^1] == "Stamp") throw new InvalidOperationException();
                        };
                        break;
                    case "identity": zip.Id++; break;
                    case "link": zip.Body.Links++; break;
                    case "cancel": stop.Cancel(); break;
                }
            },
        };
        var result = rig.Pack(engine, stop.Token).Result!;
        Assert.Equal(reason == Reason.Cancelled ? PackOutcome.Cancelled : PackOutcome.Failed, result.Outcome);
        Assert.Equal(reason, result.Reason);
        if (change is "streams cancelled" or "stamp cancelled") Assert.Equal(1235, result.WindowsError);
        if (reason == Reason.SystemError) Assert.Equal(new InvalidOperationException().HResult, result.WindowsError);
        if (reason == Reason.InUse) Assert.Equal(32, result.WindowsError);
        Assert.Equal(at, rig.Waits.Count);
        Assert.Equal(at, faulty.Names.Count(name => name == "Rename"));
        Assert.Null(result.Location);
        var temp = Assert.Single(rig.Made);
        Assert.Equal(temp.Path, result.Left);
        Assert.StartsWith("~ff-", temp.Name);
        Same(PackRig.TreeEntries, PackRig.Entries(temp));
        Assert.Equal(ExtractRig.Mark, Encoding.ASCII.GetString(temp.Streams[Stream]));
        if (change == "stream") Assert.Equal((byte)7, Assert.Single(temp.Streams[":note:$DATA"]));
        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
        Assert.Equal(0, rig.Disk.OpenHandles);
        rig.Kept();
    }

    // The other two are answers of a server, and a server is never packed to.
    private static readonly Fault[] Faults =
        [.. Enum.GetValues<Fault>().Where(f => f is not (Fault.OtherAfter or Fault.TakenAfter))];

    private static void CheckMark(FakeFiles.Node zip, bool marked)
    {
        if (!marked) { Assert.Empty(zip.Streams); return; }
        var stream = Assert.Single(zip.Streams);
        Assert.Equal(Stream, stream.Key);
        Assert.Equal(Mark(3), stream.Value);
    }

    private static void Check(PackRig rig, PackPlan plan, PackResult? result, bool marked)
    {
        rig.Kept();
        var made = rig.Made;
        Assert.True(made.Count <= 1, "more than one new item");
        foreach (var item in made)
        {
            var intended = Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended);
            Assert.Equal(Out + '\\' + item.Name, item.Path);
            Assert.False(item.IsFolder);
            var temporary = item.Name.StartsWith("~ff-", StringComparison.Ordinal);
            if (temporary)
            {
                Assert.Matches(@"^~ff-[0-9a-f]{32}\.tmp$", item.Name);
                Assert.Equal(intended.TempName, item.Name);
            }
            else Assert.Matches(@"^a( \(2\))?\.zip$", item.Name);
            // Even a crash can leave content only after its mark was written.
            if (!temporary || item.Data.Length > 0 || item.Streams.Count > 0) CheckMark(item, marked);
            if (temporary && result?.Outcome is not (PackOutcome.NotRenamed or PackOutcome.Unknown)) continue;
            var expected = PackRig.TreeEntries.Where(e => !plan.LeftOut.Any(l =>
                (e.Key.Replace('/', '\\') + '\\').StartsWith(l.Path + '\\', StringComparison.Ordinal))).ToDictionary();
            Same(expected, PackRig.Entries(item));
        }
        if (result is null) return;
        foreach (var item in made) Assert.Contains(item.Path, new[] { result.Left, result.Location });
        if (result.Outcome == PackOutcome.Complete)
        {
            Assert.Null(result.Left);
            var zip = Assert.Single(made);
            Assert.Equal(result.Location, zip.Path);
            Assert.Matches(@"^a( \(2\))?\.zip$", zip.Name);
        }
        else Assert.Null(result.Location);
        if (result.Outcome == PackOutcome.NotRenamed) Assert.Equal(result.Left, Assert.Single(made).Path);
    }

    private static int Count(bool marked)
    {
        var rig = PackRig.Tree(marked);
        var counting = new Faulty(rig.Disk, rig.Journal);
        var (plan, result) = rig.Pack(rig.Engine(counting, counting));
        Assert.Equal(PackOutcome.Complete, result!.Outcome);
        Assert.Equal(marked ? 1 : 0, counting.Names.Count(name => name == "WriteStream"));
        Check(rig, plan, result, marked);
        return counting.Calls;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryCallThatFailsInEveryWayLeavesOnlyWhatIsTold(bool marked)
    {
        var calls = Count(marked);
        var outcomes = new HashSet<PackOutcome>();
        foreach (var fault in Faults)
            for (var at = 1; at <= calls; at++)
            {
                var rig = PackRig.Tree(marked);
                var faulty = new Faulty(rig.Disk, rig.Journal, at, fault);
                var engine = rig.Engine(faulty, faulty);
                PackPlan? plan = null;
                PackResult? result = null;
                try
                {
                    plan = rig.Plan(engine);
                    if (plan.Refused == Reason.None) result = engine.RunPack(plan, null, default);
                }
                catch (Crash) { }
                if (faulty.Crashed) result = null;
                try
                {
                    Assert.True(faulty.Calls >= at);
                    Assert.DoesNotContain("Delete", faulty.Names);
                    if (!faulty.Crashed) Assert.Equal(0, rig.Disk.OpenHandles);
                    if (plan is null) rig.Kept();
                    else Check(rig, plan, result, marked);
                    if (plan?.Refused != Reason.None) Assert.Empty(rig.Made);
                    if (result is null) continue;
                    var call = faulty.Names[at - 1];
                    var missed = fault switch
                    {
                        Fault.FilesLostFrom => false,
                        Fault.LostFrom => faulty.Names.Skip(at - 1).Any(n => n.StartsWith("Journal ", StringComparison.Ordinal)),
                        _ => call.StartsWith("Journal ", StringComparison.Ordinal),
                    };
                    Assert.Equal(missed, result.NotRecorded);
                    // If creation itself cannot be checked, tell the intended location even when nothing was created.
                    if (((fault is Fault.LostFrom or Fault.FilesLostFrom) && call == "CreateFile")
                        || (fault == Fault.FilesLostFrom && call == "Journal Intended"))
                    {
                        Assert.Equal((PackOutcome.Failed, Reason.ConnectionLost, 59), (result.Outcome, result.Reason, result.WindowsError));
                        var intent = Assert.Single(rig.Journal.Records, r => r.Step == JournalStep.Intended);
                        Assert.Equal(Out + '\\' + intent.TempName, result.Left);
                        Assert.Empty(rig.Made);
                    }
                    // A definite failure cannot undo an earlier successful CreateFile.
                    if ((result.Outcome is PackOutcome.Failed or PackOutcome.Refused)
                        && (fault is Fault.Refused or Fault.InUse or Fault.DiskFull or Fault.Lost))
                    {
                        var created = faulty.Names.IndexOf("CreateFile");
                        if (created >= 0 && created < at - 1) Retained(rig, result, faulty);
                        else
                        {
                            Assert.Empty(rig.Made);
                            Assert.Null(result.Left);
                        }
                    }
                    outcomes.Add(result.Outcome);
                }
                catch (Exception e)
                {
                    throw new Xunit.Sdk.XunitException($"{fault} at {at} ({faulty.DescribeCall(at)}), {result?.Outcome}: {e.Message}", e);
                }
            }
        Assert.Superset(new HashSet<PackOutcome>
            { PackOutcome.Complete, PackOutcome.Failed, PackOutcome.NotRenamed, PackOutcome.Unknown }, outcomes);
    }

    [Fact]
    public void AJournalThatCannotBeWrittenFirstMakesNothing()
    {
        var rig = PackRig.Tree();
        var probe = new Faulty(rig.Disk, rig.Journal);
        rig.Pack(rig.Engine(probe, probe));
        var at = probe.Names.IndexOf("Journal Intended") + 1;
        var other = PackRig.Tree();
        var added = new List<string>();
        other.Disk.Added = node => added.Add(node.Name);
        var faulty = new Faulty(other.Disk, other.Journal, at, Fault.Refused);
        var before = other.Disk.Snapshot();
        var result = other.Pack(other.Engine(faulty, faulty)).Result!;
        Assert.Equal((PackOutcome.Failed, Reason.JournalFailed, true), (result.Outcome, result.Reason, result.NotRecorded));
        Assert.Empty(added);
        Assert.DoesNotContain(faulty.Names, n => n is "CreateFile" or "CreateFolder" or "Rename" or "Delete");
        Assert.Equal(before, other.Disk.Snapshot());
        Assert.Equal(0, other.Disk.OpenHandles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellingAtEveryCallReportsAnyCreatedFileOrFinishes(bool marked)
    {
        var calls = Count(marked);
        var cancelled = 0;
        for (var at = 1; at <= calls; at++)
        {
            var rig = PackRig.Tree(marked);
            using var stop = new CancellationTokenSource();
            var faulty = new Faulty(rig.Disk, rig.Journal) { Meanwhile = n => { if (n == at) stop.Cancel(); } };
            var engine = rig.Engine(faulty, faulty);
            PackPlan? plan = null;
            PackResult? result = null;
            try
            {
                plan = rig.Plan(engine, stop: stop.Token);
            }
            catch (OperationCanceledException error) when (stop.IsCancellationRequested)
            {
                Assert.Equal(stop.Token, error.CancellationToken);
            }
            try
            {
                if (plan is not null)
                {
                    Assert.Equal(Reason.None, plan.Refused);
                    result = engine.RunPack(plan, null, stop.Token);
                    Assert.NotNull(result);
                }
                Assert.True(stop.IsCancellationRequested);
                Assert.Equal(0, rig.Disk.OpenHandles);
                if (plan is null) rig.Kept();
                else Check(rig, plan, result, marked);
                if (result is null or { Outcome: PackOutcome.Cancelled })
                {
                    cancelled++;
                    if (result is not null) Assert.Equal(Reason.Cancelled, result.Reason);
                    Assert.DoesNotContain("Delete", faulty.Names);
                    if (faulty.Names.Contains("CreateFile"))
                    {
                        Assert.NotNull(result);
                        Retained(rig, result, faulty);
                    }
                    else
                    {
                        Assert.Null(result?.Left);
                        Assert.Empty(rig.Made);
                    }
                }
                else Assert.Equal(PackOutcome.Complete, result.Outcome);
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"cancel at {at} ({faulty.DescribeCall(at)}), {result?.Outcome}: {e.Message}", e);
            }
        }
        Assert.True(cancelled > 10);
    }

    public enum Meddling { AddFile, Change, ChangeSameSize, Delete, TakeName }

    [Theory]
    [InlineData(Meddling.AddFile, false), InlineData(Meddling.AddFile, true)]
    [InlineData(Meddling.Change, false), InlineData(Meddling.Change, true)]
    [InlineData(Meddling.ChangeSameSize, false), InlineData(Meddling.ChangeSameSize, true)]
    [InlineData(Meddling.Delete, false), InlineData(Meddling.Delete, true)]
    [InlineData(Meddling.TakeName, false), InlineData(Meddling.TakeName, true)]
    public void WhatAnotherProgramDidAtAnyCallNeverMakesAWrongArchive(Meddling what, bool marked)
    {
        var calls = Count(marked);
        var met = 0;
        var finishedWithChange = 0;
        var additionsAfterListing = 0;
        var changedDuringPacking = 0;
        const string source = In + @"\dir\b.txt";
        const string entry = "dir/b.txt";
        var replacement = what == Meddling.Change ? "changed" : new string('x', PackRig.TreeEntries[entry].Length);
        for (var at = 1; at <= calls; at++)
        {
            var rig = PackRig.Tree(marked);
            var original = rig.Disk.Snapshot();
            var faulty = new Faulty(rig.Disk, rig.Journal);
            var theirs = new List<(FakeFiles.Node Node, string Content)>();
            var did = false;
            bool? changedBeforeListing = null;
            rig.List = (path, _) =>
            {
                if (path == In + @"\dir") changedBeforeListing ??= did;
                return rig.Disk.List(path);
            };
            faulty.Meanwhile = n =>
            {
                if (n != at) return;
                var file = rig.Disk.Find(source)!;
                if (what == Meddling.TakeName)
                {
                    if (rig.Disk.Find(Out + @"\a.zip") is not null) return;
                    theirs.Add((rig.Disk.AddFile(Out, "a.zip", "theirs"), "theirs"));
                }
                else if (what == Meddling.AddFile)
                {
                    // Also into the target folder, and into a source folder.
                    theirs.Add((rig.Disk.AddFile(Out, "theirs.txt", "theirs"), "theirs"));
                    theirs.Add((rig.Disk.AddFile(In + @"\dir", "theirs.txt", "theirs"), "theirs"));
                }
                else if (!FakeFiles.Allows(file, what == Meddling.Delete ? FakeFiles.Right.Delete : FakeFiles.Right.Write)) return;
                else if (what == Meddling.Delete)
                {
                    FakeFiles.Remove(file);
                    original.Remove(source);
                }
                else
                {
                    file.Data = Encoding.UTF8.GetBytes(replacement);
                    file.Modified = file.Changed = rig.Disk.Now();
                    original[source] = rig.Disk.Snapshot()[source];
                }
                did = true;
                met++;
            };
            var engine = rig.Engine(faulty, faulty);
            var (plan, result) = rig.Pack(engine);
            try
            {
                Assert.True(faulty.Calls >= at);
                Assert.Equal(0, rig.Disk.OpenHandles);
                var after = rig.Disk.Snapshot();
                foreach (var (path, expected) in original) Assert.Equal(expected, after[path]);
                if (did && what == Meddling.Delete) Assert.False(after.ContainsKey(source));
                foreach (var (node, content) in theirs)
                {
                    Assert.Same(node, rig.Disk.Find(node.Path));
                    Assert.Equal(content, rig.Disk.Text(node));
                }
                var ours = rig.Made.Where(m => !theirs.Any(t => t.Node == m)).ToArray();
                Assert.DoesNotContain("Delete", faulty.Names);
                if (what == Meddling.AddFile) Assert.Equal(PackOutcome.Complete, result?.Outcome);
                if (result?.Location is { } location)
                {
                    Assert.Null(result.Left);
                    if (did) finishedWithChange++;
                    Assert.Equal(PackOutcome.Complete, result.Outcome);
                    Assert.Equal(what == Meddling.TakeName && did ? Out + @"\a (2).zip" : Out + @"\a.zip", location);
                    var zip = Assert.Single(ours);
                    Assert.Equal(location, zip.Path);
                    CheckMark(zip, marked);
                    // A completed archive must match the first listing, even if a file changed after reading.
                    Assert.NotNull(changedBeforeListing);
                    var contents = new Dictionary<string, string>(PackRig.TreeEntries, StringComparer.Ordinal);
                    if (changedBeforeListing.Value)
                    {
                        if (what == Meddling.AddFile) contents.Add("dir/theirs.txt", "theirs");
                        if (what == Meddling.Delete) Assert.True(contents.Remove(entry));
                        if (what is Meddling.Change or Meddling.ChangeSameSize) contents[entry] = replacement;
                    }
                    else if (did && what == Meddling.AddFile) additionsAfterListing++;
                    Same(contents, PackRig.Entries(zip));
                }
                else
                {
                    Assert.NotEqual(PackOutcome.Complete, result?.Outcome);
                    if (what == Meddling.TakeName)
                    {
                        Assert.Equal(Reason.NameTaken, plan.Refused);
                        Assert.Null(result?.Left);
                        Assert.Empty(ours);
                    }
                    if (what is Meddling.Change or Meddling.ChangeSameSize or Meddling.Delete)
                    {
                        Assert.True(did);
                        Assert.False(changedBeforeListing);
                        Assert.Equal(Reason.None, plan.Refused);
                        Assert.NotNull(result);
                        var temp = Assert.Single(ours);
                        Assert.Equal(temp.Path, result.Left);
                        Assert.Equal(rig.Journal.Records[0].TempName, temp.Name);
                        var deleted = what == Meddling.Delete;
                        Assert.Equal(deleted ? PackOutcome.Failed : PackOutcome.Refused, result.Outcome);
                        Assert.Equal(Reason.SourceChanged, result.Reason);
                        Assert.Equal(@"dir\b.txt", result.Item);
                        Assert.Equal(deleted ? (int)FsKind.NotFound : 0, result.WindowsError);
                        Assert.DoesNotContain("Rename", faulty.Names);
                        Assert.Equal([JournalStep.Intended, JournalStep.Failed], rig.Journal.Records.Select(r => r.Step));
                        changedDuringPacking++;
                    }
                }
            }
            catch (Exception e)
            {
                throw new Xunit.Sdk.XunitException($"{what} at {at} ({faulty.DescribeCall(at)}), {result?.Outcome}: {e.Message}", e);
            }
        }
        Assert.True(met > 0);
        Assert.True(finishedWithChange > 0);
        if (what == Meddling.AddFile) Assert.InRange(additionsAfterListing, 1, met - 1);
        if (what is Meddling.Change or Meddling.ChangeSameSize or Meddling.Delete) Assert.True(changedDuringPacking > 0);
    }
}

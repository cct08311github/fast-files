using System.Security.Cryptography;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    private static OperationRequest Copying(string from, string to, params string[] names) =>
        new(OperationKind.Copy, Choose(from, names), to, null);

    private static void Mark(string path) => File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

    private static bool Same(string a, string b) => File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));

    [Theory]
    [InlineData(null)]
    [InlineData("Open TempAttributes")]
    [InlineData("Open ChangeFile")]
    public void F161_ACancelledCopyPreservesANewStreamAtEitherCleanupOpen(string? before)
    {
        var from = Box.Folder("from");
        var to = Box.Folder("to");
        var source = Box.File(from, "seed.bin", "seed");
        File.WriteAllText(source + ":bud", "green");
        var calls = new Faulty(Files, _journal);
        var engine = new FileOperations(calls, calls);
        var plan = engine.PrepareInteractive(Copying(from, to, "seed.bin"), default);
        var answers = engine.DecideConflicts(plan).Confirm();
        using var stop = new CancellationTokenSource();
        var added = false;
        calls.Meanwhile = n =>
        {
            var step = calls.Names[n - 1];
            if (step == "Journal TempComplete") stop.Cancel();
            if (added || !stop.IsCancellationRequested || step != before) return;
            var path = Path.Combine(to, _journal.Records[0].TempName!);
            using (var stream = new FileStream(path + ":late", FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                stream.Write([2, 5, 8]);
            added = true;
        };
        var result = engine.Execute(plan, answers, null, stop.Token);
        var item = ExpectItem("cancel after preparation", Outcome.Cancelled, Reason.Cancelled, result);
        var temp = _journal.Records[0].TempName!;
        Expect("new stream", before ?? "none", added ? "written" : "none", added == (before is not null));
        Expect("source", "intact", "read back", File.ReadAllText(source) == "seed" && File.ReadAllText(source + ":bud") == "green");
        Expect("reported name", "matches what remains", item.TempLeft ?? "none", item.TempLeft == (before is null ? null : temp));
        var last = _journal.Records[^1].Step;
        var expected = before is null ? JournalStep.Failed : JournalStep.TempComplete;
        Expect("last record", expected.ToString(), last.ToString(), last == expected);
        if (before is null) ExpectNames("cleaned up", to);
        else
        {
            ExpectNames("only the temporary file", to, temp);
            var path = Path.Combine(to, temp);
            Expect("preserved data", "all three streams", "read back", Same(source, path)
                && Same(source + ":bud", path + ":bud") && File.ReadAllBytes(path + ":late").AsSpan().SequenceEqual(new byte[] { 2, 5, 8 }));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F39_ACopyIsWholeAndKeepsMarkTimeAndAttributes(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "目的")).FullName;
        var large = new byte[5 << 20];
        new Random(2).NextBytes(large);
        File.WriteAllBytes(Path.Combine(from, "large.bin"), large);
        Box.File(from, "中文.txt", "中文");
        Box.File(from, "empty.txt", "");
        // Read-only and the internet mark apart and together, and more streams than one, so that a failure says which.
        var mark = Box.File(from, "mark.txt");
        Mark(mark);
        File.SetAttributes(Box.File(from, "readonly.txt"), FileAttributes.ReadOnly);
        var locked = Box.File(from, "locked.txt");
        Mark(locked);
        File.SetAttributes(locked, FileAttributes.ReadOnly);
        var streams = Box.File(from, "streams.txt");
        File.WriteAllText(streams + ":one", "1");
        File.WriteAllText(streams + ":two", "22");
        var third = new byte[70_000];
        new Random(3).NextBytes(third);
        File.WriteAllBytes(streams + ":three", third);
        string[] names = ["empty.txt", "large.bin", "locked.txt", "mark.txt", "readonly.txt", "streams.txt", "中文.txt"];

        var failed = new List<string>();
        WindowsFiles.CopyTrace = failed.Add;
        OperationResult result;
        try { result = Do(Copying(Path.Combine(seen, "from"), Path.Combine(seen, "目的"), names)); }
        finally { WindowsFiles.CopyTrace = null; }
        Note("calls that failed on handles of running copies", failed.Count == 0 ? "none" : string.Join("; ", failed.Distinct()));
        foreach (var item in result.Items)
            Expect($"copy of item {item.Number}", "Done", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}", item.Outcome == Outcome.Done);
        ExpectNames("target", to, names);
        foreach (var name in names)
        {
            var (a, b) = (Path.Combine(from, name), Path.Combine(to, name));
            Expect($"content of {name}", "equal", File.Exists(b) && Same(a, b) ? "equal" : "not equal", File.Exists(b) && Same(a, b));
            Expect($"time of {name}", $"{File.GetLastWriteTimeUtc(a):O}", $"{File.GetLastWriteTimeUtc(b):O}",
                File.GetLastWriteTimeUtc(a) == File.GetLastWriteTimeUtc(b));
        }
        foreach (var stream in new[] { "mark.txt:Zone.Identifier", "locked.txt:Zone.Identifier", "streams.txt:one", "streams.txt:two" })
        {
            var kept = File.Exists(Path.Combine(to, stream));
            Expect($"stream {stream}", "there", kept ? "there" : "lost", kept);
        }
        // Every named stream, by name, size and bytes, and not only that one is there.
        foreach (var name in names)
        {
            var (a, b) = (NamedStreams(from, name), NamedStreams(to, name));
            Expect($"named streams of {name}", a, b, a == b);
        }
        foreach (var name in new[] { "readonly.txt", "locked.txt" })
        {
            var readOnly = File.Exists(Path.Combine(to, name)) && File.GetAttributes(Path.Combine(to, name)).HasFlag(FileAttributes.ReadOnly);
            Expect($"read-only {name}", "kept", readOnly ? "kept" : "lost", readOnly);
        }

        // The bytes that Windows reports while it copies, which lie at an offset of its message. Inside one share the
        // server copies by itself and 5 MB came in one step, so there the file is larger (see F53 for the steps).
        var length = share ? 64 << 20 : 5 << 20;
        var steps = new byte[length];
        new Random(5).NextBytes(steps);
        File.WriteAllBytes(Path.Combine(from, "steps.bin"), steps);
        var reported = new List<long>();
        var alone = Directory.CreateDirectory(Path.Combine(local, "alone")).FullName;
        Operations.Execute(Plan(Copying(Path.Combine(seen, "from"), Path.Combine(seen, "alone"), "steps.bin")), Nothing,
            new Heard(p => { if (p.Phase == OperationPhase.Copying) reported.Add(p.Bytes); }), default);
        // A wrong offset in the message of the callback would give numbers that do not run up to the length. The first
        // numbers are those of the start, before any byte.
        var rising = reported.Distinct().ToList();
        var runs = rising.Count > 2 && rising[0] == 0 && rising[1] >= 4096 && rising[1] < length
            && reported.Zip(reported.Skip(1)).All(p => p.First <= p.Second) && reported[^1] == length;
        Expect("bytes reported of the running copy", $"rising in several steps to {length}",
            $"{reported.Count} reports: {string.Join(" ", rising.Take(8))} ... {string.Join(" ", rising.TakeLast(2))}", runs);

        // An empty file has a callback too, without which no copy is taken.
        var empty = new Silent();
        var copied = Files.Copy(HeldFolder(Path.Combine(seen, "from")), "empty.txt", HeldFolder(Path.Combine(seen, "alone")), "empty.txt", empty);
        Expect("the callback of an empty file", "done, called", $"{(copied.Ok ? "done" : $"error {copied.Code}")}, {(empty.Called ? "called" : "not called")}",
            copied.Ok && empty.Called);

        ExpectItem("again, onto what is there", Outcome.Skipped, Reason.NoAnswer,
            Do(Copying(Path.Combine(seen, "from"), Path.Combine(seen, "目的"), "中文.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F40_ACopyRefusesAChangedSourceAndTakesLongPaths(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var file = Box.File(from, "a.txt", "first");
        var plan = Plan(Copying(Path.Combine(seen, "from"), Path.Combine(seen, "to"), "a.txt"));
        File.Delete(file);
        Box.File(from, "a.txt", "another, longer");
        ExpectItem("a source replaced after the listing", Outcome.Refused, Reason.SourceChanged, Operations.Execute(plan, Nothing, null, default));
        ExpectNames("nothing there", to);

        // Name, size and time of writing as before: only which file it is tells them apart.
        var twin = Box.File(from, "twin.txt", "first");
        var written = File.GetLastWriteTimeUtc(twin);
        var again = Plan(Copying(Path.Combine(seen, "from"), Path.Combine(seen, "to"), "twin.txt"));
        File.Move(twin, Path.Combine(local, "old twin.txt"));
        Box.File(from, "twin.txt", "other");
        File.SetLastWriteTimeUtc(twin, written);
        ExpectItem("another file with the same size and time", Outcome.Refused, Reason.SourceChanged,
            Operations.Execute(again, Nothing, null, default));
        ExpectNames("still nothing there", to);
        File.Delete(twin);

        var deep = Box.Root;
        for (var i = 0; i < 6; i++) deep = Path.Combine(deep, new string('長', 50) + i);
        Directory.CreateDirectory(deep);
        var deepSeen = share ? Share(Box.Root).Of(deep) : deep;
        ExpectItem("into a path of over 260 characters", Outcome.Done, Reason.None,
            Do(Copying(Path.Combine(seen, "from"), deepSeen, "a.txt")));
        ExpectNames("there", deep, "a.txt");

        var elsewhere = Box.Folder("elsewhere");
        var target = Directory.CreateDirectory(Path.Combine(local, "empty")).FullName;
        var swapped = Plan(Copying(Path.Combine(seen, "from"), Path.Combine(seen, "empty"), "a.txt"));
        Directory.Delete(target);
        Other.Junction(target, elsewhere);
        var result = Operations.Execute(swapped, Nothing, null, default).Items[0];
        Expect("copy into a folder swapped for a junction", "not done", $"{result.Outcome}, {result.Reason}", result.Outcome != Outcome.Done);
        ExpectNames("the junction's target", elsewhere);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F41_ACopyOfAFileInUse(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var file = Box.File(from, "a.txt", "content");
        var request = Copying(Path.Combine(seen, "from"), Path.Combine(seen, "to"), "a.txt");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            ExpectItem("open for writing elsewhere and unchanged", Outcome.Done, Reason.CopiedWhileOpen, Do(request));
        ExpectNames("target", to, "a.txt");
        File.Delete(Path.Combine(to, "a.txt"));
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            ExpectItem("open and sharing nothing", Outcome.Refused, Reason.InUse, Do(request));
        ExpectNames("nothing left", to);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F42_AFullDiskLeavesNoPartAndNoTemporaryFile(bool share)
    {
        var disk = Keep(new TestDisk(Box, "ntfs", 20));
        var seen = share ? Share(disk.Root).Unc : disk.Root;
        var from = Box.Folder("from");
        File.WriteAllBytes(Path.Combine(from, "large.bin"), new byte[40 << 20]);
        var item = ExpectItem("a file larger than the disk", Outcome.Failed, Reason.DiskFull, Do(Copying(from, seen, "large.bin")));
        Expect("temporary file reported as left", "none", item.TempLeft ?? "none", item.TempLeft is null);
        var after = Names(disk.Root);
        Expect("neither the file nor a temporary one on the disk", "none", after,
            !after.Contains("large.bin", StringComparison.Ordinal) && !after.Contains("~ff-", StringComparison.Ordinal));
    }

    [Fact]
    public void F43_AClosedSessionDuringACopyLeavesNoNameWithAPart()
    {
        // It closes sessions of the file server, which only a machine that is thrown away may have done to it.
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            const string reason = "Closes server sessions, so it runs only on a GitHub-hosted runner.";
            Note("not run", reason);
            Assert.Skip(reason);
        }
        var local = Box.Folder("work");
        var share = Share(Box.Root);
        var from = Box.Folder("from");
        var content = new byte[64 << 20];
        new Random(3).NextBytes(content);
        File.WriteAllBytes(Path.Combine(from, "large.bin"), content);
        var closed = "not reached";
        var progress = new Once(() => closed = Run.PowerShell(
            "$root = $env:FF_PATH + '\\'; $ids = @(Get-SmbOpenFile | Where-Object { " +
            "$_.ClientComputerName -match '^(\\[::1\\]|::1|127\\.0\\.0\\.1)$' -and " +
            "$_.Path.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase) } | " +
            "Select-Object -ExpandProperty SessionId -Unique); " +
            "foreach ($id in $ids) { Close-SmbSession -SessionId $id -Force }; \"closed $($ids.Count)\"",
            ("FF_PATH", share.Local)).Trim());
        var item = Operations.Execute(Plan(Copying(from, share.Of(local), "large.bin")), Nothing, progress, default).Items[0];
        Expect("Close-SmbSession during the copy", "closed 1 or more", closed,
            closed.StartsWith("closed ", StringComparison.Ordinal) && closed != "closed 0");
        var copy = Path.Combine(local, "large.bin");
        var whole = !File.Exists(copy) || File.ReadAllBytes(copy).AsSpan().SequenceEqual(content);
        Expect("the name is absent or whole", "True", $"{whole}", whole);
        Expect("done only with the whole file", "consistent", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}",
            item.Outcome != Outcome.Done || File.Exists(copy) && whole);
        var others = Directory.GetFileSystemEntries(local).Select(Path.GetFileName).Where(n => n != "large.bin").ToList();
        Note("what else is left on the server", $"{string.Join(", ", others)}; told: {item.TempLeft ?? "nothing"}");
        Expect("anything left is told", "yes", others.Count == 0 || item.TempLeft is not null ? "yes" : "no",
            others.Count == 0 || item.TempLeft is not null);
    }

    private sealed class Heard(Action<OperationProgress> then) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value) => then(value);
    }

    // Each named stream of a file with its size and a digest of its bytes, in the order of the names.
    private string NamedStreams(string folder, string name)
    {
        var item = Item(HeldFolder(folder), name, Use.Look);
        var error = Files.Streams(item, out var streams);
        // Two lists that could not be read would otherwise count as equal.
        Assert.True(error.Ok, $"Could not list the streams of \"{name}\": error {error.Code}");
        return string.Join(" ", streams.OrderBy(s => s.Name, StringComparer.Ordinal).Select(s =>
            $"{s.Name}={s.Size}/{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(folder, name) + s.Name)))[..16]}"));
    }

    private static string Times(string path)
    {
        var error = new WindowsFileSystem().LookAt(path, out var stamp);
        return error.Ok ? $"written {stamp!.Modified}, changed {stamp.Changed}, size {stamp.Size}" : $"error {error.Code}";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F44_AWriteInPlaceDuringACopy(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var content = new byte[24 << 20];
        new Random(4).NextBytes(content);
        var patch = new byte[4096];
        var file = Path.Combine(from, "a.bin");
        var path = Path.Combine(seen, "from", "a.bin");
        var copy = Path.Combine(to, "a.bin");
        var request = () => Copying(Path.Combine(seen, "from"), Path.Combine(seen, "to"), "a.bin");

        foreach (var mapped in new[] { false, true })
        {
            var how = mapped ? "a mapping with only its view left" : "a handle that stays open";
            File.Delete(copy);
            File.WriteAllBytes(file, content);
            Mapping? view = null;
            FileStream? writer = null;
            string before;
            string? during = null;
            ItemResult item;
            try
            {
                view = mapped ? new Mapping(path) : null;
                writer = mapped ? null : new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                if (mapped)
                {
                    // This open must report the mapped writer even after its original handle was closed.
                    var alone = Other.TryOpen(path, Native.FileReadData, Native.ShareRead);
                    ExpectError("opening it sharing only reading while only a view writes", 32, alone);
                }
                before = Times(file);
                var once = new Once(() =>
                {
                    if (view is not null)
                    {
                        view.Write(content.Length - patch.Length, patch);
                    }
                    else
                    {
                        writer!.Position = content.Length - patch.Length;
                        writer.Write(patch);
                        writer.Flush();
                    }
                    during = Times(file);
                });
                item = Operations.Execute(Plan(request()), Nothing, once, default).Items[0];
            }
            finally
            {
                view?.Dispose();
                writer?.Dispose();
            }
            Note($"times ({how})", $"before: {before}, written: {during}, closed: {Times(file)}");
            var holds = !File.Exists(copy) ? "no copy"
                : Same(file, copy) ? "the new content" : File.ReadAllBytes(copy).AsSpan().SequenceEqual(content) ? "the old content" : "a mixture";
            Expect($"the write during the copy happened ({how})", "yes", during is null ? "no" : "yes", during is not null);
            var after = File.ReadAllBytes(file);
            var changed = !after.AsSpan().SequenceEqual(content) && after.Length == content.Length
                && after.AsSpan(0, after.Length - patch.Length).SequenceEqual(content.AsSpan(0, content.Length - patch.Length))
                && after.AsSpan(after.Length - patch.Length).SequenceEqual(patch);
            Expect($"source changed only at the written tail ({how})", "yes", changed ? "yes" : "no", changed);
            var observed = $"{item.Outcome}, {item.Reason}, {holds}";
            Expect($"never plainly done with {how}", "not plainly done", observed, item is not { Outcome: Outcome.Done, Reason: Reason.None });
        }

        // The other order: the source of a copy is held first, then somebody tries to get to write.
        Box.File(from, "held.bin", "held");
        var held = Path.Combine(seen, "from", "held.bin");
        Item(HeldFolder(Path.Combine(seen, "from")), "held.bin", Use.Read);
        ExpectError("opening a held source to write to it", 32, Other.TryOpen(held, Native.FileWriteData));
        string mapping;
        try
        {
            using var view = new Mapping(held);
            mapping = "made";
        }
        catch (IOException error) when ((error.HResult & 0xffff) == 32) { mapping = "refused"; }
        Expect("a writable mapping of a held source", "refused", mapping, mapping == "refused");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F45_NothingLeadsARunningCopyOutOfItsFolder(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var elsewhere = Box.Folder("elsewhere");
        var content = new byte[24 << 20];
        new Random(5).NextBytes(content);
        File.WriteAllBytes(Path.Combine(from, "a.bin"), content);
        var tried = 0;
        var once = new Once(() =>
        {
            // By the way the program sees the folder, and on a share also from the side of the server.
            foreach (var folder in new[] { Path.Combine(seen, "to"), to }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var anchors = Directory.GetFiles(folder, "~ff-*.hold");
                Expect($"anchor seen in {folder}", "1", $"{anchors.Length}", anchors.Length == 1);
                if (anchors.Length != 1) continue;
                tried++;
                void Refused(string what, int error) =>
                    Expect($"{what} by {folder}", "refused", error == 0 ? "done" : $"error {error}", error != 0);
                // Out of the folder by the same way, so that crossing to another volume is not what refuses it.
                ExpectError($"move the anchor away by {folder}", 32,
                    Other.Move(anchors[0], Path.Combine(Path.GetDirectoryName(folder)!, "anchor")));
                Refused("delete the anchor", Other.DeleteFile(anchors[0]));
                Refused("delete the anchor with POSIX semantics", Other.DeletePosix(anchors[0]));
                Refused("rename the target folder", Other.Move(folder, folder + "-moved"));
                Refused("turn the target folder into a junction", Other.MakeJunction(folder, elsewhere));
            }
        });
        var item = Operations.Execute(Plan(Copying(Path.Combine(seen, "from"), Path.Combine(seen, "to"), "a.bin")), Nothing, once, default).Items[0];
        Expect("acted during the copy", "yes", tried > 0 ? "yes" : "no", tried > 0);
        ExpectNames("nothing outside the held folder", elsewhere);
        Expect("the copy", "Done, None", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}, left {item.TempLeft}",
            item is { Outcome: Outcome.Done, Reason: Reason.None });
        ExpectNames("in the target", to, "a.bin");
    }

    // Before anything of the item is there, the anchor is all that keeps the empty target from becoming a junction.
    private sealed class AtTheStart(Action action) : IOperationJournal
    {
        private bool _done;

        public void Write(JournalRecord record)
        {
            if (_done || record.Step != JournalStep.Intended) return;
            _done = true;
            action();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void F52_ATargetThatHoldsOnlyTheAnchorStaysWhatItIs(bool share, bool move)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var elsewhere = Box.Folder("elsewhere");
        Box.File(from, "a.txt");
        var tried = 0;
        var journal = new AtTheStart(() =>
        {
            foreach (var folder in new[] { Path.Combine(seen, "to"), to }.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var there = Directory.GetFileSystemEntries(folder);
                Expect($"only the anchor in {folder}", "yes", string.Join(" ", there.Select(Path.GetFileName)),
                    there.Length == 1 && there[0].EndsWith(".hold", StringComparison.Ordinal));
                if (there.Length != 1) continue;
                tried++;
                void Refused(string what, int error) =>
                    Expect($"{what} by {folder}", "refused", error == 0 ? "done" : $"error {error}", error != 0);
                // Out of the folder by the same way, so that crossing to another volume is not what refuses it.
                ExpectError($"move the anchor away by {folder}", 32,
                    Other.Move(there[0], Path.Combine(Path.GetDirectoryName(folder)!, "anchor")));
                Refused("delete the anchor", Other.DeleteFile(there[0]));
                Refused("delete the anchor with POSIX semantics", Other.DeletePosix(there[0]));
                Refused("turn the target folder into a junction", Other.MakeJunction(folder, elsewhere));
            }
        });
        var operations = FileOperations.ForWindows(journal);
        var request = move ? Moving(Path.Combine(seen, "from"), Path.Combine(seen, "to"), "a.txt")
            : Copying(Path.Combine(seen, "from"), Path.Combine(seen, "to"), "a.txt");
        var item = operations.Execute(operations.Prepare(request, default), new(new Dictionary<int, ConflictChoice>(), Confirmed.KeepsOldPermissions), null, default).Items[0];
        Expect("acted before the change", "yes", tried > 0 ? "yes" : "no", tried > 0);
        Expect("the operation", "Done, None", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}",
            item is { Outcome: Outcome.Done, Reason: Reason.None });
        ExpectNames("nothing outside the held folder", elsewhere);
        ExpectNames("in the target", to, "a.txt");
    }

    private sealed class Once(Action action) : IProgress<OperationProgress>
    {
        private bool _done;

        public void Report(OperationProgress value)
        {
            // The start of a copy is told before any byte; this waits for one that the copy itself reports.
            if (_done || value.Phase != OperationPhase.Copying || value.Bytes == 0) return;
            _done = true;
            action();
        }
    }
}

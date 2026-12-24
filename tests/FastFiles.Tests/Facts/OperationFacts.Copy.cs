using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    private static OperationRequest Copying(string from, string to, params string[] names) =>
        new(OperationKind.Copy, Choose(from, names), to, null);

    private static void Mark(string path) => File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");

    private static bool Same(string a, string b) => File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));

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
        var locked = Box.File(from, "locked.txt");
        Mark(locked);
        File.SetAttributes(locked, FileAttributes.ReadOnly);
        string[] names = ["empty.txt", "large.bin", "locked.txt", "中文.txt"];

        var result = Do(Copying(Path.Combine(seen, "from"), Path.Combine(seen, "目的"), names));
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
        var kept = File.Exists(Path.Combine(to, "locked.txt:Zone.Identifier"));
        Expect("internet mark", "there", kept ? "there" : "lost", kept);
        var readOnly = File.GetAttributes(Path.Combine(to, "locked.txt")).HasFlag(FileAttributes.ReadOnly);
        Expect("read-only", "kept", readOnly ? "kept" : "lost", readOnly);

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

    private sealed class Once(Action action) : IProgress<OperationProgress>
    {
        private bool _done;

        public void Report(OperationProgress value)
        {
            if (_done) return;
            _done = true;
            action();
        }
    }
}

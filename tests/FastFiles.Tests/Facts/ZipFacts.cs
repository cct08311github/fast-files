using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Viewing, unpacking and making ZIP files on NTFS, and what other programs of Windows make of them.</summary>
[SupportedOSPlatform("windows")]
public sealed class ZipFacts : WindowsFacts
{
    private const string Mark = "[ZoneTransfer]\r\nZoneId=3\r\n";
    private const string HostMark = Mark + "HostUrl=https://example.invalid/a.zip\r\n";

    private static FileOperations Engine() => FileOperations.ForWindows(new MemoryJournal());

    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    private static Selection Choose(string folder, params string[] names)
    {
        var listing = FolderReader.Read(folder, new SortOrder(SortColumn.Name, false), null, default);
        var indexes = Enumerable.Range(0, listing.Count).Where(i => names.Length == 0 || names.Contains(listing[i].Name));
        var selection = Selection.From(listing, indexes, out var why);
        Assert.True(selection is not null, $"Nothing selected in {folder}: {why}, {listing.Problem}");
        return selection!;
    }

    private void Pack(Selection items, string to, string name)
    {
        var engine = Engine();
        var plan = engine.PreparePack(items, to, name, null, Stop);
        Expect($"{name}: plan of packing", "None, 0 left out", $"{plan.Refused}, {plan.LeftOut.Count} left out",
            plan.Refused == Reason.None && plan.LeftOut.Count == 0);
        var result = engine.RunPack(plan, null, Stop);
        var whole = result.Outcome == PackOutcome.Complete;
        Expect($"{name}: packed", "Complete", $"{result.Outcome}, {result.Reason}, error {result.WindowsError}", whole);
        Assert.True(whole);
    }

    private (ExtractResult Result, IReadOnlyList<ZipEntry> Entries) Unpack(FileOperations engine, string folder, string name,
        string to, ZipNameCoding coding = ZipNameCoding.Automatic, IProgress<OperationProgress>? progress = null,
        CancellationToken? cancel = null)
    {
        var opening = engine.OpenArchive(Choose(folder, name), Stop);
        Assert.True(opening.Archive is not null, $"{name} not opened: {opening.Reason}, {opening.WindowsError}, {opening.Problem}");
        using var archive = opening.Archive!;
        var contents = ZipContents.Build(archive.Reader,
            ZipNames.For(archive.Reader.Entries, coding, ZipNames.OemPage()), Stop);
        var plan = engine.PrepareExtract(archive, contents, null, to, Stop);
        Assert.True(plan.Refused == Reason.None, $"{name}: {plan.Refused}, {plan.WindowsError}");
        return (engine.RunExtract(plan, progress, cancel ?? Stop), archive.Reader.Entries);
    }

    private static string Describe(ExtractResult result) => $"{result.Outcome}, {result.Reason}, error {result.WindowsError}; "
        + string.Join(", ", result.Failures.Select(f => $"{f.Path} {f.Fault} {f.Reason} {f.WindowsError}"));

    /// <summary>The folder that was made, when all of the archive went into it.</summary>
    private string Whole(string what, ExtractResult result)
    {
        var whole = result.Outcome == ExtractOutcome.Complete && result.LeftOut.Count == 0;
        Expect($"{what}: unpacked", "Complete, nothing left out", $"{Describe(result)} {result.LeftOut.Count} left out", whole);
        Assert.True(whole);
        return result.Location!;
    }

    /// <summary>Every item below a folder by its exact name, with the content of the files.</summary>
    private static string Tree(string root)
    {
        var all = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = true };
        var from = Other.Exact(root);
        return string.Join("; ", Directory.GetFileSystemEntries(from, "*", all)
            .Select(path => Path.GetRelativePath(from, path).Replace('\\', '/') + (Directory.Exists(path)
                ? "/" : "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))[..16]))
            .Order(StringComparer.Ordinal));
    }

    private void ExpectTree(string what, string expected, string folder)
    {
        var observed = Directory.Exists(folder) ? Tree(folder) : "no folder";
        Expect(what, expected, observed, observed == expected);
    }

    private static string Times(string root) => string.Join("; ", Directory
        .GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(path => $"{Path.GetRelativePath(root, path)} {File.GetLastWriteTimeUtc(path).Ticks}"));

    private static string Zone(string path)
    {
        try { return Encoding.Latin1.GetString(File.ReadAllBytes(path + ":Zone.Identifier")); }
        catch (FileNotFoundException) { return "none"; }
    }

    private static byte[] Random(int seed, int length)
    {
        var bytes = new byte[length];
        new System.Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Zip(string folder, string name, ZipBytes zip)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, zip.Build());
        return path;
    }

    [Fact]
    public void F138_WhatIsPackedAndUnpackedAgainIsTheSame()
    {
        var source = Box.Folder("source");
        Box.File(source, "會議紀錄.txt", "紀錄的內容");
        Box.File(source, "😀 emoji.txt", "smile");
        Box.File(source, "empty.txt", "");
        Box.Folder("source", "空資料夾");
        Box.File(Box.Folder("source", "一", "二", "三"), "deep.txt", "at the third level");
        File.WriteAllBytes(Path.Combine(source, "random.bin"), Random(138, 1 << 20));
        var written = new DateTime(2001, 2, 3, 4, 5, 7, DateTimeKind.Utc);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.SetLastWriteTimeUtc(file, written = written.AddMinutes(1));
        var (content, times) = (Tree(source), Times(source));
        var zips = Box.Folder("zips");

        Pack(Choose(source), zips, "a.zip");
        var made = Whole("a.zip", Unpack(Engine(), zips, "a.zip", Box.Folder("out")).Result);

        ExpectTree("content and folders", content, made);
        var off = Directory.GetFiles(source, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(source, file))
            .Where(name => !File.Exists(Path.Combine(made, name)) || (File.GetLastWriteTimeUtc(Path.Combine(made, name))
                - File.GetLastWriteTimeUtc(Path.Combine(source, name))).Duration() > TimeSpan.FromSeconds(2))
            .ToArray();
        Expect("times of the files within 2 seconds", "all", off.Length == 0 ? "all" : "not " + string.Join(", ", off),
            off.Length == 0);
        var left = Directory.GetFileSystemEntries(Box.Root, "~ff-*", SearchOption.AllDirectories);
        Expect("temporary items", "none", left.Length == 0 ? "none" : string.Join(", ", left), left.Length == 0);
        ExpectTree("content of the source", content, source);
        var after = Times(source);
        Expect("times of the source", times, after, after == times);
    }

    [Fact]
    public void F139_TheInternetMarkGoesToEveryFileWithoutItsAddress()
    {
        var from = Box.Folder("in");
        var zip = new ZipBytes();
        foreach (var (name, text) in new[] { ("網路.txt", "from the net"), ("sub/child.txt", "child"), ("empty.txt", "") })
        {
            var item = zip.Add(name, text);
            (item.DosDate, item.DosTime) = ((2001 - 1980) << 9 | 2 << 5 | 3, 4 << 11 | 5 << 5 | 6 / 2);
        }
        var marked = Zip(from, "marked.zip", zip);
        Zip(from, "plain.zip", zip);
        File.WriteAllText(marked + ":Zone.Identifier", HostMark);
        Expect("the mark of the archive", HostMark, Zone(marked), Zone(marked) == HostMark);

        foreach (var (name, expected) in new[] { ("marked.zip", Mark), ("plain.zip", "none") })
        {
            var (result, entries) = Unpack(Engine(), from, name, Box.Folder("out " + name));
            var made = Whole(name, result);
            Assert.Equal(3, entries.Count);
            foreach (var entry in entries)
            {
                var file = Path.Combine(made, Encoding.UTF8.GetString(entry.RawName.Span).Replace('/', '\\'));
                var time = File.GetLastWriteTimeUtc(file).Ticks;
                var mark = Zone(file);
                var shown = Path.GetRelativePath(made, file);
                Expect($"{name}: mark of {shown}", expected, mark, mark == expected);
                Expect($"{name}: time of {shown}", $"{entry.ModifiedUtc}", $"{time}",
                    entry.ModifiedUtc != 0 && time == entry.ModifiedUtc);
            }
        }
    }

    [Fact]
    public void F140_ZipFilesGoBothWaysBetweenThisProgramAndThoseOfWindows()
    {
        const int wait = 30_000;
        var source = Box.Folder("parent", "來源");
        var parent = Path.GetDirectoryName(source)!;
        Box.File(source, "會議紀錄.txt", "紀錄的內容");
        Box.File(Box.Folder("parent", "來源", "資料夾"), "報告 (一).txt", "報告");
        File.WriteAllBytes(Path.Combine(source, "data.bin"), Random(140, 65_536));
        const int files = 3;
        var bytes = Directory.GetFiles(source, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);
        var controlContent = Tree(source);
        // The same with names that every code page has, to tell what a program cannot do from what it cannot do with these.
        var ascii = Box.Folder("parent2", "source");
        Box.File(ascii, "notes.txt", "notes");
        Box.File(Box.Folder("parent2", "source", "sub"), "report (1).txt", "report");
        File.WriteAllBytes(Path.Combine(ascii, "data.bin"), Random(1400, 65_536));
        var asciiContent = Tree(ascii);
        var zips = Box.Folder("zips");
        var compress = Path.Combine(zips, "compress.zip");

        // Theirs, unpacked here. A single folder at the top becomes the new folder itself.
        Try("Compress-Archive", () =>
        {
            ZipShell.Compress(source, compress, 60_000);
            Back("compress.zip", controlContent);
        });
        var shell = ZipShell.ExplorerCreate(source, Path.Combine(zips, "shell.zip"), files, wait);
        if (shell.StartsWith("done", StringComparison.Ordinal))
            Try("ZIP made by the Explorer", () => Back("shell.zip", controlContent));
        else
        {
            Note("ZIP made by the Explorer", "not with these names: " + shell);
            shell = ZipShell.ExplorerCreate(ascii, Path.Combine(zips, "shell-ascii.zip"), files, wait);
            if (!shell.StartsWith("done", StringComparison.Ordinal))
                Note("ZIP made by the Explorer of English names", "not usable here: " + shell);
            else Try("ZIP made by the Explorer of English names", () => Back("shell-ascii.zip", asciiContent));
        }

        // Ours, unpacked by them. An empty folder is kept too.
        Box.Folder("parent", "來源", "空資料夾");
        var content = Tree(source);
        Pack(Choose(parent, "來源"), zips, "ours.zip");
        var ours = Path.Combine(zips, "ours.zip");

        var expanded = Box.Folder("expanded");
        Try("Expand-Archive", () =>
        {
            ZipShell.Expand(ours, expanded, 60_000);
            ExpectTree("ours unpacked by Expand-Archive", content, Path.Combine(expanded, "來源"));
        });
        Box.Folder("parent2", "source", "empty");
        asciiContent = Tree(ascii);
        Pack(Choose(Path.GetDirectoryName(ascii)!, "source"), zips, "ours-ascii.zip");
        var tarredAscii = Box.Folder("tar-ascii");
        Try("tar.exe of English names", () =>
        {
            Run.Within(Stop, 60_000, "tar.exe", ["-xf", Path.Combine(zips, "ours-ascii.zip"), "-C", tarredAscii]);
            ExpectTree("ours of English names unpacked by tar.exe", asciiContent, Path.Combine(tarredAscii, "source"));
        });
        var tarred = Box.Folder("tar");
        Try("tar.exe", () =>
        {
            const string what = "ours unpacked by tar.exe";
            var failure = Tar(ours, tarred);
            if (failure is null)
            {
                ExpectTree(what, content, Path.Combine(tarred, "來源"));
                return;
            }
            // It is ours to mend only if the same tar.exe reads what Windows itself made of these names.
            if (!File.Exists(compress))
            {
                Expect(what, "done", $"{failure}; no compress.zip to compare with", false);
                return;
            }
            var control = Tar(compress, Box.Folder("tar-control"));
            if (control is null) Expect(what, "done", $"{failure}; it unpacks compress.zip", false);
            else Note(what, "tar.exe on this computer reads the Chinese names of neither; " +
                $"ours: {failure}; of Compress-Archive: {control}");
        });
        var copied = Box.Folder("copied");
        shell = ZipShell.ExplorerExtract(ours, copied, files, bytes, wait);
        const string explorer = "ours unpacked by the Explorer";
        if (shell.StartsWith("done ", StringComparison.Ordinal)) ExpectTree(explorer, content, Path.Combine(copied, "來源"));
        else if (!shell.StartsWith("nothing: ", StringComparison.Ordinal)) Expect(explorer, "done", shell, false);
        else if (!File.Exists(compress)) Expect(explorer, "done", $"{shell}; no compress.zip to compare with", false);
        else
        {
            var other = Box.Folder("copied-control");
            var control = ZipShell.ExplorerExtract(compress, other, files, bytes, wait);
            if (control.StartsWith("done ", StringComparison.Ordinal))
                ExpectTree("compress.zip unpacked by the Explorer", controlContent, Path.Combine(other, "來源"));
            var observed = $"ours: {shell}; compress.zip: {control}";
            if (control == shell && !Directory.EnumerateFileSystemEntries(copied).Any()
                && !Directory.EnumerateFileSystemEntries(other).Any())
                Note(explorer, "neither usable here: " + observed);
            else Expect(explorer, "done", observed, false);
        }

        void Back(string name, string expected)
        {
            var made = Whole(name, Unpack(Engine(), zips, name, Box.Folder("back " + name)).Result);
            ExpectTree($"{name} unpacked here", expected, made);
        }
    }

    /// <summary>Null when tar.exe unpacked it, else the first line of what it said.</summary>
    private static string? Tar(string zip, string to)
    {
        try
        {
            Run.Within(Stop, 60_000, "tar.exe", ["-xf", zip, "-C", to]);
            return null;
        }
        catch (InvalidOperationException e) { return e.Message.ReplaceLineEndings("\n").Split('\n')[0]; }
    }

    // One program that fails does not hide what the others do.
    private void Try(string what, Action action)
    {
        try { action(); }
        catch (Exception e) { Expect(what, "done", e.Message, false); }
    }

    /// <summary>The names that must not be made, and two that may, one of them with a backslash as a second byte.</summary>
    [Fact]
    public void F141_NoNameLeadsOutOfTheNewFolder()
    {
        // Observe only. Even on failure, nothing outside the sandbox belongs to this test to remove.
        var atRoot = Path.Combine(Path.GetPathRoot(Box.Root)!, $"ff-{Guid.NewGuid():N}.txt");
        bool Absent()
        {
            // File.Exists would also say false for a directory or a failed query.
            try { _ = File.GetAttributes(atRoot); return false; }
            catch (FileNotFoundException) { return true; }
        }
        string[] refused = [@"..\x", atRoot, "a:b", "CON", "x.", "tail ", "A/x", "a/y",
            "inner/../up.txt", @"inner\..\back.txt", "inner//empty.txt", @"inner\/mixed.txt"];
        var zip = new ZipBytes();
        foreach (var name in refused) zip.Add(name, "refused");
        zip.Add("good.txt", "good");
        // 功.txt in Big5: its second byte is that of a backslash.
        var big5 = zip.Add([0xA5, 0x5C, .. ".txt"u8], "big5"u8.ToArray());
        big5.Flags = 0;
        var from = Box.Folder("in");
        Zip(from, "names.zip", zip);
        Box.File(Box.Folder("out"), "kept.txt", "kept");

        foreach (var coding in new[] { ZipNameCoding.Big5, ZipNameCoding.Automatic })
        {
            Assert.True(Absent(), "The drive-root test name must be unused.");
            var before = Tree(Box.Root);
            var result = Unpack(Engine(), from, "names.zip", Path.Combine(Box.Root, "out"), coding).Result;
            var absent = Absent();
            Expect($"{coding}: name at the top of the drive", "absent", absent ? "absent" : "present", absent);
            Expect($"{coding}: outcome", "Complete", Describe(result), result.Outcome == ExtractOutcome.Complete);
            Assert.NotNull(result.Location);
            var made = "out/" + Path.GetFileName(result.Location);
            var outside = string.Join("; ", Tree(Box.Root).Split("; ")
                .Where(item => !item.StartsWith(made + "/", StringComparison.Ordinal)));
            Expect($"{coding}: all outside the new folder", before, outside, outside == before);
            var left = string.Join(", ", result.LeftOut.Select(item => item.Name).Order(StringComparer.Ordinal));
            foreach (var name in refused)
                Expect($"{coding}: left out {name}", "listed", left, result.LeftOut.Any(item => item.Name == name));
            if (coding != ZipNameCoding.Big5) continue;
            var names = Names(result.Location!);
            Expect("Big5: what was made", "[good.txt][功.txt]", names, names == "[good.txt][功.txt]");
            Expect("Big5: count left out", $"{refused.Length}", $"{result.LeftOut.Count}", result.LeftOut.Count == refused.Length);
        }
    }

    [Fact]
    public void F142_AnEntryNamedAsTheShortNameOfAnotherIsNotWrittenOverIt()
    {
        const string longName = "a rather long file name.txt";
        // The first such name in a new folder, as the unpacked one is.
        var shortName = Path.GetFileName(Other.ShortPath(Box.File(Box.Folder("probe"), longName)));
        if (shortName.Length == 0) Assert.Fail("GetShortPathNameW failed for the long file name.");
        var independent = shortName.Equals(longName, StringComparison.OrdinalIgnoreCase);
        if (independent)
        {
            Note("8.3 name of a long name", "no alias for this file; alias collision not tested");
            shortName = "SAMPLE~1.TXT";
        }
        var zip = new ZipBytes();
        zip.Add(longName, "long");
        zip.Add(shortName, "short");
        var from = Box.Folder("in");
        Zip(from, "short.zip", zip);
        var result = Unpack(Engine(), from, "short.zip", Box.Folder("out")).Result;
        if (independent)
        {
            var made = Whole("independent 8.3 entry", result);
            Assert.Empty(result.Failures);
            var other = File.ReadAllText(Path.Combine(made, shortName));
            Expect("content of the independent short one", "short", other, other == "short");
        }
        else
        {
            var listed = result.Failures is [{ } failure] && failure.Path == shortName && failure.Reason == Reason.NameTaken;
            Expect($"entry {shortName} listed as failed", "Partial, NameTaken", Describe(result),
                result.Outcome == ExtractOutcome.Partial && listed);
        }
        Assert.NotNull(result.Location);
        var names = Names(result.Location!);
        var expected = independent ? $"[{shortName}][{longName}]" : $"[{longName}]";
        Expect("what was made", expected, names, names == expected);
        var text = File.ReadAllText(Path.Combine(result.Location!, longName));
        Expect("content of the long one", "long", text, text == "long");
    }

    private sealed class Progress(Action<OperationProgress> act) : IProgress<OperationProgress>
    {
        public Progress(Action act) : this(_ => act()) { }
        public void Report(OperationProgress value) => act(value);
    }

    // A progress notification may precede creation or arrive while the writer still holds the file.
    private static bool ClosedWithText(string path, string text)
    {
        try { return File.ReadAllText(path) == text; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException e) when ((e.HResult & 0xffff) == 32) { return false; }
    }

    private FileStream? HoldFirstFile(string to, string text)
    {
        if (Directory.GetDirectories(to, "~ff-*").SingleOrDefault() is not { } temp) return null;
        var path = Path.Combine(temp, "a.txt");
        if (!ClosedWithText(path, text)) return null;
        return Keep(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
    }

    [Theory]
    [InlineData("unmarked")]
    [InlineData("marked")]
    [InlineData("added-stream")]
    [InlineData("same-size")]
    public void F148_CancellingAnExtractionChecksTheClosedFileAndItsStreams(string scenario)
    {
        var zip = new ZipBytes();
        zip.Add("first.txt", "original");
        zip.Add("second.txt", "later");
        var from = Box.Folder("in");
        var to = Box.Folder("out");
        var source = Zip(from, "sample.zip", zip);
        if (scenario != "unmarked") File.WriteAllText(source + ":Zone.Identifier", HostMark);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        var ready = false;
        var result = Unpack(Engine(), from, "sample.zip", to, progress: new Progress(() =>
        {
            if (ready) return;
            if (Directory.GetDirectories(to, "~ff-*").SingleOrDefault() is not { } temp) return;
            var first = Path.Combine(temp, "first.txt");
            if (!ClosedWithText(first, "original")) return;
            if (scenario == "added-stream")
            {
                using var note = File.Open(first + ":notes", FileMode.CreateNew, FileAccess.Write, FileShare.None);
                note.Write("notes"u8);
            }
            if (scenario == "same-size")
            {
                var time = File.GetLastWriteTimeUtc(first);
                using (var change = File.Open(first, FileMode.Open, FileAccess.Write, FileShare.None))
                    change.Write("modified"u8);
                File.SetLastWriteTimeUtc(first, time);
            }
            ready = true;
            stop.Cancel();
        }), cancel: stop.Token).Result;
        Expect("stop after one complete file", "cancelled", $"{result.Outcome}",
            ready && result.Outcome == ExtractOutcome.Cancelled && result.Location is null);
        Assert.True(ready && result.Outcome == ExtractOutcome.Cancelled);
        if (scenario is "unmarked" or "marked")
        {
            Expect("unchanged output", "cleaned up", "checked", result.Left is null && Names(to) == "[]");
        }
        else
        {
            var left = Assert.Single(Directory.GetDirectories(to));
            Assert.Equal(0, WindowsFiles.FinalPath(Hold(left), Native.VolumeNameGuid, out var physical));
            Expect("reported folder", "exact volume path", "checked", physical == result.Left);
            Assert.True(physical == result.Left);
            Expect("changed output", "kept alone", "checked", Names(left) == "[first.txt]");
            var first = Path.Combine(left, "first.txt");
            using var onDisk = File.OpenHandle(first);
            using var reported = File.OpenHandle(Path.Combine(result.Left!, "first.txt"));
            Expect("reported file", "same identity", "checked", Stamp(onDisk).Id.IsSameAs(Stamp(reported).Id));
            ExpectText("main data", first, scenario == "same-size" ? "modified" : "original");
            Expect("mark", "intact", "checked", Zone(first) == Mark);
            if (scenario == "added-stream")
                Expect("new stream", "intact", "checked", File.ReadAllText(first + ":notes") == "notes");
        }
    }

    [Theory]
    [InlineData("root")]
    [InlineData("child")]
    [InlineData("empty-stream")]
    [InlineData("unchanged")]
    public void F149_CancellingAnExtractionChecksFolderStreams(string scenario)
    {
        var zip = new ZipBytes();
        zip.Add("inner/only.txt", "one");
        zip.Add("spare/");
        var from = Box.Folder("in");
        var to = Box.Folder("out");
        Zip(from, "sample.zip", zip);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        var ready = false;
        byte[] bytes = scenario == "empty-stream" ? [] : [8, 0, 1];
        var result = Unpack(Engine(), from, "sample.zip", to, progress: new Progress(() =>
        {
            if (ready) return;
            if (Directory.GetDirectories(to, "~ff-*").SingleOrDefault() is not { } root) return;
            var inner = Path.Combine(root, "inner");
            if (!ClosedWithText(Path.Combine(inner, "only.txt"), "one")) return;
            if (scenario != "unchanged")
            {
                var path = (scenario == "root" ? root : inner) + ":note";
                using var note = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                note.Write(bytes);
            }
            ready = true;
            stop.Cancel();
        }), cancel: stop.Token).Result;
        Expect("cancel after the inner file", "cancelled", $"{result.Outcome}",
            ready && result.Outcome == ExtractOutcome.Cancelled && result.Location is null);
        Assert.True(ready && result.Outcome == ExtractOutcome.Cancelled);
        if (scenario == "unchanged")
        {
            Expect("unchanged tree", "removed", "checked", result.Left is null && Names(to) == "[]");
            return;
        }
        var left = Assert.Single(Directory.GetDirectories(to));
        Assert.Equal(0, WindowsFiles.FinalPath(Hold(left), Native.VolumeNameGuid, out var physical));
        Expect("retained root", "exact volume path", "checked", result.Left == physical);
        Assert.Equal(physical, result.Left);
        var retained = scenario == "root" ? left : Assert.Single(Directory.GetDirectories(left));
        var reported = scenario == "root" ? result.Left! : Path.Combine(result.Left!, "inner");
        Expect("retained directory", "same identity, no children", "checked",
            Stamp(Hold(retained)).Id.IsSameAs(Stamp(Hold(reported)).Id) && Names(retained) == "[]");
        Expect("folder data", "unchanged", "checked", File.ReadAllBytes(reported + ":note").SequenceEqual(bytes));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F150_CancellingWhileWritingChecksTheOtherStreams(bool pack, bool add)
    {
        var from = Box.Folder("in");
        var to = Box.Folder("out");
        var data = Random(153, 260_000);
        var source = Path.Combine(from, "leaf.bin");
        if (pack) File.WriteAllBytes(source, data);
        else
        {
            var zip = new ZipBytes();
            zip.Add("leaf.bin"u8.ToArray(), data);
            source = Zip(from, "sample.zip", zip);
        }
        File.WriteAllText(source + ":Zone.Identifier", HostMark);
        var before = File.ReadAllBytes(source);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        string? file = null;
        var blocked = false;
        var ready = false;
        var progress = new Progress(value =>
        {
            // A completed file, a verification pass or a cancellation report cannot prove writer exclusion.
            if (file is not null || value.Phase != OperationPhase.Copying || value.Files != 0
                || value.Bytes <= 0 || value.Bytes >= data.Length) return;
            var temp = pack ? Directory.GetFiles(to, "~ff-*").SingleOrDefault()
                : Directory.GetDirectories(to, "~ff-*").SingleOrDefault();
            if (temp is null) return;
            var candidate = pack ? temp : Path.Combine(temp, "leaf.bin");
            const FileShare share = FileShare.ReadWrite | FileShare.Delete;
            try { using var writer = File.Open(candidate, FileMode.Open, FileAccess.Write, share); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException e) when ((e.HResult & 0xffff) == 32) { blocked = true; }
            file = candidate;
            if (!blocked) { stop.Cancel(); return; }
            if (add)
            {
                using var note = File.Open(file + ":note", FileMode.CreateNew, FileAccess.Write, share);
                note.Write("kept"u8);
            }
            ready = true;
            stop.Cancel();
        });
        var engine = Engine();
        string? left;
        if (pack)
        {
            var plan = engine.PreparePack(Choose(from, "leaf.bin"), to, "sample.zip", null, Stop);
            Assert.Equal(Reason.None, plan.Refused);
            var result = engine.RunPack(plan, progress, stop.Token);
            Assert.Equal(PackOutcome.Cancelled, result.Outcome);
            Assert.Null(result.Location);
            left = result.Left;
        }
        else
        {
            var result = Unpack(engine, from, "sample.zip", to, progress: progress, cancel: stop.Token).Result;
            Assert.Equal(ExtractOutcome.Cancelled, result.Outcome);
            Assert.Null(result.Location);
            left = result.Left;
        }
        Expect("cancel during the write", "primary writer excluded", "checked", ready && blocked);
        Assert.True(ready && blocked);
        Expect("source", "unchanged", "checked", File.ReadAllBytes(source).SequenceEqual(before) && Zone(source) == HostMark);
        if (!add)
        {
            Expect("unmodified output", "cleaned up", "checked", left is null && Names(to) == "[]");
            return;
        }
        Assert.NotNull(file);
        Assert.NotNull(left);
        var reported = pack ? left : Path.Combine(left, "leaf.bin");
        using var actual = File.OpenHandle(file);
        using var found = File.OpenHandle(reported);
        Expect("retained output", "same file", "checked", Stamp(actual).Id.IsSameAs(Stamp(found).Id));
        Expect("data streams", "note and zone intact", "checked",
            File.ReadAllText(reported + ":note") == "kept" && Zone(reported) == Mark);
    }

    [Theory]
    [InlineData("mark")]
    [InlineData("stream")]
    [InlineData("unchanged")]
    public void F151_VerifyStreamsAfterClosingTheExtractedFiles(string scenario)
    {
        var zip = new ZipBytes();
        zip.Add("first.txt", "one");
        zip.Add("inner/last.txt", "two");
        var from = Box.Folder("in");
        var to = Box.Folder("out");
        var source = Zip(from, "sample.zip", zip);
        File.WriteAllText(source + ":Zone.Identifier", HostMark);
        var before = File.ReadAllBytes(source);
        var ready = false;
        const string last = @"inner\last.txt";
        var result = Unpack(Engine(), from, "sample.zip", to, progress: new Progress(() =>
        {
            if (ready) return;
            if (Directory.GetDirectories(to, "~ff-*").SingleOrDefault() is not { } temp) return;
            var path = Path.Combine(temp, last);
            if (!ClosedWithText(path, "two") || Zone(path) != Mark) return;
            if (scenario == "mark")
            {
                using var mark = File.Open(path + ":Zone.Identifier", FileMode.Open, FileAccess.Write, FileShare.None);
                mark.Position = Mark.IndexOf('3');
                mark.WriteByte((byte)'4');
            }
            if (scenario == "stream")
            {
                using var note = File.Open(path + ":note", FileMode.CreateNew, FileAccess.Write, FileShare.None);
                note.Write("kept"u8);
            }
            ready = true;
        })).Result;
        Expect("last file and mark", "read back", "checked", ready);
        Assert.True(ready);
        Expect("original archive and zone", "unchanged", "checked",
            File.ReadAllBytes(source).SequenceEqual(before) && Zone(source) == HostMark);
        if (scenario == "unchanged")
        {
            var complete = Whole("verified output", result);
            Expect("both marks", "intact", "checked",
                Zone(Path.Combine(complete, last)) == Mark && Zone(Path.Combine(complete, "first.txt")) == Mark);
            return;
        }

        Expect("changed output", "not placed", Describe(result), result.Outcome == ExtractOutcome.Failed
            && result.Reason is Reason.TargetChanged or Reason.CannotKeepStreams && result.Location is null
            && result.Failures is [{ Path: last, IsFolder: false }]);
        var left = Assert.Single(Directory.GetDirectories(to));
        Assert.Equal(0, WindowsFiles.FinalPath(Hold(left), Native.VolumeNameGuid, out var physical));
        Expect("reported folder", "temporary folder", "checked",
            physical == result.Left && Path.GetFileName(left).StartsWith("~ff-", StringComparison.Ordinal));
        Assert.Equal(physical, result.Left);
        var reported = Path.Combine(physical, last);
        using var actual = File.OpenHandle(Path.Combine(left, last));
        using var found = File.OpenHandle(reported);
        Expect("retained file", "same identity", "checked", Stamp(actual).Id.IsSameAs(Stamp(found).Id));
        ExpectText("main data", reported, "two");
        Expect("retained zone", "unchanged since callback", "checked",
            Zone(reported) == (scenario == "mark" ? Mark.Replace('3', '4') : Mark));
        if (scenario == "stream") Expect("new stream", "intact", "checked", File.ReadAllText(reported + ":note") == "kept");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F152_TheSourceZoneIsCheckedDuringPackingAndExtraction(bool pack, bool marked)
    {
        var from = Box.Folder("in");
        var to = Box.Folder("out");
        var source = Path.Combine(from, "one.bin");
        if (pack) File.WriteAllBytes(source, Random(155, 260_000));
        else
        {
            var zip = new ZipBytes();
            zip.Add("one.bin", "one");
            source = Zip(from, "sample.zip", zip);
        }
        var before = File.ReadAllBytes(source);
        var stream = source + ":Zone.Identifier";
        if (marked) File.WriteAllText(stream, HostMark);
        var ready = false;
        var write = -1;
        var progress = new Progress(() =>
        {
            if (ready) return;
            if (marked) write = Other.TryOpen(stream, Native.FileWriteData);
            else
            {
                using var added = File.Open(stream, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                added.Write(Encoding.ASCII.GetBytes(HostMark));
            }
            ready = true;
        });
        var engine = Engine();
        string? output;
        if (pack)
        {
            var plan = engine.PreparePack(Choose(from, "one.bin"), to, "sample.zip", null, Stop);
            Assert.Equal(Reason.None, plan.Refused);
            var result = engine.RunPack(plan, progress, Stop);
            Expect("pack result", marked ? "complete" : "source changed", $"{result.Outcome}, {result.Reason}",
                marked ? result.Outcome == PackOutcome.Complete : result.Outcome == PackOutcome.Failed
                && result.Reason == Reason.SourceChanged && result.Location is null && result.Left is null);
            output = result.Location;
        }
        else
        {
            var result = Unpack(engine, from, "sample.zip", to, progress: progress).Result;
            Expect("unpack result", marked ? "complete" : "source changed", Describe(result),
                marked ? result.Outcome == ExtractOutcome.Complete : result.Outcome == ExtractOutcome.Failed
                && result.Reason == Reason.SourceChanged && result.Location is null && result.Left is null);
            output = result.Location is null ? null : Path.Combine(result.Location, "one.bin");
        }
        Expect("source mark", marked ? "write excluded" : "added", "checked", ready && (!marked || write == 32));
        Assert.True(ready);
        Expect("source bytes and full mark", "intact", "checked",
            before.SequenceEqual(File.ReadAllBytes(source)) && Zone(source) == HostMark);
        ExpectError("source mark released", 0, Other.TryOpen(stream, Native.FileWriteData));
        if (marked) Expect("output zone", "zone only", "checked", output is not null && Zone(output) == Mark);
        else Expect("temporary output", "cleaned up", "checked", output is null && Names(to) == "[]");
    }

    [Theory]
    [InlineData("source")]
    [InlineData("stream")]
    [InlineData("cancel")]
    public void F153_WaitingToRenameDoesNotLoseAChangeOrCancellation(string change)
    {
        var zip = new ZipBytes();
        zip.Add("a.txt", "one");
        zip.Add("dir/b.txt", "two");
        var from = Box.Folder("in");
        var to = Box.Folder("out");
        var source = Zip(from, "sample.zip", zip);
        var before = File.ReadAllBytes(source);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        FileStream? held = null;
        var waits = 0;
        var changed = false;
        var engine = new FileOperations(new WindowsFileSystem(), new MemoryJournal())
        {
            Pause = _ =>
            {
                if (++waits != 2 || held is null) return;
                held.Dispose();
                if (change == "cancel") stop.Cancel();
                else
                {
                    var folder = Directory.GetDirectories(to, "~ff-*").Single();
                    var name = change == "source" ? source + ":Zone.Identifier" : Path.Combine(folder, @"dir\b.txt:note");
                    using var data = File.Open(name, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    data.Write(Encoding.ASCII.GetBytes(change == "source" ? HostMark : "kept"));
                }
                changed = true;
            },
        };
        var result = Unpack(engine, from, "sample.zip", to, cancel: stop.Token, progress: new Progress(() =>
        {
            held ??= HoldFirstFile(to, "one");
        })).Result;
        held?.Dispose();
        Expect("change at the second wait", "observed", $"{changed}, {waits}", changed && waits == 2);
        Expect("stop before the next rename", change, Describe(result), result.Location is null && (change switch
        {
            "cancel" => result is { Outcome: ExtractOutcome.Cancelled, Reason: Reason.Cancelled, Failures.Count: 0 },
            "source" => result is { Outcome: ExtractOutcome.Failed, Reason: Reason.SourceChanged, Failures.Count: 0 },
            _ => result is { Outcome: ExtractOutcome.Failed, Reason: Reason.TargetChanged or Reason.CannotKeepStreams,
                Failures: [{ Path: @"dir\b.txt", Verification: true }] },
        }));
        var left = Assert.Single(Directory.GetDirectories(to));
        Assert.Equal(0, WindowsFiles.FinalPath(Hold(left), Native.VolumeNameGuid, out var physical));
        Expect("retained folder", "same temporary folder", "checked",
            result.Left == physical && Path.GetFileName(left).StartsWith("~ff-", StringComparison.Ordinal));
        Assert.Equal(physical, result.Left);
        ExpectText("first file", Path.Combine(physical, "a.txt"), "one");
        ExpectText("second file", Path.Combine(physical, @"dir\b.txt"), "two");
        if (change == "stream") Expect("new stream", "intact", "checked", File.ReadAllText(Path.Combine(physical, @"dir\b.txt:note")) == "kept");
        Expect("archive bytes and zone after the wait", "intact", "checked",
            before.SequenceEqual(File.ReadAllBytes(source)) && Zone(source) == (change == "source" ? HostMark : "none"));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("cancel")]
    public void F154_OnlyTheExactDirectoryContentsCanBePlaced(string change)
    {
        var zip = new ZipBytes();
        // The names and headers take several 4 KiB pages, even without the other folder.
        for (var i = 0; i < 100; i++) zip.Add($"sample-{i:D3}.txt", "item");
        zip.Add("dir/leaf.txt", "leaf");
        var from = Box.Folder("in");
        var to = Box.Folder("out");
        var source = Zip(from, "sample.zip", zip);
        File.WriteAllText(source + ":Zone.Identifier", HostMark);
        var before = File.ReadAllBytes(source);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        var ready = false;
        var result = Unpack(Engine(), from, "sample.zip", to, cancel: stop.Token, progress: new Progress(() =>
        {
            if (ready) return;
            if (Directory.GetDirectories(to, "~ff-*").SingleOrDefault() is not { } folder) return;
            var nested = Path.Combine(folder, "dir");
            var leaf = Path.Combine(nested, "leaf.txt");
            if (!ClosedWithText(leaf, "leaf")) return;
            if (change == "folder") Directory.CreateDirectory(Path.Combine(nested, "another"));
            if (change is "file" or "cancel")
            {
                using var other = File.Open(Path.Combine(folder, "zz-extra.txt"), FileMode.CreateNew, FileAccess.Write);
                other.Write("other"u8);
            }
            ready = true;
            if (change == "cancel") stop.Cancel();
        })).Result;
        Expect("all entries written", "yes", "checked", ready && result.Files == 101);
        Assert.True(ready);
        Expect("source", "unchanged", "checked", before.SequenceEqual(File.ReadAllBytes(source)) && Zone(source) == HostMark);
        if (change == "unchanged")
        {
            var done = Whole("all pages", result);
            Expect("file count", "100 at root", "checked", Directory.GetFiles(done).Length == 100);
            ExpectText("last file", Path.Combine(done, @"dir\leaf.txt"), "leaf");
            return;
        }
        var path = change == "folder" ? "dir" : "sample";
        Expect("no placement", change, Describe(result), result.Location is null && (change == "cancel"
            ? result is { Outcome: ExtractOutcome.Cancelled, Reason: Reason.Cancelled, Failures.Count: 0 }
            : result is { Outcome: ExtractOutcome.Failed, Reason: Reason.TargetChanged,
                Failures: [{ IsFolder: true, Verification: true } failure] } && failure.Path == path));
        var left = Assert.Single(Directory.GetDirectories(to));
        Assert.Equal(0, WindowsFiles.FinalPath(Hold(left), Native.VolumeNameGuid, out var physical));
        Expect("directory", "same temporary folder", "checked",
            physical == result.Left && Path.GetFileName(left).StartsWith("~ff-", StringComparison.Ordinal));
        Assert.Equal(physical, result.Left);
        var retained = Path.Combine(physical, @"dir\leaf.txt");
        ExpectText("retained file", retained, "leaf");
        Expect("retained mark", "zone only", "checked", Zone(retained) == Mark);
        if (change == "folder")
            Expect("extra folder", "retained", "checked", Directory.Exists(Path.Combine(physical, @"dir\another")));
        else
        {
            ExpectText("added file", Path.Combine(physical, "zz-extra.txt"), "other");
            Expect("original files", "retained", "checked", Directory.GetFiles(physical).Length == 101);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F143_AFileOpenInTheTemporaryFolderHoldsBackItsName(bool released)
    {
        var zip = new ZipBytes();
        zip.Add("a.txt", "first");
        zip.Add("sub/b.txt", "second");
        var from = Box.Folder("in");
        Zip(from, "a.zip", zip);
        var to = Box.Folder("out");
        FileStream? held = null;
        var waits = 0;
        var engine = new FileOperations(new WindowsFileSystem(), new MemoryJournal())
        {
            // Nothing is waited for: the other program lets go at the second try.
            Pause = _ =>
            {
                if (++waits == 2 && released) held?.Dispose();
            },
        };
        var result = Unpack(engine, from, "a.zip", to, progress: new Progress(() =>
        {
            held ??= HoldFirstFile(to, "first");
        })).Result;

        Expect("a file was held in the temporary folder", "yes", held is null ? "no" : "yes", held is not null);
        var expected = released ? ExtractOutcome.Complete : ExtractOutcome.NotRenamed;
        Expect("outcome", $"{expected}", Describe(result), result.Outcome == expected);
        Expect("tries that waited", released ? "2" : "5", $"{waits}", waits == (released ? 2 : 5));
        var folder = released ? result.Location : result.Left;
        Expect("the folder is told", "yes", folder ?? "no", folder is not null);
        Assert.NotNull(folder);
        var name = Path.GetFileName(folder);
        Expect("its name", released ? "a" : "~ff-*", name,
            released ? name == "a" : name.StartsWith("~ff-", StringComparison.Ordinal));
        held?.Dispose();
        ExpectText("first file", Path.Combine(folder, "a.txt"), "first");
        ExpectText("second file", Path.Combine(folder, "sub", "b.txt"), "second");
    }

    private void ExpectText(string what, string path, string expected)
    {
        var text = File.Exists(path) ? File.ReadAllText(path) : "no file";
        Expect(what, expected, text, text == expected);
    }

    [Fact]
    public void F144_AnArchiveThatIsViewedCannotBeChanged()
    {
        var zip = new ZipBytes();
        zip.Add("a.txt", "a");
        var from = Box.Folder("in");
        var path = Zip(from, "a.zip", zip);
        var renamed = Path.Combine(from, "b.zip");
        var opening = Engine().OpenArchive(Choose(from, "a.zip"), Stop);
        Assert.NotNull(opening.Archive);
        using (opening.Archive)
        {
            ExpectError("another program reads it", 0, Other.TryOpen(path, Native.FileReadData));
            ExpectError("another program opens it to write", 32, Other.TryOpen(path, Native.FileWriteData));
            ExpectError("another program deletes it", 32, Other.DeleteFile(path));
            ExpectError("another program renames it", 32, Other.Move(path, renamed));
        }
        ExpectError("write after it is closed", 0, Other.TryOpen(path, Native.FileWriteData));
        ExpectError("rename after it is closed", 0, Other.Move(path, renamed));
        ExpectError("delete after it is closed", 0, Other.DeleteFile(renamed));
    }

    [Fact]
    public void F145_AnArchiveOnAServerIsReadAndItsMarkGoesAlong()
    {
        var local = Box.Folder("server");
        var zip = new ZipBytes();
        zip.Add("a.txt", "from the server");
        zip.Add("sub/b.bin", "more");
        File.WriteAllText(Zip(local, "a.zip", zip) + ":Zone.Identifier", HostMark);
        var seen = Share(Box.Root).Of(local);
        var made = Whole("from the share", Unpack(Engine(), seen, "a.zip", Box.Folder("out")).Result);
        ExpectText("first file", Path.Combine(made, "a.txt"), "from the server");
        ExpectText("second file", Path.Combine(made, "sub", "b.bin"), "more");
        foreach (var name in (string[])["a.txt", @"sub\b.bin"])
        {
            var mark = Zone(Path.Combine(made, name));
            Expect($"mark of {name}", Mark, mark, mark == Mark);
        }
    }

    [Fact]
    public void F146_AFileOfMoreThanFourGigabytesIsPackedAndReadBack()
    {
        const long length = (4L << 30) + 5;
        // Of that many zeros, computed elsewhere.
        const uint crc = 0xB1C2A1A3;
        var free = new DriveInfo(Path.GetPathRoot(Box.Root)!).AvailableFreeSpace;
        Assert.True(free >= 6L << 30, $"The Zip64 check requires 6 GiB free, found {free} bytes.");
        var watch = Stopwatch.StartNew();
        var source = Box.Folder("big");
        using (var file = new FileStream(Path.Combine(source, "zeros.bin"), FileMode.CreateNew))
        {
            Other.Sparse(file.SafeFileHandle);
            file.SetLength(length);
        }
        var zips = Box.Folder("zips");
        Pack(Choose(source), zips, "big.zip");
        Note("sample setup, packing and built-in verification", $"{watch.Elapsed.TotalSeconds:F1} s");

        using var stream = new FileStream(Path.Combine(zips, "big.zip"), FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        var reader = ZipReader.Open(stream, TimeZoneInfo.Local, Stop);
        var entry = reader.Entries.Single();
        Expect("size and CRC in the archive", $"{length} {crc:X8}", $"{entry.Size} {entry.Crc:X8}",
            entry.Size == length && entry.Crc == crc);
        long total = 0;
        var other = false;
        var fault = reader.Extract(entry, bytes =>
        {
            total += bytes.Length;
            other |= bytes.ContainsAnyExcept((byte)0);
        }, Stop);
        Expect("read back", $"None, {length} zeros", $"{fault}, {total} {(other ? "bytes, not all zero" : "zeros")}",
            fault == ZipFault.None && total == length && !other);
        Note("total including separate readback of every byte", $"{watch.Elapsed.TotalSeconds:F1} s");
    }

    [Fact]
    public void F147_TheCodePagesOfNamesAreThere()
    {
        Note("OEM code page of this computer", $"{ZipNames.OemPage()}");
        Decodes(437, ZipNameCoding.Oem, [0x81, 0x9A, 0xE1], "üÜß");
        Decodes(932, ZipNameCoding.ShiftJis, [0x93, 0xFA, 0x96, 0x7B, 0x8C, 0xEA, 0x95, 0x5C], "日本語表");
        Decodes(936, ZipNameCoding.Gbk, [0xD6, 0xD0, 0xCE, 0xC4], "中文");
        Decodes(950, ZipNameCoding.Big5, [0xA4, 0xA4, 0xA4, 0xE5, 0xA5, 0x5C], "中文功");

        void Decodes(int page, ZipNameCoding coding, byte[] name, string expected)
        {
            var zip = new ZipBytes();
            zip.Add(name, []).Flags = 0;
            var entry = ZipBytes.Open(zip.Build()).Entries[0];
            var observed = ZipNames.For([entry], coding, page).Decode(entry) ?? "not decoded";
            Expect($"code page {page}", expected, observed, observed == expected);
        }
    }
}

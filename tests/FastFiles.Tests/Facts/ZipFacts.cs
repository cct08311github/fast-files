using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using FastFiles.Core;
using FastFiles.Core.Archives;
using FastFiles.Core.Operations;
using FastFiles.Tests.Archives;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Viewing, unpacking and making ZIP files on NTFS, and what other programs of Windows make of them.</summary>
[SupportedOSPlatform("windows")]
public sealed class ZipFacts : WindowsFacts
{
    private const string Mark = "[ZoneTransfer]\r\nZoneId=3\r\n";
    private const string ChangedMark = "[ZoneTransfer]\r\nZoneId=4\r\n";
    private const string HostMark = Mark + "HostUrl=https://example.invalid/a.zip\r\n";

    private static FileOperations Engine() => FileOperations.ForWindows(new MemoryJournal());

    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    private static Selection Choose(string folder, params string[] names)
    {
        var listing = FolderReader.Read(folder, new SortOrder(SortColumn.Name, false), null, default);
        var indexes = Enumerable.Range(0, listing.Count).Where(i => names.Length == 0 || names.Contains(listing[i].Name));
        var selection = Selection.From(listing, indexes, out var why);
        Assert.True(selection is not null, $"Nothing selected: {why}, listing problem={listing.Problem is not null}");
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
        return string.Join("; ", Directory.GetFileSystemEntries(from, "*", all).Select(path =>
        {
            var name = Path.GetRelativePath(from, path).Replace('\\', '/');
            if (Directory.Exists(path)) return name + "/";
            using var file = File.OpenRead(path);
            return $"{name}={file.Length}:{Convert.ToHexString(SHA256.HashData(file))}";
        }).Order(StringComparer.Ordinal));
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

    // Compare the whole stream, but never put an address from it in the results.
    private static string ZoneLabel(string? mark) => mark switch
    {
        null => "no output", "none" => "none", Mark => "zone 3", ChangedMark => "zone 4",
        HostMark => "zone 3 with source", _ => "unexpected stream",
    };

    private void ExpectZone(string what, string? path, string expected = Mark)
    {
        var actual = path is null ? null : Zone(path);
        Expect(what, ZoneLabel(expected), ZoneLabel(actual), actual == expected);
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
        Expect("temporary items", "0", $"{left.Length}", left.Length == 0);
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
        ExpectZone("the mark of the archive", marked, HostMark);
        var expectedUtc = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Local).ToUniversalTime().Ticks;

        foreach (var (name, expected) in new[] { ("marked.zip", Mark), ("plain.zip", "none") })
        {
            var (result, entries) = Unpack(Engine(), from, name, Box.Folder("out " + name));
            var made = Whole(name, result);
            Assert.Equal(3, entries.Count);
            foreach (var entry in entries)
            {
                var file = Path.Combine(made, Encoding.UTF8.GetString(entry.RawName.Span).Replace('/', '\\'));
                var time = File.GetLastWriteTimeUtc(file).Ticks;
                var shown = Path.GetRelativePath(made, file);
                ExpectZone($"{name}: mark of {shown}", file, expected);
                Expect($"{name}: time of {shown}", $"{expectedUtc}", $"reader={entry.ModifiedUtc}, file={time}",
                    entry.ModifiedUtc == expectedUtc && time == expectedUtc);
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
        var asciiBytes = Directory.GetFiles(ascii, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length);
        var asciiControl = Tree(ascii);
        var zips = Box.Folder("zips");
        var compress = Path.Combine(zips, "compress.zip");
        var compressAscii = Path.Combine(zips, "compress-ascii.zip");

        // Theirs, unpacked here. A single folder at the top becomes the new folder itself.
        Try("Compress-Archive", () =>
        {
            ZipShell.Compress(source, compress, 60_000);
            Back("compress.zip", controlContent);
        });
        Try("Compress-Archive English", () =>
        {
            ZipShell.Compress(ascii, compressAscii, 60_000);
            Back("compress-ascii.zip", asciiControl);
        });
        ExplorerPack("Chinese", source, "shell.zip", controlContent);
        ExplorerPack("English", ascii, "shell-ascii.zip", asciiControl);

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
        var asciiContent = Tree(ascii);
        Pack(Choose(Path.GetDirectoryName(ascii)!, "source"), zips, "ours-ascii.zip");
        var oursAscii = Path.Combine(zips, "ours-ascii.zip");
        Try("Expand-Archive English", () =>
        {
            var folder = Box.Folder("expanded-ascii");
            ZipShell.Expand(oursAscii, folder, 60_000);
            ExpectTree("ours unpacked by Expand-Archive English", asciiContent, Path.Combine(folder, "source"));
        });
        var tarredAscii = Box.Folder("tar-ascii");
        Try("tar.exe of English names", () =>
        {
            const string what = "ours of English names unpacked by tar.exe";
            var failure = Tar(oursAscii, tarredAscii);
            if (failure is null) ExpectTree(what, asciiContent, Path.Combine(tarredAscii, "source"));
            else Expect(what, "done", failure, false);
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
            // Only the same filename error on both archives can explain a limitation of this tar.exe.
            if (!File.Exists(compress))
            {
                Expect(what, "done", $"{failure}; no compress.zip to compare with", false);
                return;
            }
            var control = Tar(compress, Box.Folder("tar-control"));
            if (control is null) Expect(what, "done", $"{failure}; it unpacks compress.zip", false);
            else if (failure == TarUnreadableName && control == failure)
                Note("ZIP coverage gap: tar.exe extraction Chinese", "both archives fail with " + failure);
            else Expect(what, "done", $"ours: {failure}; of Compress-Archive: {control}", false);
        });
        ExplorerUnpack("Chinese", "來源", ours, content, bytes, compress, controlContent);
        ExplorerUnpack("English", "source", oursAscii, asciiContent, asciiBytes, compressAscii, asciiControl);

        void ExplorerPack(string names, string folder, string name, string expected)
        {
            var what = "Explorer packing " + names;
            Try(what, () =>
            {
                var reply = ZipShell.ExplorerCreate(folder, Path.Combine(zips, name), files, wait);
                if (reply.StartsWith("done ", StringComparison.Ordinal)) Back(name, expected);
                else if (reply == "nothing: no shell folder" || reply.StartsWith("nothing: after the wait ", StringComparison.Ordinal))
                    Note("ZIP coverage gap: " + what, ExplorerReply.Status(reply));
                else Expect(what, "done", ExplorerReply.Status(reply), false);
            });
        }

        void ExplorerUnpack(string names, string root, string archive, string expected, long size, string reference, string original)
        {
            var what = "Explorer extraction " + names;
            Try(what, () =>
            {
                var copied = Box.Folder("copied-" + names);
                var shell = ZipShell.ExplorerExtract(archive, copied, files, size, wait, folders: 3);
                if (shell.StartsWith("done ", StringComparison.Ordinal)) ExpectTree(what, expected, Path.Combine(copied, root));
                else if (!ExplorerReply.NeedsControl(shell)) Expect(what, "done", ExplorerReply.Status(shell), false);
                else if (!File.Exists(reference)) Expect(what, "done", $"{ExplorerReply.Status(shell)}; missing comparison archive", false);
                else
                {
                    var other = Box.Folder("control-" + names);
                    var control = ZipShell.ExplorerExtract(reference, other, files, size, wait, folders: 2);
                    if (control.StartsWith("done ", StringComparison.Ordinal))
                        ExpectTree(what + " control", original, Path.Combine(other, root));
                    // Compare the original responses, but never log external command output.
                    var observed = $"ours: {ExplorerReply.Status(shell)}; control: {ExplorerReply.Status(control)}";
                    if (control == shell && !Directory.EnumerateFileSystemEntries(copied).Any()
                        && !Directory.EnumerateFileSystemEntries(other).Any())
                        Note("ZIP coverage gap: " + what, "neither usable here: " + observed);
                    else Expect(what, "done", observed, false);
                }
            });
        }

        void Back(string name, string expected)
        {
            var made = Whole(name, Unpack(Engine(), zips, name, Box.Folder("back " + name)).Result);
            ExpectTree($"{name} unpacked here", expected, made);
        }
    }

    private const string TarUnreadableName = "tar.exe exit 1, unreadable filename";

    /// <summary>Null on success. Classify the diagnostic without logging paths from tar.exe.</summary>
    private static string? Tar(string zip, string to)
    {
        try
        {
            Run.Within(Stop, 60_000, "tar.exe", ["-xf", zip, "-C", to]);
            return null;
        }
        catch (InvalidOperationException e)
        {
            if (e is ProcessOutputTimeoutException) return ZipShell.Failure(e);
            const string diagnostic = "tar.exe failed (1): tar.exe: Archive entry has empty or unreadable filename";
            return e.Message.StartsWith(diagnostic, StringComparison.Ordinal) ? TarUnreadableName : "other tar.exe failure";
        }
    }

    // A failed invocation must still abort the test. Its output can contain local paths and account names.
    private static T External<T>(string what, Func<T> command)
    {
        try { return command(); }
        catch (Exception e) when (e is not OperationCanceledException and not Xunit.Sdk.XunitException)
        {
            throw new InvalidOperationException($"{what} failed: {ZipShell.Failure(e)}");
        }
    }

    // One program that fails does not hide what the others do.
    private void Try(string what, Action action)
    {
        try { action(); }
        catch (Xunit.Sdk.XunitException e)
        {
            Expect(what, "done", $"assertion failed ({e.GetType().Name})", false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Expect(what, "done", ZipShell.Failure(e), false);
        }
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
        string[] refused = [@"..\x", "../x", atRoot, "a:b", "CON", "x.", "tail ", "A/x", "a/y", "Case.txt", "case.txt",
            "inner/../up.txt", "inner/../../other.txt", @"inner\..\back.txt", "inner//empty.txt", @"inner\/mixed.txt"];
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
            foreach (var name in refused)
            {
                var listed = result.LeftOut.Any(item => item.Name == name);
                var label = name == atRoot ? "drive root item" : name;
                Expect($"{coding}: left out {label}", "listed", listed ? "listed" : "missing", listed);
            }
            if (coding == ZipNameCoding.Automatic)
            {
                ExpectText("automatic: good file", Path.Combine(result.Location, "good.txt"), "good");
                // Only the unflagged entry may also be omitted, depending on the local OEM page.
                var omitted = result.LeftOut.Any(item => item.Entry.RawName.Span.SequenceEqual(big5.Name));
                var expected = refused.Length + (omitted ? 1 : 0);
                Expect("automatic: count left out", $"{expected}", $"omitted={result.LeftOut.Count}, files={result.Files}, unflagged omitted={omitted}",
                    result.LeftOut.Count == expected && result.Files + result.LeftOut.Count == zip.Items.Count);
                continue;
            }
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
            Note("ZIP coverage gap: 8.3 alias extraction", "no short alias; testing an independent name only");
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
            Expect($"8.3 alias {shortName} listed as failed", "Partial, NameTaken", Describe(result),
                result.Outcome == ExtractOutcome.Partial && listed);
        }
        Assert.NotNull(result.Location);
        var names = Names(result.Location!);
        var expected = independent ? $"[{shortName}][{longName}]" : $"[{longName}]";
        Expect("what was made", expected, names, names == expected);
        var text = File.ReadAllText(Path.Combine(result.Location!, longName));
        Expect("content of the long one", "long", text, text == "long");
    }

    // Extraction requires local NTFS. Never change the host's short-name policy.
    [Fact]
    public void F169_UnpackingARealAliasCollisionProtectsTheLongNameAndChineseEntry()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
            || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            const string reason = "The temporary NTFS volume is configured only on a GitHub-hosted runner.";
            Note("not run", reason);
            Assert.Skip(reason);
        }
        const string longName = "a rather long file name.txt";
        const string chinese = "會議紀錄 (一).txt";
        var disk = Keep(new TestDisk(Box, "ntfs", 256, direct: true, vhdx: true));
        var drive = disk.Drive!;
        Assert.Matches(@"^[G-Z]:\\$", drive);
        var check = Directory.CreateDirectory(Path.Combine(disk.Root, "check")).FullName;
        var first = Box.File(check, longName);
        var initialAlias = Path.GetFileName(Other.ShortPath(first));
        Assert.NotEmpty(initialAlias);
        if (initialAlias.Equals(longName, StringComparison.OrdinalIgnoreCase))
        {
            // Only set the on-disk flag of the newly formatted VHDX. Fail if the host policy
            // does not allow per-volume flags. The global form of this command has no drive.
            var local = Hold(check);
            var byLetter = Hold(Path.Combine(drive, "check"));
            Assert.True(Stamp(local).Id.IsSameAs(Stamp(byLetter).Id));
            Assert.Equal(0, WindowsFiles.FileSystemName(byLetter, out var type));
            Assert.Equal("NTFS", type, ignoreCase: true);
            Assert.Equal("fftest", new DriveInfo(drive).VolumeLabel, ignoreCase: true);
            Run.Within(Stop, 30_000, "fsutil.exe", ["8dot3name", "set", drive[..2], "0"]);
        }
        var probe = Directory.CreateDirectory(Path.Combine(disk.Root, "probe")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(disk.Root, "target")).FullName;
        var longPath = Box.File(probe, longName, "kept");
        var alias = Path.GetFileName(Other.ShortPath(longPath));
        Assert.False(string.IsNullOrEmpty(alias) || alias.Equals(longName, StringComparison.OrdinalIgnoreCase));
        var shortPath = Path.Combine(probe, alias);
        ExpectText("a real alias resolves to the probe", shortPath, "kept");
        Assert.Single(Directory.GetFiles(probe));

        // F135 cannot exercise an actual alias on a host volume without short names.
        IFileSystem files = new WindowsFileSystem();
        var held = files.HoldFolder(probe, out var folder);
        Assert.True(held.Ok, $"Could not hold the probe folder: {held}");
        using (folder)
        {
            var fileError = files.CreateFile(folder!, alias, out var newFile);
            newFile?.Dispose();
            Expect("create file through alias", "NameTaken", $"{fileError.Kind}", fileError.Kind == FsKind.NameTaken);
            var folderError = files.CreateFolder(folder!, alias, out var newFolder);
            newFolder?.Dispose();
            Expect("create folder through alias", "NameTaken", $"{folderError.Kind}", folderError.Kind == FsKind.NameTaken);
        }
        Assert.Equal(longPath, Assert.Single(Directory.GetFileSystemEntries(probe)));
        ExpectText("alias after both refusals", shortPath, "kept");

        var zip = new ZipBytes();
        zip.Add(longName, "first");
        zip.Add(alias, "must not replace the first file");
        zip.Add(chinese, "資料保全");
        var from = Box.Folder("in");
        var archive = Zip(from, "collision.zip", zip);
        var original = File.ReadAllBytes(archive);
        var result = Unpack(Engine(), from, "collision.zip", destination).Result;
        var failed = result.Failures is [{ } failure] && failure.Path == alias && failure.Reason == Reason.NameTaken;
        Expect("alias collision reported", "Partial, NameTaken", Describe(result),
            result.Outcome == ExtractOutcome.Partial && failed && result.LeftOut.Count == 0);
        Assert.NotNull(result.Location);
        var made = result.Location!;
        Assert.Equal(2, Directory.GetFiles(made).Length);
        ExpectText("original content", Path.Combine(made, longName), "first");
        ExpectText("the same content by alias", Path.Combine(made, alias), "first");
        ExpectText("Chinese file name and content", Path.Combine(made, chinese), "資料保全");
        Assert.Equal(original, File.ReadAllBytes(archive));
        ExpectText("unchanged probe", longPath, "kept");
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

    private string ExpectRetained(string folder, string? reported, bool pack = false)
    {
        var actual = Assert.Single(Directory.GetFileSystemEntries(folder));
        Assert.StartsWith("~ff-", Path.GetFileName(actual));
        Assert.NotNull(reported);
        if (pack)
        {
            using var archive = File.OpenHandle(actual);
            Assert.Equal(0, WindowsFiles.FinalPath(archive, Native.VolumeNameGuid, out var physical));
            Expect("retained ZIP", "exact temporary path", $"same path={reported == physical}", reported == physical);
            Assert.Equal(physical, reported);
        }
        else
        {
            Assert.Equal(0, WindowsFiles.FinalPath(Hold(actual), Native.VolumeNameGuid, out var physical));
            ExpectFolder("retained root", reported, physical, actual);
        }
        return actual;
    }

    private void ExpectSource(string what, string path, byte[] before, string expectedZone = HostMark)
    {
        var same = File.ReadAllBytes(path).SequenceEqual(before);
        var zone = Zone(path);
        Expect(what, $"same bytes, {ZoneLabel(expectedZone)}", $"same bytes={same}, {ZoneLabel(zone)}", same && zone == expectedZone);
    }

    private void ExpectFolder(string what, string? reported, string physical, string? temporary = null)
    {
        var same = reported == physical;
        var observed = $"reported={reported is not null}, same path={same}";
        var matches = temporary is null || Path.GetFileName(temporary).StartsWith("~ff-", StringComparison.Ordinal);
        if (temporary is not null) observed += $", temporary name={matches}";
        Expect(what, temporary is null ? "exact volume path" : "same temporary folder", observed, same && matches);
        Assert.True(same);
    }

    private void ExpectIdentity(string what, bool same) =>
        Expect(what, "same identity", same ? "same" : "different", same);

    private void ExpectNote(string path, string expected)
    {
        var actual = File.ReadAllText(path);
        Expect("new stream", expected, $"length={actual.Length}, matches={actual == expected}", actual == expected);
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
        Expect("stop after one complete file", "cancelled", $"ready={ready}, {result.Outcome}, placed={result.Location is not null}",
            ready && result.Outcome == ExtractOutcome.Cancelled && result.Location is null);
        Assert.True(ready && result.Outcome == ExtractOutcome.Cancelled);
        var left = ExpectRetained(to, result.Left);
        var names = Names(left);
        Expect("retained output", "[first.txt]", names, names == "[first.txt]");
        var first = Path.Combine(left, "first.txt");
        using var onDisk = File.OpenHandle(first);
        using var reported = File.OpenHandle(Path.Combine(result.Left!, "first.txt"));
        ExpectIdentity("reported file", Stamp(onDisk).Id.IsSameAs(Stamp(reported).Id));
        ExpectText("main data", first, scenario == "same-size" ? "modified" : "original");
        ExpectZone("mark", first, scenario == "unmarked" ? "none" : Mark);
        if (scenario == "added-stream") ExpectNote(first + ":notes", "notes");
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
        Expect("cancel after the inner file", "cancelled", $"ready={ready}, {result.Outcome}, placed={result.Location is not null}",
            ready && result.Outcome == ExtractOutcome.Cancelled && result.Location is null);
        Assert.True(ready && result.Outcome == ExtractOutcome.Cancelled);
        var left = ExpectRetained(to, result.Left);
        var inner = Assert.Single(Directory.GetFileSystemEntries(left));
        Assert.Equal("inner", Path.GetFileName(inner));
        Assert.Equal("[only.txt]", Names(inner));
        ExpectText("retained child", Path.Combine(result.Left!, "inner", "only.txt"), "one");
        var retained = scenario == "root" ? left : inner;
        var reported = scenario == "root" ? result.Left! : Path.Combine(result.Left!, "inner");
        ExpectIdentity("retained directory", Stamp(Hold(retained)).Id.IsSameAs(Stamp(Hold(reported)).Id));
        if (scenario == "unchanged") return;
        var readBack = File.ReadAllBytes(reported + ":note");
        var matches = readBack.SequenceEqual(bytes);
        Expect("folder data", $"{bytes.Length} bytes intact", $"{readBack.Length} bytes, matches={matches}", matches);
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
        Expect("cancel during the write", "primary writer excluded", $"ready={ready}, blocked={blocked}", ready && blocked);
        Assert.True(ready && blocked);
        ExpectSource("source", source, before);
        Assert.NotNull(file);
        Assert.NotNull(left);
        var retained = ExpectRetained(to, left, pack);
        Assert.Equal(file, pack ? retained : Assert.Single(Directory.GetFileSystemEntries(retained)));
        var reported = pack ? left : Path.Combine(left, "leaf.bin");
        using var actual = File.OpenHandle(file);
        using var found = File.OpenHandle(reported);
        ExpectIdentity("retained output", Stamp(actual).Id.IsSameAs(Stamp(found).Id));
        if (!pack)
        {
            var partial = File.ReadAllBytes(reported);
            Assert.InRange(partial.Length, 1, data.Length - 1);
            Assert.Equal(data[..partial.Length], partial);
        }
        if (add) ExpectNote(reported + ":note", "kept");
        ExpectZone("retained zone", reported);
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
        Expect("last file and mark", "read back", $"ready={ready}", ready);
        Assert.True(ready);
        ExpectSource("original archive and zone", source, before);
        if (scenario == "unchanged")
        {
            var complete = Whole("verified output", result);
            var firstZone = Zone(Path.Combine(complete, "first.txt"));
            var lastZone = Zone(Path.Combine(complete, last));
            Expect("both marks", "intact", $"first={ZoneLabel(firstZone)}, last={ZoneLabel(lastZone)}",
                firstZone == Mark && lastZone == Mark);
            return;
        }

        Expect("changed output", "not placed", Describe(result), result.Outcome == ExtractOutcome.Failed
            && result.Reason is Reason.TargetChanged or Reason.CannotKeepStreams && result.Location is null
            && result.Failures is [{ Path: last, IsFolder: false }]);
        var left = Assert.Single(Directory.GetDirectories(to));
        Assert.Equal(0, WindowsFiles.FinalPath(Hold(left), Native.VolumeNameGuid, out var physical));
        ExpectFolder("reported folder", result.Left, physical, left);
        var first = Path.Combine(physical, "first.txt");
        ExpectText("retained sibling", first, "one");
        ExpectZone("sibling mark", first);
        var reported = Path.Combine(physical, last);
        using var actual = File.OpenHandle(Path.Combine(left, last));
        using var found = File.OpenHandle(reported);
        ExpectIdentity("retained file", Stamp(actual).Id.IsSameAs(Stamp(found).Id));
        ExpectText("main data", reported, "two");
        ExpectZone("retained zone", reported, scenario == "mark" ? ChangedMark : Mark);
        if (scenario == "stream") ExpectNote(reported + ":note", "kept");
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("refused", false)]
    [InlineData("refused", true)]
    [InlineData("set", false)]
    [InlineData("set", true)]
    public void F160_CheckExtractedBytesAfterClose(string time, bool change)
    {
        var zip = new ZipBytes();
        const string name = "field.txt";
        var entry = zip.Add(name, "one");
        if (time != "missing") entry.DosDate = 0x5821;
        var from = Box.Folder("in");
        var to = Box.Folder("out");
        var source = Zip(from, "sample.zip", zip);
        File.WriteAllText(source + ":Zone.Identifier", HostMark);
        var before = File.ReadAllBytes(source);
        var journal = new MemoryJournal();
        var calls = new Faulty(new WindowsFileSystem(), journal)
        {
            Busy = call => time == "refused" && call == "SetBasic",
        };
        var observed = false;
        calls.Meanwhile = _ =>
        {
            if (calls.Names[^1] != "Open Look" || !calls.Names.Contains("Flush")) return;
            calls.Meanwhile = null;
            var path = Path.Combine(Directory.GetDirectories(to, "~ff-*").Single(), name);
            if (!ClosedWithText(path, "one")) return;
            if (change)
            {
                using var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
                writer.Write("two"u8);
            }
            observed = true;
        };
        var reports = new List<OperationProgress>();
        var result = Unpack(new FileOperations(calls, calls), from, "sample.zip", to, progress: new Progress(reports.Add)).Result;
        var attempts = calls.Names.Count(n => n == "SetBasic");
        Expect("before the first stamp after close", "file read, time attempted if available",
            $"read={observed}, attempts={attempts}", observed && attempts == (time == "missing" ? 0 : 1));
        Assert.True(observed);
        ExpectSource("archive and mark", source, before);
        var folder = Assert.Single(Directory.GetDirectories(to));
        Assert.Equal(0, WindowsFiles.FinalPath(Hold(folder), Native.VolumeNameGuid, out var physical));
        if (change)
        {
            Expect("changed bytes", "failed verification", Describe(result), result is
                { Outcome: ExtractOutcome.Failed, Reason: Reason.TargetChanged, Location: null,
                    Failures: [{ Path: name, Verification: true, IsFolder: false }] });
            Assert.DoesNotContain("Rename", calls.Names);
            ExpectFolder("retained output", result.Left, physical, folder);
        }
        else
        {
            ExpectFolder("unchanged output", Whole("unchanged file", result), physical);
            var phases = reports.Select(p => (p.Phase, p.Bytes, p.Files)).ToArray();
            Expect("separate writing and read back", "3 bytes written and checked", string.Join(", ", phases),
                phases is [(OperationPhase.Copying, 3, 1), (OperationPhase.Comparing, 0, 0), (OperationPhase.Comparing, 3, 1)]
                && result.Bytes == 3 && result.Files == 1);
        }
        ExpectText("main data", Path.Combine(physical, name), change ? "two" : "one");
        ExpectZone("output mark", Path.Combine(physical, name));
        Assert.Equal([JournalStep.Intended, change ? JournalStep.Failed : JournalStep.Finished],
            journal.Records.Select(r => r.Step));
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
                && result.Reason == Reason.SourceChanged && result.Location is null && result.Left is not null);
            output = result.Location ?? result.Left;
        }
        else
        {
            var result = Unpack(engine, from, "sample.zip", to, progress: progress).Result;
            Expect("unpack result", marked ? "complete" : "source changed", Describe(result),
                marked ? result.Outcome == ExtractOutcome.Complete : result.Outcome == ExtractOutcome.Failed
                && result.Reason == Reason.SourceChanged && result.Location is null && result.Left is not null);
            output = result.Location ?? result.Left;
        }
        Expect("source mark", marked ? "write excluded" : "added", marked ? $"ready={ready}, write error={write}" : $"added={ready}",
            ready && (!marked || write == 32));
        Assert.True(ready);
        ExpectSource("source bytes and full mark", source, before);
        ExpectError("source mark released", 0, Other.TryOpen(stream, Native.FileWriteData));
        Assert.NotNull(output);
        if (!marked) ExpectRetained(to, output, pack);
        var file = pack ? output : Path.Combine(output, "one.bin");
        ExpectZone("output zone", file, marked ? Mark : "none");
        if (!pack) ExpectText("output data", file, "one");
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
        ExpectFolder("retained folder", result.Left, physical, left);
        ExpectText("first file", Path.Combine(physical, "a.txt"), "one");
        ExpectText("second file", Path.Combine(physical, @"dir\b.txt"), "two");
        if (change == "stream") ExpectNote(Path.Combine(physical, @"dir\b.txt:note"), "kept");
        ExpectSource("archive bytes and zone after the wait", source, before, change == "source" ? HostMark : "none");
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
        Expect("all entries written", "101 files", $"ready={ready}, files={result.Files}", ready && result.Files == 101);
        Assert.True(ready);
        ExpectSource("source", source, before);
        if (change == "unchanged")
        {
            var done = Whole("all pages", result);
            var count = Directory.GetFiles(done).Length;
            Expect("file count", "100 at root", $"{count} at root", count == 100);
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
        ExpectFolder("directory", result.Left, physical, left);
        var retained = Path.Combine(physical, @"dir\leaf.txt");
        ExpectText("retained file", retained, "leaf");
        ExpectZone("retained mark", retained);
        if (change == "folder")
        {
            var exists = Directory.Exists(Path.Combine(physical, @"dir\another"));
            Expect("extra folder", "retained", exists ? "present" : "missing", exists);
        }
        else
        {
            ExpectText("added file", Path.Combine(physical, "zz-extra.txt"), "other");
            var count = Directory.GetFiles(physical).Length;
            Expect("original files", "101 at root", $"{count} at root", count == 101);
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
        var compared = new List<long>();
        var result = Unpack(engine, from, "a.zip", to, progress: new Progress(p =>
        {
            if (p.Phase == OperationPhase.Comparing) compared.Add(p.Bytes);
            if (p.Phase == OperationPhase.Copying) held ??= HoldFirstFile(to, "first");
        })).Result;

        Expect("a file was held in the temporary folder", "yes", held is null ? "no" : "yes", held is not null);
        var expected = released ? ExtractOutcome.Complete : ExtractOutcome.NotRenamed;
        var reason = released ? Reason.None : Reason.SystemError;
        var code = released ? 0 : unchecked((int)NtStatus.AccessDenied);
        Expect("rename, with no failed child verification", $"{expected}, {reason}, 0x{code:X8}", Describe(result),
            result.Outcome == expected && result.Reason == reason && result.WindowsError == code && result.Failures.Count == 0);
        Expect("tries that waited", released ? "2" : "5", $"{waits}", waits == (released ? 2 : 5));
        var passes = Enumerable.Repeat(new long[] { 0, 5, 11 }, waits + 1).SelectMany(pass => pass);
        Expect("read back after every wait", string.Join(", ", passes), string.Join(", ", compared),
            compared.SequenceEqual(passes) && result.Bytes == 11 && result.Files == 2);
        var folder = released ? result.Location : result.Left;
        Expect("the folder is told", "yes", folder is null ? "no" : "yes", folder is not null);
        Assert.NotNull(folder);
        var name = Path.GetFileName(folder);
        var wanted = released ? "a" : "~ff-*";
        var observed = name.StartsWith("~ff-", StringComparison.Ordinal) ? "~ff-*" : name == "a" ? "a" : "other";
        Expect("its name", wanted, observed, observed == wanted);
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
        var seen = External("share creation", () => Share(Box.Root)).Of(local);
        var made = Whole("from the share", Unpack(Engine(), seen, "a.zip", Box.Folder("out")).Result);
        ExpectText("first file", Path.Combine(made, "a.txt"), "from the server");
        ExpectText("second file", Path.Combine(made, "sub", "b.bin"), "more");
        foreach (var name in (string[])["a.txt", @"sub\b.bin"])
            ExpectZone($"mark of {name}", Path.Combine(made, name));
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

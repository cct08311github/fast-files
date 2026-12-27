using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Design 8 and decision 4: a second volume and FAT from small virtual disks, and a lost connection.</summary>
[SupportedOSPlatform("windows")]
public sealed class VolumeFacts : WindowsFacts
{
    [Fact]
    public void F29_ARenameToAnotherVolumeSaysSo()
    {
        var disk = Keep(new TestDisk(Box, "ntfs", 64));
        var from = Box.Folder("work");
        var file = Box.File(from, "file.txt");
        var source = Hold(from);
        var target = Hold(disk.Root);
        Expect("second volume has another serial number", "yes",
            $"{Stamp(source).Id.Volume:X} and {Stamp(target).Id.Volume:X}", Stamp(source).Id.Volume != Stamp(target).Id.Volume);
        using var item = Child(source, "file.txt", ForChange);
        ExpectStatus("with RootDirectory", NtStatus.NotSameDevice, WindowsFiles.Rename(item, target, "file.txt", RenameMode.KeepExisting));
        ExpectStatus("by full name", NtStatus.NotSameDevice, WindowsFiles.RenameByFullName(item, target,
            "file.txt", RenameMode.KeepExisting));
        Expect("source", "still there", File.Exists(file) ? "still there" : "gone", File.Exists(file));
    }

    [Fact]
    public void F30_AFullDiskFailsTheCopyAndLeavesOtherFiles()
    {
        var disk = Keep(new TestDisk(Box, "ntfs", 64));
        var there = Box.File(disk.Root, "there.txt", "there before");
        var source = Path.Combine(Box.Folder("work"), "large.bin");
        using (var file = File.Create(source)) file.SetLength(128 << 20);
        var target = Path.Combine(disk.Root, "temp.tmp");
        var result = Other.Copy(source, target);
        Expect("CopyFile2 onto the full disk", "0x80070070", Status((uint)result), (uint)result == 0x8007_0070);
        Note("partial file left behind", File.Exists(target) ? $"yes, {new FileInfo(target).Length} bytes" : "no");
        var text = File.ReadAllText(there);
        Expect("the other file", "there before", text, text == "there before");
    }

    [Theory]
    [InlineData("ntfs", true)]
    [InlineData("fat32", false)]
    [InlineData("exfat", false)]
    public void F31_AVolumeWithoutStreamsIsRecognisedBeforeCopying(string fileSystem, bool keeps)
    {
        var disk = Keep(new TestDisk(Box, fileSystem, 256));
        var share = Share(disk.Root);
        foreach (var (way, path) in new[] { ("disk", disk.Root), ("share", share.Unc) })
        {
            var held = Hold(path);
            var error = WindowsFiles.KeepsStreams(held, out var says);
            Expect($"FILE_NAMED_STREAMS by the {way}", $"{keeps}", error == 0 ? $"{says}" : $"error {error}", error == 0 && says == keeps);
        }

        var source = Box.File(Box.Folder("work"), "file.txt");
        File.WriteAllText(source + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        var copy = Path.Combine(disk.Root, "file.txt");
        var result = Other.Copy(source, copy);
        var kept = result == 0 && File.Exists(copy + ":Zone.Identifier");
        // Why it must be known beforehand: the copy succeeds and the mark is silently gone.
        Expect("CopyFile2 of a marked file", keeps ? "succeeds, mark kept" : "succeeds, mark silently lost",
            $"{Status((uint)result)}, mark there: {kept}", result == 0 && kept == keeps);

        foreach (var (way, path) in new[] { ("disk", disk.Root), ("share", share.Unc) })
        {
            using var item = Child(Hold(path), "file.txt", Native.FileReadAttributes);
            var id = Stamp(item).Id;
            Expect($"file id by the {way}", keeps ? "known" : "not known", $"known {id.IsKnown}, {id.File:X}", id.IsKnown == keeps);
        }

        // Noted for a decision that is still open, about telling files apart where there is no id. Nothing relies on it.
        var root = Hold(disk.Root);
        using (var item = Child(root, "file.txt", ForChange))
        {
            var before = Stamp(item).Id;
            var index = Other.FileIndex(item);
            var renamed = WindowsFiles.Rename(item, null, "a much longer name than before.txt", RenameMode.KeepExisting);
            Note("file id before and after a rename", $"known {before.IsKnown}, {before.File:X} to {Stamp(item).Id.File:X} ({Status(renamed)})");
            Note("index of GetFileInformationByHandle before and after a rename", $"{index} to {Other.FileIndex(item)}");
        }
        NoteSpellings(disk.Root, "a much longer name than before.txt");
    }

    /// <summary>Whether two handles to one file, opened by different spellings, have the same final path.</summary>
    private void NoteSpellings(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        var subst = Keep(new Subst(folder));
        var shortPath = Other.ShortPath(path);
        foreach (var (spelling, other) in new[]
        {
            ("case", Path.Combine(folder, name.ToUpperInvariant())), ("8.3 name", shortPath),
            ("subst drive", subst.Drive + @"\" + name),
        })
        {
            if (other.Length == 0 || other == path)
            {
                Note($"final paths by {spelling}", "this volume gives no other spelling");
                continue;
            }
            var first = Other.Open(path, Native.FileReadAttributes, Other.All, out var one);
            var second = Other.Open(other, Native.FileReadAttributes, Other.All, out var two);
            using (one)
            using (two)
            {
                if (first != 0 || second != 0)
                {
                    Note($"final paths by {spelling}", $"error {first} and {second}");
                    continue;
                }
                var (a, b) = (FinalPath(one), FinalPath(two));
                Note($"final paths by {spelling}", $"equal ignoring case: {a.Equals(b, StringComparison.OrdinalIgnoreCase)}: {a} and {b}");
            }
        }
    }

    [Fact]
    public void F32_AClosedSessionDuringACopyNeverLooksLikeSuccessWithPartOfAFile()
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
        var seen = share.Of(local);
        var source = Path.Combine(Box.Folder("from"), "large.bin");
        var content = new byte[64 << 20];
        new Random(1).NextBytes(content);
        File.WriteAllBytes(source, content);
        var target = Hold(seen);
        var to = WindowsFiles.Join(FinalPath(target), "temp.tmp");
        var closed = "not reached";
        var result = Other.Copy(source, to, () => closed = Run.PowerShell(
            // Only sessions of this computer with itself that have a file of this test's share open.
            "$root = $env:FF_PATH + '\\'; $ids = @(Get-SmbOpenFile | Where-Object { " +
            "$_.ClientComputerName -match '^(\\[::1\\]|::1|127\\.0\\.0\\.1)$' -and " +
            "$_.Path.StartsWith($root, [System.StringComparison]::OrdinalIgnoreCase) } | " +
            "Select-Object -ExpandProperty SessionId -Unique); " +
            "foreach ($id in $ids) { Close-SmbSession -SessionId $id -Force }; \"closed $($ids.Count)\"",
            ("FF_PATH", share.Local)).Trim());
        Expect("Close-SmbSession on the runner", "closed 1 or more", closed,
            closed.StartsWith("closed ", StringComparison.Ordinal) && closed != "closed 0");
        // A copy that ran to its end means that nothing was interrupted, and then this test has shown nothing.
        Expect("the copy was interrupted", "it fails", $"result {Status((uint)result)}", result != 0);
        var copy = Path.Combine(local, "temp.tmp");
        var whole = File.Exists(copy) && File.ReadAllBytes(copy).AsSpan().SequenceEqual(content);
        Expect("result of the copy", "a failure, or success with the whole file", $"{Status((uint)result)}, whole: {whole}", result != 0 || whole);
        var leftover = result != 0 && File.Exists(copy) ? new FileInfo(copy).Length : -1;
        Note("partial file on the server", leftover < 0 ? "none" : $"{leftover} bytes, whole: {whole}");
        // Why the program never takes size as proof: what a broken copy leaves already has the size of the source.
        if (leftover >= 0)
            Expect("size of what the broken copy left", $"{content.Length}", $"{leftover}", leftover == content.Length);
        var error = WindowsFiles.ReadStamp(target, out _);
        var status = WindowsFiles.Open(target, "temp.tmp", Native.FileReadAttributes, Other.All, out var again);
        again.Dispose();
        Note("the held folder after the session was closed", $"stamp error {error}, open below it {Status(status)}");
    }
}

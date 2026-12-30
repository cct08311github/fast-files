using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

/// <summary>Design 2.3 and 2.4: CopyFile2 on paths made from held handles, and what it carries over.</summary>
[SupportedOSPlatform("windows")]
public sealed class CopyFacts : WindowsFacts
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void F24_FinalPathsOfHeldFolders(bool share, bool throughJunction)
    {
        var real = Box.Folder("work");
        var way = real;
        if (throughJunction) Other.Junction(way = Path.Combine(Box.Root, "junction"), real);
        var held = Hold(share ? Share(Box.Root).Of(way) : way);
        var path = FinalPath(held);
        var start = share ? @"\\?\UNC\localhost\" : @"\\?\Volume{";
        Expect("final path", start + "...", path, path.StartsWith(start, StringComparison.OrdinalIgnoreCase));
        if (share)
        {
            var error = WindowsFiles.FinalPath(held, Native.VolumeNameGuid, out var guid);
            Expect("volume id form on a server", "not available", $"error {error} {guid}", error != 0);
            error = WindowsFiles.FinalPath(held, Native.VolumeNameDos, out var normalised);
            Note("normalised name on the share", $"error {error} {normalised}");
        }
        else if (throughJunction) Expect("junction resolved", @"ends with \work", path, path.EndsWith(@"\work", StringComparison.OrdinalIgnoreCase));
        var again = WindowsFiles.HoldFolder(path, out var second);
        using (second)
        {
            ExpectStatus("holding the final path again", NtStatus.Success, again);
            if (NtStatus.Ok(again)) Expect("is the same folder", "yes", Stamp(second).Id.ToString(), Stamp(second).Id.IsSameAs(Stamp(held).Id));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public void F25_CopyFile2KeepsStreamsAndTimes(bool fromShare, bool toShare, bool deep)
    {
        var fromLocal = Box.Folder("from");
        var toLocal = Box.Folder("to");
        if (deep)
            for (var i = 0; i < 4; i++)
            {
                fromLocal = Directory.CreateDirectory(Path.Combine(fromLocal, new string('長', 70))).FullName;
                toLocal = Directory.CreateDirectory(Path.Combine(toLocal, new string('深', 70))).FullName;
            }
        const string name = "中文 檔名（定稿）.txt";
        var source = Box.File(fromLocal, name, "the content");
        const string mark = "[ZoneTransfer]\r\nZoneId=3\r\n";
        File.WriteAllText(source + ":Zone.Identifier", mark);
        File.WriteAllText(source + ":備註", "second stream");
        var written = new DateTime(2019, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetCreationTimeUtc(source, written);
        File.SetLastWriteTimeUtc(source, written);
        File.SetAttributes(source, FileAttributes.Hidden | FileAttributes.Archive);

        var share = fromShare || toShare ? Share(Box.Root) : null;
        var from = Hold(fromShare ? share!.Of(fromLocal) : fromLocal);
        var to = Hold(toShare ? share!.Of(toLocal) : toLocal);
        var fromPath = WindowsFiles.Join(FinalPath(from), name);
        var toPath = WindowsFiles.Join(FinalPath(to), name);
        if (deep) Expect("length of the derived paths", "over 260", $"{fromPath.Length} and {toPath.Length}", fromPath.Length > 260 && toPath.Length > 260);

        var result = Other.Copy(fromPath, toPath);
        ExpectError("CopyFile2 on the derived paths", 0, result);
        if (result != 0) return;
        var copy = Path.Combine(toLocal, name);
        foreach (var (stream, content) in new[] { ("", "the content"), (":Zone.Identifier", mark), (":備註", "second stream") })
        {
            var observed = File.Exists(copy + stream) ? File.ReadAllText(copy + stream) : "(missing)";
            Expect($"stream \"{stream}\"", content, observed, observed == content);
        }
        var info = new FileInfo(copy);
        Expect("modified time", written.ToString("O"), info.LastWriteTimeUtc.ToString("O"), info.LastWriteTimeUtc == written);
        Expect("creation time of a copy", "new", info.CreationTimeUtc.ToString("O"), info.CreationTimeUtc > written);
        Expect("hidden attribute", "kept", info.Attributes.ToString(), info.Attributes.HasFlag(FileAttributes.Hidden));
        var again = Other.Copy(fromPath, toPath);
        Expect("second copy with COPY_FILE_FAIL_IF_EXISTS", "0x80070050 or 0x800700B7", Status((uint)again),
            (uint)again is 0x8007_0050 or 0x8007_00B7);
    }

    [Fact]
    public void F26_ADerivedPathNamesExactlyTheOddFile()
    {
        var local = Box.Folder("work");
        var held = Hold(local);
        Make(held, "a.txt", "plain");
        Make(held, "a.txt.", "with a dot");
        var result = Other.Copy(WindowsFiles.Join(FinalPath(held), "a.txt."), WindowsFiles.Join(FinalPath(held), "copy."));
        ExpectError("copy of \"a.txt.\" to \"copy.\"", 0, result);
        Expect("names", "[a.txt][a.txt.][copy.]", Names(local), Names(local) == "[a.txt][a.txt.][copy.]");
        if (result != 0) return;
        var text = Text(held, "copy.");
        Expect("content of the copy", "with a dot", text, text == "with a dot");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F27_ACopyTakesThePermissionsOfTheTargetFolder(bool share)
    {
        var from = Box.Folder("from");
        var (to, seen) = Place(share, "to");
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var anonymous = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null);
        var folder = new DirectoryInfo(to);
        var folderRules = folder.GetAccessControl();
        folderRules.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read,
            InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(folderRules);
        var source = new FileInfo(Box.File(from, "file.txt"));
        var sourceRules = source.GetAccessControl();
        sourceRules.AddAccessRule(new FileSystemAccessRule(anonymous, FileSystemRights.Read, AccessControlType.Allow));
        source.SetAccessControl(sourceRules);

        var target = Hold(seen);
        ExpectError("CopyFile2", 0, Other.Copy(source.FullName, WindowsFiles.Join(FinalPath(target), "file.txt")));
        var rules = new FileInfo(Path.Combine(to, "file.txt")).GetAccessControl()
            .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        var seenRules = string.Join(", ", rules.Select(r => $"{r.IdentityReference}{(r.IsInherited ? " inherited" : " own")}"));
        Expect("copy has", "the folder's Everyone entry inherited, no own entry, not the source's anonymous entry", seenRules,
            rules.Any(r => r.IsInherited && r.IdentityReference == everyone) && rules.All(r => r.IsInherited)
            && rules.All(r => r.IdentityReference != anonymous));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void F28_CompressionFollowsTheTargetFolder(bool compressedSource)
    {
        var from = Box.Folder("from");
        var to = Box.Folder("to");
        var source = Box.File(from, "file.txt", new string('a', 100_000));
        Other.Compress(compressedSource ? source : to);
        var copy = Path.Combine(to, "file.txt");
        ExpectError("CopyFile2", 0, Other.Copy(source, copy));
        var compressed = File.GetAttributes(copy).HasFlag(FileAttributes.Compressed);
        Expect(compressedSource ? "compressed file into an ordinary folder" : "ordinary file into a compressed folder",
            $"copy compressed: {!compressedSource}", $"copy compressed: {compressed}", compressed != compressedSource);
    }
}

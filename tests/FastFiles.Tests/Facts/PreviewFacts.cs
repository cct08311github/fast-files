using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed class PreviewFacts : WindowsFacts
{
    private static Listing List(string folder) => FolderReader.Read(folder, default, null, default);

    private static FileEntry Entry(Listing listing, string name) =>
        Assert.Single(listing.Entries.ToArray(), e => e.Name == name);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(256)]
    [InlineData(257)]
    [InlineData(4097)]
    public void F57_PreviewReadsOnlyTheMainStreamRegardlessOfTheEnding(int length)
    {
        var folder = Box.Folder("grove");
        const string name = "松林𠮷.dat";
        var file = Path.Combine(folder, name);
        var bytes = new byte[length];
        new Random(57).NextBytes(bytes);
        File.WriteAllBytes(file, bytes);
        File.WriteAllText(file + ":leaf", "another stream");
        var listing = List(folder);
        var entry = Entry(listing, name);
        var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(1);
        Assert.InRange((int)previous, 0, 2);
        try
        {
            using (var probe = WindowsFiles.OpenPreview(folder, name, out _, why => Note("open stage", why)))
                Expect("verified handle", "opened", probe is null ? "refused" : "opened", probe is not null);
            var check = PreviewFile.Read(listing, entry, 0, null, TestContext.Current.CancellationToken);
            if (check.Problem is not null)
            {
                var before = Native.RtlSetThreadPlaceholderCompatibilityMode(2);
                try
                {
                    using var probe = WindowsFiles.OpenPreview(folder, name, out _, why => Note("exposed open stage", why));
                    Note("exposed handle", probe is null ? "refused" : "opened");
                }
                finally { Native.RtlSetThreadPlaceholderCompatibilityMode(before); }
            }
            var mode = Native.RtlSetThreadPlaceholderCompatibilityMode(1);
            Expect("restore placeholder mode", "read and restored", $"{mode}, {check.Problem ?? "read"}", mode == 1 && check.Problem is null);
            using var busy = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Refused("busy", listing, entry);
            mode = Native.RtlSetThreadPlaceholderCompatibilityMode(1);
            Expect("restore mode on refusal", "restored", mode.ToString(), mode == 1);
        }
        finally { Native.RtlSetThreadPlaceholderCompatibilityMode(previous); }
        var result = new List<byte>();
        ItemStamp? original = null;
        for (long at = 0; at == 0 || at < length; at += PreviewFile.PageSize)
        {
            var page = PreviewFile.Read(listing, entry, at, original, TestContext.Current.CancellationToken);
            Expect($"page at {at}", "read", page.Problem ?? "read", page.Problem is null && page.Stamp is not null);
            if (page.Problem is not null) break;
            original ??= page.Stamp;
            result.AddRange(page.Bytes.ToArray());
        }
        Expect("contents", "main bytes only", $"{result.Count} bytes", result.SequenceEqual(bytes));
        Expect("unchanged", "both streams", "read back", File.ReadAllBytes(file).SequenceEqual(bytes)
            && File.ReadAllText(file + ":leaf") == "another stream");
        using var exclusive = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Expect("handles released", "yes", "exclusive access", exclusive.Length == length);
    }

    [Fact]
    public void F58_PreviewRefusesRedirectedPathsAndLinksEvenAfterListing()
    {
        var folder = Box.Folder("grove");
        var target = Box.Folder("other");
        var name = "leaves.bin";
        var file = Box.File(folder, name, "rain");
        var destination = Box.File(target, name, "mist");
        var listing = List(folder);
        var item = Entry(listing, name);
        var share = Share(Box.Root);
        var mapped = Keep(new MappedDrive(share.Unc));
        var subst = Keep(new Subst(Box.Root));
        var link = Path.Combine(Box.Root, "orchard");
        Other.Junction(link, folder);
        var parent = Path.Combine(Box.Root, "forest");
        Directory.CreateSymbolicLink(parent, Box.Folder("trees"));
        Box.File(Box.Folder("trees", "grove"), name, "rain");
        foreach (var (label, location) in new[]
        {
            ("share", share.Of(folder)), ("mapped drive", mapped.Drive + @"\grove"),
            ("subst drive", subst.Drive + @"\grove"), ("junction", link), ("ancestor link", Path.Combine(parent, "grove")),
        })
        {
            var other = Listing.Create([item], default, true, folder: location);
            using var handle = WindowsFiles.OpenPreview(location, name, out _);
            Expect($"{label} before reading a leaf", "no handle", handle is null ? "none" : "opened", handle is null);
            Refused(label, other, item);
        }
        File.Move(file, file + ".old");
        File.CreateSymbolicLink(file, destination);
        CheckLeaf("local target", folder, name);
        Refused("leaf replaced by symlink", listing, item);
        File.Move(file, file + ".link");
        File.CreateSymbolicLink(file, share.Of(destination));
        CheckLeaf("share target", folder, name);
        Refused("leaf replaced by a link to a share", listing, item);
        Expect("unchanged target", "unchanged", "read back", File.ReadAllText(destination) == "mist");

        // Search may list names beneath these explicitly selected roots. It must not use them for content.
        foreach (var (route, root) in new[] { ("share", share.Unc), ("mapped", mapped.Drive + @"\"),
            ("substituted", subst.Drive + @"\") })
        {
            var stop = TestContext.Current.CancellationToken;
            Assert.True(PreviewFile.InReadMode(Native.RtlSetThreadPlaceholderCompatibilityMode, () =>
            {
                using var local = WindowsFiles.OpenSearchRoot(root, localOnly: true);
                Expect(route + " content search", "no handle", local is null ? "none" : "opened", local is null);
                using var start = WindowsFiles.OpenSearchRoot(root, localOnly: false);
                Expect(route + " name root", "held", start is null ? "none" : "held", start is not null);
                if (start is null) return true;
                using var below = WindowsFiles.OpenSearchChild(start, "other", localOnly: false);
                Expect(route + " name child", "held", below is null ? "none" : "held", below is not null);
                if (below is null) return true;
                var rows = SearchListing.Read(below, new long[4096 / sizeof(long)], Path.Join(root, "other"), default, stop);
                Expect(route + " name search", "one entry", $"{rows.Count} rows",
                    rows.Complete && rows.Count == 1 && rows[0].Name == name);
                return true;
            }, false));
            var selected = Path.Join(root, "other");
            var matches = new Matches();
            var names = FileFinder.Find(selected, new(name, null, true), default, matches, null, stop);
            Expect(route + " names", "one ordinary file", names.Counts.ToString(),
                names.Status == FileFinder.State.Complete && names.Counts == new FileFinder.Counts(1, 1, 0, 0, 0, 0)
                && matches.Items is [var hit] && hit.Folder == selected && hit.Entry.Name == name && hit.Hit is null);
            var content = FileFinder.Find(selected, new(null, TextQuery.Create("mist", false), true), default, null, null, stop);
            var duplicates = DuplicateFiles.Find(selected, true, null, stop);
            var unc = route == "share";
            Expect(route + " no contents", "refused before listing", content.Status.ToString(),
                content.Status == (unc ? FileFinder.State.LocalOnly : FileFinder.State.Unavailable)
                && content.Counts.Folders == 0 && content.Counts.Files == 0);
            Expect(route + " no duplicates", "refused before listing", duplicates.Status.ToString(),
                duplicates.Status == (unc ? DuplicateFiles.State.LocalOnly : DuplicateFiles.State.Unavailable)
                && duplicates.Counts.Folders == 0 && duplicates.Groups.IsEmpty);
        }
    }

    private sealed class Matches : IProgress<FileFinder.Found[]>
    {
        internal readonly List<FileFinder.Found> Items = [];
        public void Report(FileFinder.Found[] value) => Items.AddRange(value);
    }

    private void CheckLeaf(string label, string folder, string name)
    {
        using var held = WindowsFiles.OpenPreview(folder, name, out _);
        Expect(label, "no data handle", held is null ? "none" : "opened", held is null);
    }

    private void Refused(string label, Listing listing, FileEntry item)
    {
        var page = PreviewFile.Read(listing, item, 0, null, TestContext.Current.CancellationToken);
        Expect(label, "no preview", page.Problem ?? "read", page.Problem is not null && page.Bytes.Length == 0 && page.Stamp is null);
    }

    [Fact]
    public void F59_PreviewSharesWritingAndRenamingAndDoesNotSwitchObjects()
    {
        var folder = Box.Folder("grove");
        const string name = "maple.txt";
        var path = Box.File(folder, name, new string('x', 300));
        var listing = List(folder);
        var item = Entry(listing, name);
        var page = PreviewFile.Read(listing, item, 0, null, TestContext.Current.CancellationToken);
        Expect("first page", "read", page.Problem ?? "read", page.Stamp is not null && page.Bytes.Length == 256);
        Assert.NotNull(page.Stamp);

        using (var writer = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            var read = PreviewFile.Read(listing, item, 256, page.Stamp, TestContext.Current.CancellationToken);
            Expect("open writer", "last 44 bytes", read.Problem ?? $"{read.Bytes.Length} bytes",
                read.Problem is null && read.Bytes.Length == 44);
        }
        var moved = path + ".old";
        var opened = WindowsFiles.LookAt(path, Native.FileReadAttributes, out var metadata,
            Native.NonDirectoryFile | Native.OpenReparsePoint | Native.OpenNoRecall);
        using var attributesOnly = metadata;
        ExpectStatus("metadata only", NtStatus.Success, opened);
        Assert.True(NtStatus.Ok(opened));
        Assert.True(Stamp(attributesOnly).Id.IsSameAs(page.Stamp.Id));
        var handle = WindowsFiles.OpenPreview(folder, name, out var expected, why => Note("open stage", why));
        Assert.NotNull(handle);
        using (handle)
        {
            var same = WindowsFiles.PreviewPathStillMatches(handle, folder, name, expected);
            Expect("path while unchanged", "matches", same.ToString(), same);
            File.Move(path, moved);
            File.WriteAllText(path, new string('y', 300));
            same = WindowsFiles.PreviewPathStillMatches(handle, folder, name, expected);
            Expect("path after rename", "different", same.ToString(), !same);
            var bytes = new byte[4];
            var error = WindowsFiles.Read(handle, 0, bytes, out var read);
            Expect("still on the first object", "original data", $"{read} bytes, error {error}",
                error == 0 && read == 4 && bytes.AsSpan().SequenceEqual("xxxx"u8));
            foreach (var (label, original) in new[] { ("data", handle), ("metadata", attributesOnly) })
            {
                var status = WindowsFiles.ReopenPreview(original, out var reopened);
                using (reopened)
                {
                    ExpectStatus($"reopen after rename from {label}", NtStatus.Success, status);
                    if (NtStatus.Ok(status))
                    {
                        Array.Clear(bytes);
                        error = WindowsFiles.Read(reopened, 0, bytes, out read);
                        Expect($"reopened original from {label}", "same identity and bytes", $"{read} bytes, error {error}",
                            error == 0 && read == 4 && bytes.AsSpan().SequenceEqual("xxxx"u8)
                            && Stamp(reopened).Id.IsSameAs(page.Stamp.Id));
                    }
                }
            }
        }
        var replacement = List(folder);
        var next = PreviewFile.Read(replacement, Entry(replacement, name), 256, page.Stamp, TestContext.Current.CancellationToken);
        Expect("do not join two files", "no bytes", next.Problem ?? "read", next.Problem is not null && next.Bytes.IsEmpty);
        Expect("both files", "preserved", "read back", File.ReadAllText(moved) == new string('x', 300)
            && File.ReadAllText(path) == new string('y', 300));
    }
}

using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

[SupportedOSPlatform("windows")]
public sealed class RecycleFacts : WindowsFacts
{
    // Only read the ordinary file or refuse. No shell invocation, recycle request or policy change.
    [Theory]
    [InlineData(0)]
    [InlineData(513)]
    public void F84_ObserveOneFileOnAFixedLocalVolume(int length)
    {
        const string name = "葉🌱.bin";
        var folder = Box.Folder("grove");
        var path = Path.Combine(folder, name);
        var bytes = new byte[length];
        new Random(84).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        File.WriteAllText(path + ":twig", "branch");
        var stop = TestContext.Current.CancellationToken;
        var listing = FolderReader.Read(folder, default, null, stop);
        Assert.True(listing.Complete);
        var entry = Assert.Single(listing.Entries.ToArray());
        var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(1);
        Assert.InRange((int)previous, 0, 2);
        try
        {
            var candidate = RecycleInspection.Inspect(listing, [0], out var seen, stop);
            Expect("local snapshot", "observed", seen is null ? "unavailable" : "observed", seen is not null);
            Assert.NotNull(seen);
            var stopped = RecycleInspection.Inspect(listing, [0], out var cancelled, new CancellationToken(true));
            Expect("cancelled local inspection", "no result", "checked", stopped is null && cancelled is null);
            Expect("restored placeholder mode", "yes", "checked", Native.RtlSetThreadPlaceholderCompatibilityMode(1) == 1);
            Expect("ordinary names", "exact", "checked", seen.FolderPath == folder && seen.FilePath == path);
            var drive = new DriveInfo(folder[..3]);
            Expect("drive", "fixed NTFS", "checked", drive.DriveType == DriveType.Fixed && seen.Drive == drive.DriveType
                && drive.DriveFormat == "NTFS" && seen.FileSystem == drive.DriveFormat);
            Expect("independent IDs", "local, distinct, same volume", "checked",
                seen.Folder.Id is { IsKnown: true, OnServer: false } && seen.File.Id is { IsKnown: true, OnServer: false }
                && !seen.File.Id.IsSameAs(seen.Folder.Id) && seen.File.Id.Volume == seen.Folder.Id.Volume);
            var parent = Hold(folder);
            using (var child = Child(parent, name, Native.FileReadAttributes))
            {
                Expect("unchanged parent and leaf", "same stamps", "checked",
                    Stamp(parent) == seen.Folder && Stamp(child) == seen.File && seen.File.Size == length
                    && seen.File.Links == 1 && seen.File.ReparseTag == 0);
                var prefix = $@"\\?\Volume{{{seen.VolumeId:D}}}\";
                Expect("GUID names from independent handles", "same volume and paths", "checked",
                    seen.VolumeId != Guid.Empty
                    && FinalPath(parent).Equals(prefix + folder[3..], StringComparison.OrdinalIgnoreCase)
                    && FinalPath(child).Equals(prefix + path[3..], StringComparison.OrdinalIgnoreCase));
            }

            static string Flag(bool? value) => value switch { true => "yes", false => "no", null => "unknown" };
            Expect("policy and elevation queries", "conclusive",
                $"policy veto: {Flag(seen.NoRecycleFiles)}, elevated: {Flag(seen.Elevated)}",
                seen.NoRecycleFiles.HasValue && seen.Elevated.HasValue);
            Expect("candidate follows both observations", "neither veto", candidate is null ? "refused" : "candidate",
                (candidate is not null) == (seen.NoRecycleFiles is false && seen.Elevated is false));
            var again = RecycleInspection.Inspect(listing, [0], out var second, stop);
            Expect("fresh independent inspection", "same observations including volume", "checked",
                second == seen && (again is null) == (candidate is null));
            var question = RecycleConfirmation.Prepare(listing, [0], seen, stop);
            Assert.Equal(candidate is not null, question is not null);
            if (candidate is not null)
            {
                Assert.NotNull(question);
                var packet = RecycleInput.Read(new MemoryStream(candidate.Encode()));
                Expect("eligible round trip", "same candidate and volume", "checked",
                    again is not null && second is not null && second.VolumeId == seen.VolumeId
                    && candidate.Matches(packet, listing, [0], second));
                question.Answer(question.Candidate, listing, [0]);
                var matched = question.MatchesOnce(packet, listing, [0], () =>
                {
                    var observation = RecycleInspection.Inspect(listing, [0], out var fresh, stop);
                    return observation is null ? null : fresh;
                });
                Expect("confirmed fresh read", "only once", "checked",
                    matched && !question.MatchesOnce(packet, listing, [0], () => throw new InvalidOperationException()));
            }
            else Note("eligible round trip", "not observed on this host, policy or elevation vetoed the candidate");

            Refuse("incomplete listing", listing.AsEarlier());
            Refuse("stale length", Listing.Create([entry with { Size = length + 1 }], default, true, folder: folder));
            Refuse("different creation time", Listing.Create([entry with { Created = entry.Created + 1 }], default, true, folder: folder));
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Refuse("file in use", listing);
            Expect("restored mode after refusal", "yes", "checked", Native.RtlSetThreadPlaceholderCompatibilityMode(1) == 1);

            var link = Path.Combine(Box.Root, "junction");
            Other.Junction(link, folder);
            Refuse("redirected parent", Listing.Create([entry], default, true, folder: link));
            Other.HardLink(Path.Combine(Box.Root, "second.bin"), path);
            Refuse("second link appeared", listing);
            Expect("preserved data", "main and named streams", "read back",
                File.ReadAllBytes(path).SequenceEqual(bytes) && File.ReadAllText(path + ":twig") == "branch");
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Expect("temporary file handles released", "exclusive read", "checked", exclusive.Length == length);
        }
        finally { Native.RtlSetThreadPlaceholderCompatibilityMode(previous); }

        void Refuse(string what, Listing input)
        {
            var result = RecycleInspection.Inspect(input, [0], out var unexpected, stop);
            Expect(what, "no snapshot or candidate", "checked", result is null && unexpected is null);
        }
    }

    // A listing has no file IDs. Keep the original objects alive so Windows cannot reuse their IDs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F90_TheSameListingCanHideAChangedFileOrParent(bool replaceParent)
    {
        const string name = "leaf.bin";
        var folder = Box.Folder("grove");
        var path = Box.File(folder, name, "old leaf");
        File.WriteAllText(path + ":twig", "old twig");
        var stop = TestContext.Current.CancellationToken;
        var listing = FolderReader.Read(folder, default, null, stop);
        Assert.True(listing.Complete && listing.Problem is null);
        var row = Assert.Single(listing.Entries.ToArray());
        var plan = RecycleInspection.Inspect(listing, [0], out var before, stop);
        Assert.NotNull(before);
        var packet = plan is null ? null : RecycleInput.Read(new MemoryStream(plan.Encode()));

        var aside = Path.Combine(Box.Root, "aside");
        var saved = Path.Combine(aside, name);
        if (replaceParent)
        {
            Directory.Move(folder, aside);
            Directory.CreateDirectory(folder);
            File.Move(saved, path);
        }
        else
        {
            Directory.CreateDirectory(aside);
            File.Move(path, saved);
            Box.File(folder, name, "new leaf");
            File.WriteAllText(path + ":twig", "new twig");
            File.SetCreationTimeUtc(path, new DateTime(row.Created, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(path, new DateTime(row.Modified, DateTimeKind.Utc));
        }

        var current = FolderReader.Read(folder, default, null, stop);
        Expect("visible selection", "same row", "checked", current.Complete && current.Problem is null
            && current.Folder == listing.Folder && current.Count == 1 && current[0] == row);
        var next = RecycleInspection.Inspect(listing, [0], out var after, stop);
        Assert.NotNull(after);
        var parent = Hold(folder);
        using var child = Child(parent, name, Native.FileReadAttributes);
        Expect("reopened objects", "same paths and volume, current stamps", "checked",
            before.FolderPath == after.FolderPath && before.FilePath == after.FilePath && before.VolumeId == after.VolumeId
            && Stamp(parent) == after.Folder && Stamp(child) == after.File);
        var kept = Hold(aside);
        if (replaceParent)
        {
            Expect("parent replaced", "original parent aside, same file", "checked",
                before.Folder.Id.IsSameAs(Stamp(kept).Id) && !before.Folder.Id.MayBeSameAs(after.Folder.Id)
                && before.File.Id.IsSameAs(after.File.Id));
        }
        else
        {
            using var original = Child(kept, name, Native.FileReadAttributes);
            Expect("file replaced", "original file aside, same parent", "checked",
                before.File.Id.IsSameAs(Stamp(original).Id) && !before.File.Id.MayBeSameAs(after.File.Id)
                && before.Folder.Id.IsSameAs(after.Folder.Id));
            Expect("replacement data", "both streams intact", "checked",
                File.ReadAllBytes(path).AsSpan().SequenceEqual("new leaf"u8)
                && File.ReadAllBytes(path + ":twig").AsSpan().SequenceEqual("new twig"u8));
        }
        var originalPath = replaceParent ? path : saved;
        Expect("original data", "both streams intact", "checked",
            File.ReadAllBytes(originalPath).AsSpan().SequenceEqual("old leaf"u8)
            && File.ReadAllBytes(originalPath + ":twig").AsSpan().SequenceEqual("old twig"u8));

        Expect("policy and elevation", "known and unchanged", "checked", before.NoRecycleFiles.HasValue
            && before.Elevated.HasValue && before.NoRecycleFiles == after.NoRecycleFiles && before.Elevated == after.Elevated);
        if (before is { NoRecycleFiles: false, Elevated: false })
        {
            Assert.NotNull(plan);
            Assert.NotNull(next);
            Expect("original packet", "matches only before replacement", "checked",
                plan.Matches(packet, listing, [0], before) && !plan.Matches(packet, listing, [0], after)
                && !next.Matches(packet, current, [0], after));
            Expect("new packet", "matches its own observation", "checked",
                next.Matches(RecycleInput.Read(new MemoryStream(next.Encode())), current, [0], after));
        }
        else
        {
            Expect("candidate veto", "neither inspection issued a candidate", "checked", plan is null && next is null);
            Note("eligible packet comparison", "not observed on this host");
        }
    }

    // Only the mounted folder of this test disk is used for writes. No shell operation is requested.
    [Fact]
    public void F91_DirectLetterAndMountPointOfAnIsolatedVolume()
    {
        const string name = "leaf.bin";
        var disk = Keep(new TestDisk(Box, "ntfs", 512, direct: true));
        Assert.NotNull(disk.Drive);
        var mounted = Hold(disk.Root);
        var direct = Hold(disk.Drive);
        var path = FinalPath(mounted);
        Assert.True(FixedDirectory.VolumeRoot(path, out var root, out var volume)
            && root == path && FinalPath(direct) == root && volume != Guid.Empty);
        var identity = Stamp(mounted).Id;
        Assert.True(identity is { IsKnown: true, OnServer: false } && identity.IsSameAs(Stamp(direct).Id)
            && identity.Volume != Stamp(Hold(Box.Root)).Id.Volume);
        var drive = new DriveInfo(disk.Drive);
        var isolated = drive.DriveType == DriveType.Fixed && drive.DriveFormat == "NTFS"
            && drive.VolumeLabel.Equals("fftest", StringComparison.OrdinalIgnoreCase);
        Expect("isolated volume", "separate fixed NTFS volume with the test label", "checked", isolated);
        Assert.True(isolated);

        var folder = Directory.CreateDirectory(Path.Combine(disk.Root, "grove")).FullName;
        var leaf = Box.File(folder, name, "leaf");
        File.WriteAllText(leaf + ":twig", "branch");
        var parent = Hold(folder);
        using var child = Child(parent, name, Native.FileReadAttributes);
        var letter = Path.Combine(disk.Drive, "grove");
        var stop = TestContext.Current.CancellationToken;
        var listing = FolderReader.Read(letter, default, null, stop);
        Assert.True(listing.Complete && listing.Problem is null && listing.Count == 1 && listing[0].Name == name);
        var first = RecycleInspection.Inspect(listing, [0], out var seen, stop);
        Assert.NotNull(seen);
        Expect("volume and both objects", "independently held identities", "checked",
            seen.VolumeId == volume && seen.Folder == Stamp(parent) && seen.File == Stamp(child)
            && seen.Folder.Id.Volume == identity.Volume && seen.File.Id.Volume == identity.Volume
            && seen.Drive == DriveType.Fixed && seen.FileSystem == "NTFS"
            && seen.FolderPath == letter && seen.FilePath == Path.Combine(letter, name)
            && FinalPath(child) == root + @"grove\" + name);
        var again = RecycleInspection.Inspect(listing, [0], out var second, stop);
        Expect("fresh observations", "stable including vetoes", "checked",
            second == seen && (again is null) == (first is null) && seen.NoRecycleFiles.HasValue && seen.Elevated.HasValue);
        Expect("candidate follows observed vetoes", "no policy veto or elevation", first is null ? "refused" : "candidate",
            (first is not null) == (seen.NoRecycleFiles is false && seen.Elevated is false));
        if (first is not null)
        {
            var packet = RecycleInput.Read(new MemoryStream(first.Encode()));
            Expect("eligible packet", "matches repeated inspection", "checked",
                again is not null && second is not null && again.Matches(packet, listing, [0], second));
        }
        else Note("eligible packet", "not observed on this host");

        var alias = Listing.Create([listing[0]], default, true, folder: folder);
        var rejected = RecycleInspection.Inspect(alias, [0], out var unexpected, stop);
        Expect("path through a mount point", "refused", "checked", rejected is null && unexpected is null);
        Expect("preserved data", "both streams intact", "checked",
            File.ReadAllBytes(leaf).AsSpan().SequenceEqual("leaf"u8)
            && File.ReadAllBytes(leaf + ":twig").AsSpan().SequenceEqual("branch"u8));
    }

    // DELETE access permits a rename. Do not rename or delete anything in this test.
    [Fact]
    public void F92_RequireReadAccessOnTheParentThatExcludesRename()
    {
        const string folderName = "grove";
        var folder = Box.Folder(folderName);
        var path = Box.File(folder, "leaf.bin", "leaf");
        var stop = TestContext.Current.CancellationToken;
        var listing = FolderReader.Read(folder, default, null, stop);
        Assert.True(listing.Complete && listing.Problem is null && listing.Count == 1);
        var outer = Hold(Box.Root);
        var physical = WindowsFiles.DeviceDirectory(folder);
        Assert.NotNull(physical);
        using var metadata = WindowsFiles.OpenStateFolder(physical);
        using (var writer = Child(outer, folderName, Native.Delete | Native.FileReadAttributes))
        {
            Expect("metadata alone", "rename access on the same folder", "checked",
                Stamp(metadata).Id.IsSameAs(Stamp(writer).Id));
            var conflict = WindowsFiles.ReopenStateFolder(metadata, out var refused);
            using (refused) ExpectStatus("reopen with existing rename access", NtStatus.SharingViolation, conflict);
            var result = RecycleInspection.Inspect(listing, [0], out var observed, stop);
            Expect("pre-existing rename access", "no candidate or observation", "checked",
                result is null && observed is null);
        }

        var status = WindowsFiles.ReopenStateFolder(metadata, out var held);
        using (held)
        {
            Assert.True(NtStatus.Ok(status));
            Expect("same folder held", "same stamp", "checked", Stamp(held) == Stamp(metadata));
            var blocked = WindowsFiles.Open(outer, folderName, Native.Delete,
                Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var denied);
            using (denied) ExpectStatus("request for rename access", NtStatus.SharingViolation, blocked);
        }
        var calls = 0;
        _ = RecycleInspection.Inspect(listing, [0], out var again, stop, () =>
        {
            calls++;
            var blocked = WindowsFiles.Open(outer, folderName, Native.Delete,
                Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var denied);
            using (denied) ExpectStatus("parent rename access at the final check", NtStatus.SharingViolation, blocked);
            var leaf = WindowsFiles.Open(metadata, "leaf.bin", Native.Delete,
                Native.ShareRead | Native.ShareWrite | Native.ShareDelete, out var refused);
            using (refused) ExpectStatus("file rename access at the final check", NtStatus.SharingViolation, leaf);
        });
        Assert.NotNull(again);
        Assert.Equal(1, calls);
        CheckReleased("after inspection");
        using var late = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var cancelled = RecycleInspection.Inspect(listing, [0], out var partial, late.Token, late.Cancel);
        Expect("late cancellation", "no result", "checked", late.IsCancellationRequested && cancelled is null && partial is null);
        CheckReleased("after cancellation");
        var final = false;
        var unavailable = RecycleInspection.Inspect(listing, [0], out partial, stop, () =>
        {
            final = true;
            throw new IOException();
        });
        Expect("final check interrupted", "no result", "checked", final && unavailable is null && partial is null);
        CheckReleased("after failure");
        Expect("preserved data", "original bytes", "checked", File.ReadAllBytes(path).AsSpan().SequenceEqual("leaf"u8));

        void CheckReleased(string when)
        {
            using (var released = Child(outer, folderName, Native.Delete | Native.FileReadAttributes))
                Expect(when, "rename access on the same folder", "checked", Stamp(released) == again.Folder);
            using (var released = Child(metadata, "leaf.bin", Native.Delete | Native.FileReadAttributes))
                Expect(when, "rename access on the same file", "checked", Stamp(released) == again.File);
        }
    }
}

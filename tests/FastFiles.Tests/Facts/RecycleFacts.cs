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
            if (candidate is not null)
            {
                var packet = RecycleInput.Read(new MemoryStream(candidate.Encode()));
                Expect("eligible round trip", "same candidate and volume", "checked",
                    again is not null && second is not null && second.VolumeId == seen.VolumeId
                    && candidate.Matches(packet, listing, [0], second));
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
}

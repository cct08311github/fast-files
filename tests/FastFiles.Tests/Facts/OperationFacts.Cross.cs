using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using Xunit;
using RemovalProof = FastFiles.Core.Operations.ReplaceProof.RemovalProof;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public unsafe void F65_VerifyTheFinalCopyOnAnotherVolumeAndKeepTheSource(bool share, bool fromDisk)
    {
        var disk = Keep(new TestDisk(Box, "ntfs", 64));
        var mounted = Directory.CreateDirectory(Path.Combine(disk.Root, "files")).FullName;
        var local = Box.Folder("host", "files");
        var host = share ? Share(Box.Folder("host")).Of(local) : local;
        var (from, to) = fromDisk ? (mounted, host) : (host, mounted);
        const string name = "fir.bin", temp = "fir.tmp", saved = "fir-kept.bin", busy = "oak.bin";
        var data = new byte[(1 << 20) + 17];
        var extra = new byte[5001];
        var random = new Random(65);
        random.NextBytes(data);
        random.NextBytes(extra);
        var path = Path.Combine(fromDisk ? mounted : local, name);
        File.WriteAllBytes(path, data);
        File.WriteAllBytes(path + ":extra", extra);
        var created = new DateTime(2024, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(19);
        var modified = created.AddDays(7).AddTicks(25);
        File.SetCreationTimeUtc(path, created);
        File.SetLastWriteTimeUtc(path, modified);
        var occupied = Box.File(fromDisk ? mounted : local, busy, "oak");

        var there = Folder(from, share && !fromDisk);
        var target = Folder(to, share && fromDisk);
        var destination = Stamp(target, Files).Id;
        const uint access = Native.FileReadData | ForGuard;
        var handle = Child(((WindowsFileSystem.Held)there).Handle, name, access, Native.ShareRead);
        using var source = new WindowsFileSystem.Held(handle, access, Native.ShareRead);
        var before = Stamp(source, Files);
        Assert.True(before.Id.IsKnown && before.Changed > ItemStamp.Ticks(0));
        Assert.Equal(share && !fromDisk, before.Id.OnServer);
        Assert.Equal(Stamp(there, Files).Id.Volume, before.Id.Volume);
        Assert.NotEqual(destination.Volume, before.Id.Volume);
        Check(source, before.Id);

        var watch = new ObservedCopy(before, temp);
        Require("copy across volumes with the source held", Files.Copy(there, name, target, temp, watch));
        var made = watch.Made;
        Assert.True(made.IsKnown && !before.Id.MayBeSameAs(made));
        Assert.Equal(destination.Volume, made.Volume);
        Assert.Equal(destination.OnServer, made.OnServer);
        using (var finishing = Item(target, temp, Use.Finish))
        {
            Assert.True(made.IsSameAs(Stamp(finishing, Files).Id));
            var basic = new Native.BasicInfo
            {
                CreationTime = before.Created - ItemStamp.Ticks(0),
                LastWriteTime = before.Modified - ItemStamp.Ticks(0),
            };
            var set = Native.SetFileInformationByHandle(((WindowsFileSystem.Held)finishing).Handle,
                Native.FileBasicInfo, &basic, (uint)sizeof(Native.BasicInfo));
            var error = set ? 0 : Marshal.GetLastPInvokeError();
            Expect("set creation and write times", "success", $"error {error}", set);
            Assert.True(set);
            Require("flush before rename", Files.Flush(finishing));
            Check(finishing, made);
            Require("non-replacing rename of the flushed copy", Files.Rename(finishing, null, name));
            Require("flush after rename on the same handle", Files.Flush(finishing));
        }

        // The comparison starts only after opening the committed name again.
        using (var final = Item(target, name, Use.Finish))
        {
            Check(final, made);
            Assert.Equal(before.Changed, Stamp(source, Files).Changed);
            long compared = 0;
            var progress = new Heard(p => compared = p.Bytes);
            var (proof, reason) = RemovalProof.Compare(Files, source, before, final, true, default, progress, default);
            using (proof)
            {
                Expect("comparison including the named stream", "proved", $"{reason}, {compared} bytes",
                    proof is not null && reason == Reason.None && compared == data.LongLength + extra.LongLength);
                Assert.Equal(Reason.None, reason);
                Assert.NotNull(proof);
                Assert.Equal(data.LongLength + extra.LongLength, compared);
                var writers = FileOperations.Writers.From(default);
                Assert.True(FileOperations.MayRemoveSourceAfterCopy(writers, proof, source, final));
                var collision = Files.Rename(source, null, busy);
                Expect("occupied retention name", "NameTaken", $"{collision.Kind}, error {collision.Code}",
                    collision.Kind == FsKind.NameTaken);
                Assert.Equal(FsKind.NameTaken, collision.Kind);
                Assert.Equal("oak", File.ReadAllText(occupied));
                Assert.True(FileOperations.MayRemoveSourceAfterCopy(writers, proof, source, final));
                Require("keep the source while both sets of streams are held", Files.Rename(source, null, saved));
                var changed = Stamp(source, Files).Changed != before.Changed;
                var stale = FileOperations.MayRemoveSourceAfterCopy(writers, proof, source, final);
                Expect("old proof after the source rename", "changed stamp and refused",
                    $"changed {changed}, accepted {stale}", changed && !stale);
                Assert.True(changed);
                Assert.False(stale);
                Both("retained", saved);
                Assert.False(proof.IsFor(source, final));
            }

            // Restoration is a separate operation. Release the retired proof and its stream handles
            // before restoring, keeping the original source handle throughout both renames.
            Assert.False(proof.IsFor(source, final));
            Assert.True(source.KeepsWritersOut);
            Check(source, before.Id);
            ExpectNames("before restore", from, saved, busy);
            Require("restore by the original source handle", Files.Rename(source, null, name));
            Assert.False(proof.IsFor(source, final));
            Check(source, before.Id);
        }
        source.Dispose();
        Both("restored", name);
        Assert.Equal("oak", File.ReadAllText(occupied));

        IHeld Folder(string folder, bool onServer)
        {
            Require("hold folder", Files.HoldFolder(folder, out var held));
            var result = Keep(held!);
            var id = Stamp(result, Files).Id;
            Assert.True(id.IsKnown);
            Assert.Equal(onServer, id.OnServer);
            Require("query volume", Files.FileSystem(result, out var system));
            Assert.Equal("NTFS", system, ignoreCase: true);
            return result;
        }

        void Require(string step, FsError error)
        {
            Expect(step, "success", $"{error.Kind}, error {error.Code}", error.Ok);
            Assert.True(error.Ok);
        }

        void Check(IHeld item, FileIdentity expected)
        {
            var stamp = Stamp(item, Files);
            Assert.True(expected.IsSameAs(stamp.Id));
            Assert.Equal(expected.OnServer, stamp.Id.OnServer);
            Assert.True(stamp is { IsFolder: false, ReparseTag: 0, Links: 1 });
            Assert.Equal(data.LongLength, stamp.Size);
            Assert.Equal(created.Ticks, stamp.Created);
            Assert.Equal(modified.Ticks, stamp.Modified);
            Require("list named streams", Files.Streams(item, out var streams));
            Assert.Equal(new NamedStream(":extra:$DATA", extra.LongLength), Assert.Single(streams));
        }

        void Both(string step, string original)
        {
            ExpectNames($"{step} source names", from, original, busy);
            ExpectNames($"{step} target name", to, name);
            using var left = Item(there, original, Use.Look);
            using var right = Item(target, name, Use.Look);
            Check(left, before.Id);
            Check(right, made);
            foreach (var (side, item) in new[] { ("source", left), ("copy", right) })
            {
                var (main, error) = PastCache(item);
                var (named, failed) = PastCache(item, ":extra:$DATA");
                var complete = error == 0 && failed == 0 && main is not null && named is not null
                    && main.AsSpan().SequenceEqual(data) && named.AsSpan().SequenceEqual(extra);
                Expect($"{step} {side}", "both streams complete",
                    $"errors {error} and {failed}, equal {complete}", complete);
                Assert.True(complete);
            }
        }
    }

    private sealed class ObservedCopy(ItemStamp expected, string temp) : ICopyWatch
    {
        public FileIdentity Made { get; private set; }
        public bool Cancelling => false;
        public bool Started(ItemStamp source, ItemStamp copy, string copyPath, string folderPath, IHeld borrowedCopy)
        {
            Made = copy.Id;
            return Made.IsKnown && copy is { IsFolder: false, ReparseTag: 0, Links: 1 } && StreamStarted(source)
                && copyPath.Equals(WindowsFiles.Join(folderPath, temp), StringComparison.OrdinalIgnoreCase);
        }
        public bool StreamStarted(ItemStamp? source) => source is null || expected.Id.IsSameAs(source.Id)
            && expected.Id.OnServer == source.Id.OnServer && source.Modified == expected.Modified;
        public bool Progress(long bytes) => true;
    }
}

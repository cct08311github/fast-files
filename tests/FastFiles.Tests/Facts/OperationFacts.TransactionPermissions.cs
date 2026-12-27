using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Xunit;
using Held = FastFiles.Core.Operations.WindowsFileSystem.Held;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    public enum PermissionCase { Same, Inheriting, Protected, ObserveWhileOpen, ObserveAfterClose }

    [Theory]
    [InlineData(PermissionCase.Same, false)]
    [InlineData(PermissionCase.Same, true)]
    [InlineData(PermissionCase.Inheriting, false)]
    [InlineData(PermissionCase.Inheriting, true)]
    [InlineData(PermissionCase.Protected, false)]
    [InlineData(PermissionCase.Protected, true)]
    [InlineData(PermissionCase.ObserveWhileOpen, false)]
    [InlineData(PermissionCase.ObserveWhileOpen, true)]
    [InlineData(PermissionCase.ObserveAfterClose, false)]
    [InlineData(PermissionCase.ObserveAfterClose, true)]
    public void F77_ThePreparedPermissionsAndContentsThroughReplacement(PermissionCase scenario, bool commit)
    {
        if (scenario is PermissionCase.ObserveWhileOpen or PermissionCase.ObserveAfterClose)
        {
            ObserveOtherDaclWriter(scenario == PermissionCase.ObserveAfterClose, commit);
            return;
        }

        const string name = "ash.bin", temp = "ash.tmp";
        var from = Box.Folder("from");
        var into = Box.Folder("into");
        using var start = (Held)HeldFolder(from);
        using var target = (Held)HeldFolder(into);
        var sourcePath = LocalName(start, name);
        var oldPath = LocalName(target, name);
        var prepared = LocalName(target, temp);
        var volume = Stamp(start, Files).Id.Volume;
        Assert.Equal(volume, Stamp(target, Files).Id.Volume);
        CheckNameControls(sourcePath);
        CheckNameControls(oldPath);

        var data = new byte[(1 << 20) + 17];
        var bud = new byte[5001];
        var random = new Random(77);
        random.NextBytes(data);
        random.NextBytes(bud);
        byte[] oldData = [3, 5, 8], oldBud = [13, 21], leaf = [34, 55, 89];
        NewStream(sourcePath, data);
        NewStream(sourcePath + ":bud", bud);
        NewStream(oldPath, oldData);
        NewStream(oldPath + ":bud", oldBud);
        NewStream(oldPath + ":leaf", leaf);
        var created = new DateTime(2024, 4, 7, 8, 9, 10, DateTimeKind.Utc).AddTicks(13);
        var modified = created.AddDays(4).AddTicks(17);
        File.SetCreationTimeUtc(sourcePath, created);
        File.SetLastWriteTimeUtc(sourcePath, modified);
        File.SetCreationTimeUtc(oldPath, created.AddDays(-14));
        File.SetLastWriteTimeUtc(oldPath, modified.AddDays(-7));
        if (scenario != PermissionCase.Same)
            RestrictFixture(Path.Combine(into, name), scenario == PermissionCase.Protected);

        ItemStamp before, original, made;
        DaclSnapshot sourceList, wanted;
        // F66 uses ordinary handles. Do not reinterpret a transaction handle as either of these roles.
        using (var source = (Held)Item(start, name, Use.Read))
        using (var guard = (Held)Item(target, name, Use.ReadForMove))
        {
            before = Stamp(source, Files);
            original = Stamp(guard, Files);
            Assert.False(before.Id.MayBeSameAs(original.Id));
            Assert.Equal(created.Ticks, before.Created);
            Assert.Equal(modified.Ticks, before.Modified);
            Assert.Equal(created.AddDays(-14).Ticks, original.Created);
            Assert.Equal(modified.AddDays(-7).Ticks, original.Modified);
            sourceList = ReadDacl(source.Handle);
            wanted = ReadDacl(guard.Handle);
            Assert.Equal(scenario == PermissionCase.Protected, wanted.Protected);
            if (!wanted.Protected) Assert.True(wanted.Inherited);
            Check(source, before, sourceList);
            Check(guard, original, wanted, old: true);

            var watch = new ObservedCopy(before, temp);
            Require("prepare a separate copy", Files.Copy(start, name, target, temp, watch));
            using var finish = (Held)Item(target, temp, Use.Finish);
            var initial = Stamp(finish, Files);
            Assert.True(watch.Made.IsSameAs(initial.Id) && !watch.Made.OnServer && !initial.Id.OnServer);
            Assert.True(PermissionPair.CanMatch(original, initial));
            Assert.False(before.Id.MayBeSameAs(initial.Id));
            Assert.Equal(volume, initial.Id.Volume);
            Assert.True(initial.Created > ItemStamp.Ticks(0));
            Assert.NotEqual(original.Created, initial.Created);
            Require("prepare timestamps", Files.SetBasic(finish, before.Attributes, before.Modified));
            Require("flush contents", Files.Flush(finish));
            CheckBytes(finish, false);
            using (var reader = Child(target.Handle, temp, Native.FileReadAttributes | Native.ReadControl))
            {
                Assert.True(initial.Id.IsSameAs(Stamp(reader).Id));
                Assert.Equal(scenario == PermissionCase.Same, wanted.Matches(ReadDacl(reader)));
            }
            Assert.Equal(scenario == PermissionCase.Same, Files.MatchPermissions(guard, finish, false).Ok);
            Require("apply the guarded list only if needed", Files.MatchPermissions(guard, finish, true));
            Require("flush the prepared file", Files.Flush(finish));
            Require("verify again without applying", Files.MatchPermissions(guard, finish, false));
            made = Stamp(finish, Files);
            Assert.True(watch.Made.IsSameAs(made.Id) && !made.Id.OnServer);
            Assert.Equal(initial.Created, made.Created);
            Assert.Equal(before.Modified, made.Modified);
            Check(source, before, sourceList);
            Check(guard, original, wanted, old: true);
        }

        WithTransaction(commit, transaction =>
        {
            using (var source = TryInTransaction(sourcePath, transaction, out var sourceError))
            using (var ready = InTransaction(prepared, transaction))
            {
                Assert.Equal(0, sourceError);
                Assert.NotNull(source);
                var writers = FileOperations.Writers.From(FsError.OfWin32(sourceError));
                using var old = InTransaction(oldPath, transaction);
                Check(source, before, sourceList);
                Check(ready, made, wanted);
                Check(old, original, wanted, old: true);
                RejectWriters("source open", sourcePath);
                RejectWriters("prepared open", prepared);
                RejectWriters("old open", oldPath);

                // This proof belongs to the reopened pair. Its stream handles stay live through the rename.
                long compared = 0;
                var (proof, why) = ReplaceProof.RemovalProof.Compare(Files, source, before, ready, true,
                    default, new Heard(p => compared = p.Bytes), default);
                using (proof)
                {
                    Expect("compare both streams", "complete", $"{why}, {compared} bytes",
                        proof is not null && why == Reason.None && compared == data.LongLength + bud.LongLength);
                    Assert.Equal(Reason.None, why);
                    Assert.NotNull(proof);
                    Assert.Equal(data.LongLength + bud.LongLength, compared);
                    Check(old, original, wanted, old: true);
                    old.Dispose(); // The classic rename needs the old handle closed, with the transaction still live.
                    RejectWriters("old closed", oldPath);
                    Assert.True(sourceList.Matches(ReadDacl(source.Handle)));
                    Assert.True(wanted.Matches(ReadDacl(ready.Handle)));
                    Assert.Equal(ConflictChoice.Overwrite, FileOperations.BeforeReplacing(ConflictChoice.Overwrite,
                        writers, proof, source, ready));
                    var status = WindowsFiles.Rename(ready.Handle, null, name, RenameMode.Replace);
                    ExpectStatus("one replacing rename", NtStatus.Success, status);
                    Assert.Equal(NtStatus.Success, status);
                    Check(ready, made, wanted, renamed: true);
                    Check(source, before, sourceList);
                }
            }
            RejectWriters("source closed", sourcePath);
            RejectWriters("outside target", oldPath);
            RejectWriters("outside temporary file", prepared);
            ExpectNames("outside before ending", into, name, temp);
        });

        ExpectNames("retained source", from, name);
        using (var source = (Held)Item(start, name, Use.Read)) Check(source, before, sourceList);
        if (commit)
        {
            ExpectNames("only the new target", into, name);
            using var result = (Held)Item(target, name, Use.Read);
            Check(result, made, wanted, renamed: true);
        }
        else
        {
            ExpectNames("old and prepared files after rollback", into, name, temp);
            using var old = (Held)Item(target, name, Use.Read);
            using var copy = (Held)Item(target, temp, Use.Read);
            Check(old, original, wanted, old: true);
            Check(copy, made, wanted);
        }

        void Require(string step, FsError error)
        {
            Expect(step, "success", $"error {error.Code}", error.Ok);
            Assert.True(error.Ok);
        }

        void Check(Held item, ItemStamp expected, DaclSnapshot permissions, bool old = false, bool renamed = false)
        {
            var stamp = Stamp(item, Files);
            Assert.True(PermissionPair.PlainFile(stamp) && !stamp.Id.OnServer && stamp.Id.Volume == volume);
            Assert.True(expected.Id.IsSameAs(stamp.Id));
            Assert.Equal(expected.Created, stamp.Created);
            Assert.Equal(expected.Modified, stamp.Modified);
            // Renaming can advance the change time. No attribute, ID, size or other time may change.
            Assert.True(stamp.Changed > ItemStamp.Ticks(0));
            Assert.Equal(renamed ? expected with { Changed = stamp.Changed } : expected, stamp);
            Assert.True(permissions.Matches(ReadDacl(item.Handle)));
            CheckBytes(item, old);
        }

        void CheckBytes(Held item, bool old)
        {
            Assert.True(Files.Streams(item, out var streams).Ok);
            var extra = old ? oldBud : bud;
            Assert.Equal(old ? 2 : 1, streams.Count);
            Assert.Contains(new NamedStream(":bud:$DATA", extra.LongLength), streams);
            Assert.Equal(old ? oldData.LongLength : data.LongLength, Stamp(item, Files).Size);
            Read("", old ? oldData : data);
            Read(":bud:$DATA", extra);
            if (old)
            {
                Assert.Contains(new NamedStream(":leaf:$DATA", leaf.LongLength), streams);
                Read(":leaf:$DATA", leaf);
            }

            void Read(string stream, byte[] bytes)
            {
                var (actual, error) = PastCache(item, stream);
                Assert.Equal(0, error);
                Assert.Equal(bytes, actual);
            }
        }
    }

    private static void RestrictFixture(string path, bool protect, bool denyAppend = false)
    {
        var file = new FileInfo(path);
        var rules = file.GetAccessControl(AccessControlSections.Access);
        rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
            denyAppend ? FileSystemRights.AppendData : FileSystemRights.WriteData, AccessControlType.Deny));
        if (protect) rules.SetAccessRuleProtection(true, true);
        file.SetAccessControl(rules);
    }

    // Independent disposable control. This observation cannot grant permission for any rename.
    private void ObserveOtherDaclWriter(bool afterClose, bool commit)
    {
        const string name = "probe.bin", model = "restricted.bin", control = "ordinary.bin";
        var directory = Box.Folder("observe");
        using var folder = (Held)HeldFolder(directory);
        var path = LocalName(folder, name);
        var other = LocalName(folder, control);
        byte[] bytes = [2, 3, 5];
        NewStream(path, bytes);
        NewStream(other, bytes);
        NewStream(LocalName(folder, model), bytes);
        RestrictFixture(Path.Combine(directory, model), true);
        DaclSnapshot wanted;
        using (var template = (Held)Item(folder, model, Use.Read)) wanted = ReadDacl(template.Handle);
        Assert.True(wanted.Protected);
        ItemStamp before;
        DaclSnapshot baseline;
        using (var probe = (Held)Item(folder, name, Use.Read))
        {
            before = Stamp(probe, Files);
            baseline = ReadDacl(probe.Handle);
            Assert.False(wanted.Matches(baseline));
        }
        ItemStamp ordinary;
        using (var plain = (Held)Item(folder, control, Use.Read))
        {
            ordinary = Stamp(plain, Files);
            Assert.True(baseline.Matches(ReadDacl(plain.Handle)));
        }
        Assert.False(before.Id.MayBeSameAs(ordinary.Id));
        Assert.True(TryChange("before, ordinary control", other, ordinary.Id));
        bool changed = false;
        WithTransaction(commit, transaction =>
        {
            using (var held = InTransaction(path, transaction))
            {
                Assert.Equal(before, Stamp(held, Files));
                Assert.True(baseline.Matches(ReadDacl(held.Handle)));
                if (!afterClose)
                {
                    changed = TryChange("while open", path, before.Id);
                    var inside = ReadDacl(held.Handle);
                    Note("transaction view after ordinary writer", $"changed list {wanted.Matches(inside)}");
                    Assert.True(baseline.Matches(inside) || changed && wanted.Matches(inside));
                }
            }
            if (afterClose) changed = TryChange("after closing the file", path, before.Id);
        });
        using (var probe = (Held)Item(folder, name, Use.Read))
        {
            var after = Stamp(probe, Files);
            Assert.True(before.Id.IsSameAs(after.Id) && !after.Id.OnServer);
            Assert.Equal(before.Created, after.Created);
            Assert.Equal(before.Modified, after.Modified);
            var actual = ReadDacl(probe.Handle);
            Note("external change after ending", $"write succeeded {changed}, changed list {wanted.Matches(actual)}");
            Assert.True((changed ? wanted : baseline).Matches(actual));
        }
        // Even a successful competing write must be followed by a real, distinct post-transaction change.
        RestrictFixture(Path.Combine(directory, model), true, denyAppend: true);
        using (var template = (Held)Item(folder, model, Use.Read))
        {
            var stricter = ReadDacl(template.Handle);
            Assert.False(wanted.Matches(stricter) || baseline.Matches(stricter));
            wanted = stricter;
        }
        Assert.True(TryChange("after ending", path, before.Id));
        using (var probe = (Held)Item(folder, name, Use.Read))
        {
            Assert.True(before.Id.IsSameAs(Stamp(probe, Files).Id));
            Assert.True(wanted.Matches(ReadDacl(probe.Handle)));
        }
        ExpectNames("observation files", directory, name, model, control);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(bytes, File.ReadAllBytes(other));

        bool TryChange(string step, string file, FileIdentity id)
        {
            using var template = (Held)Item(folder, model, Use.Read);
            Assert.True(wanted.Matches(ReadDacl(template.Handle)));
            var error = Other.Open(file, Native.FileReadAttributes | Native.ReadControl | Native.WriteDac,
                Other.All, out var writer);
            using (writer)
            {
                var opened = !writer.IsInvalid;
                if (opened)
                {
                    var seen = Stamp(writer);
                    Assert.True(id.IsSameAs(seen.Id) && !seen.Id.OnServer && PermissionPair.PlainFile(seen));
                    error = Other.CopyDacl(template.Handle, writer);
                }
                Note(step, $"WRITE_DAC open {opened}, error {error}");
                if (!opened || error != 0)
                {
                    Assert.True(error is 32 or 6800, $"Unexpected writer error {error}");
                    return false;
                }
                Assert.True(wanted.Matches(ReadDacl(writer)));
                return true;
            }
        }
    }
}

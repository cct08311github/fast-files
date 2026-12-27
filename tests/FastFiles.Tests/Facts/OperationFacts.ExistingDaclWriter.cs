using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;
using Held = FastFiles.Core.Operations.WindowsFileSystem.Held;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    // F77 asks for WRITE_DAC after the transaction has opened the file. Here one ordinary handle
    // already has that right. No operation on a name follows from either observation.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F82_AnExistingDaclWriterBeforeTheTransactionEnds(bool afterClose, bool commit)
    {
        const string name = "birch.bin", first = "first.bin", second = "second.bin", last = "last.bin";
        const uint metadata = Native.FileReadAttributes | Native.ReadControl;
        var directory = Box.Folder("existing");
        using var folder = (Held)HeldFolder(directory);
        var path = LocalName(folder, name);
        byte[] data = [2, 3, 5, 7, 11], bud = [13, 17, 19];
        NewStream(path, data);
        NewStream(path + ":bud", bud);

        // The three templates only add F77's anonymous denies or protect the inherited entries.
        using var ordinary = Template(first, false);
        using var competing = Template(second, false, true);
        using var released = Template(last, true, true);
        var baseline = ReadDacl(ordinary.Handle);
        var wanted = ReadDacl(competing.Handle);
        var final = ReadDacl(released.Handle);
        Assert.True(baseline.Inherited && !baseline.Protected && wanted.Inherited && !wanted.Protected && final.Protected);
        Assert.False(baseline.Matches(wanted) || wanted.Matches(final));

        ItemStamp initial;
        DaclSnapshot inherited;
        using (var probe = (Held)Item(folder, name, Use.Read))
        {
            initial = Stamp(probe, Files);
            inherited = ReadDacl(probe.Handle);
            Assert.False(baseline.Matches(inherited));
            CheckFile(probe);
        }

        // The same request is usable alongside an ordinary guard with the transaction's share mode.
        // Close this control so the actual writer has no previous changes pending on its handle.
        const uint access = ForGuard | Native.FileReadData | Native.FileWriteAttributes;
        var control = Other.Open(path, metadata | Native.WriteDac, Other.All, out var prior);
        using (prior)
        {
            Assert.Equal(0, control);
            using var normal = Child(folder.Handle, name, access, Native.ShareRead);
            CheckOutside(prior, inherited);
            CheckOutside(normal, inherited);
            var applied = Other.CopyDacl(ordinary.Handle, prior);
            ExpectError("ordinary guard with an existing DACL writer", 0, applied);
            Assert.Equal(0, applied);
            CheckOutside(prior, baseline);
            CheckOutside(normal, baseline);
        }
        CheckByName(baseline);

        // Establish a genuine transaction on this same file and list, then isolate the effect of
        // a pre-existing metadata reader. No data or delete access on either pre-existing handle.
        WithTransaction(false, transaction =>
        {
            using var held = InTransaction(path, transaction);
            CheckInside(transaction, held, baseline);
        });
        var query = Other.Open(path, metadata, Other.All, out var reader);
        using (reader)
        {
            Assert.Equal(0, query);
            CheckOutside(reader, baseline);
            WithTransaction(false, transaction =>
            {
                using var held = TryInTransaction(path, transaction, out var error);
                Note("transaction with a metadata reader", $"opened {held is not null}, error {error}");
                if (held is null) Assert.True(error is 32 or 6800);
                else CheckInside(transaction, held, baseline);
            });
        }

        // The competing write and the post-transaction control use this same ordinary handle.
        var opened = Other.Open(path, metadata | Native.WriteDac, Other.All, out var writer);
        using (writer)
        {
            Assert.Equal(0, opened);
            CheckOutside(writer, baseline);
            Assert.Equal(0, Other.TryOpen(path, Native.FileWriteData));
            var before = Stamp(writer);
            bool? changed = null;
            var acquired = false;
            WithTransaction(commit, transaction =>
            {
                using (var held = TryInTransaction(path, transaction, out var error))
                {
                    Note("transaction with an existing DACL writer", $"opened {held is not null}, error {error}");
                    if (held is null)
                    {
                        Assert.True(error is 32 or 6800);
                        Note("permission change", "not attempted, the transaction could not acquire the file");
                        return;
                    }
                    acquired = true;
                    Assert.True(before == Stamp(held, Files));
                    CheckInside(transaction, held, baseline);
                    if (!afterClose)
                    {
                        changed = Attempt(transaction);
                        CheckInside(transaction, held, baseline, changed.Value);
                    }
                }
                if (afterClose)
                {
                    // No transaction file handle or stream reader is open during the competing call.
                    changed = Attempt(transaction);
                    using var again = InTransaction(path, transaction);
                    CheckInside(transaction, again, baseline, changed.Value);
                }
                Assert.Equal(Pending, OutcomeOf(transaction));
            });

            // These observations use a read-only transaction. They say nothing about a pending rename.
            Assert.Equal(acquired, changed.HasValue);
            Note("existing writer observation", changed switch
            {
                null => "not observed, transactional open refused",
                true => "writer changed permissions",
                false => "writer refused",
            });
            var expected = changed == true ? wanted : baseline;
            Note("after ending", $"write {changed?.ToString() ?? "not attempted"}, changed list {wanted.Matches(ReadDacl(writer))}");
            CheckOutside(writer, expected);
            CheckByName(expected);
            Assert.Equal(0, Other.TryOpen(path, Native.FileWriteData));
            // A distinct change on the very same handle must work after either commit or rollback.
            var post = Other.CopyDacl(released.Handle, writer);
            ExpectError("existing DACL writer after ending", 0, post);
            Assert.Equal(0, post);
            CheckOutside(writer, final);

            bool Attempt(SafeFileHandle transaction)
            {
                Assert.Equal(Pending, OutcomeOf(transaction));
                CheckOutside(writer, baseline);
                var blocked = Other.TryOpen(path, Native.FileWriteData);
                Expect("data writer before permission change", "writer conflict", $"error {blocked}", blocked is 32 or 6800);
                Assert.True(blocked is 32 or 6800);
                var error = Other.CopyDacl(competing.Handle, writer);
                var observed = ReadDacl(writer);
                Note(afterClose ? "after file close" : "while file open",
                    $"existing WRITE_DAC error {error}, outside changed list {wanted.Matches(observed)}");
                Assert.True(error is 0 or 32 or 6800, $"Unexpected permission error {error}");
                CheckOutside(writer, error == 0 ? wanted : baseline);
                Assert.Equal(Pending, OutcomeOf(transaction));
                return error == 0;
            }
        }
        CheckByName(final);
        ExpectNames("only the fixture files", directory, name, first, second, last);

        Held Template(string leaf, bool protect, bool append = false)
        {
            NewStream(LocalName(folder, leaf), [23]);
            var file = Path.Combine(directory, leaf);
            RestrictFixture(file, protect);
            if (append) RestrictFixture(file, protect, denyAppend: true);
            return (Held)Item(folder, leaf, Use.Read);
        }

        void CheckOutside(SafeFileHandle file, DaclSnapshot expected)
        {
            CheckIdentity(Stamp(file));
            Assert.True(expected.Matches(ReadDacl(file)));
        }

        void CheckInside(SafeFileHandle transaction, Held held, DaclSnapshot expected, bool written = false)
        {
            Assert.True(TransactionLock.Check(transaction, held.Handle).Ok);
            var seen = ReadDacl(held.Handle);
            Note("transaction view", $"original list {expected.Matches(seen)}, competing list {wanted.Matches(seen)}");
            Assert.True(expected.Matches(seen) || written && wanted.Matches(seen));
            CheckFile(held);
            Assert.True(TransactionLock.Check(transaction, held.Handle).Ok);
        }

        void CheckByName(DaclSnapshot expected)
        {
            using var probe = (Held)Item(folder, name, Use.Read);
            Assert.True(expected.Matches(ReadDacl(probe.Handle)));
            CheckFile(probe);
        }

        void CheckIdentity(ItemStamp seen)
        {
            Assert.True(initial.Id.IsSameAs(seen.Id) && !seen.Id.OnServer && PermissionPair.PlainFile(seen));
            Assert.True(Stamp(folder, Files).Id.Volume == seen.Id.Volume);
            Assert.Equal(initial.Created, seen.Created);
            Assert.Equal(initial.Modified, seen.Modified);
            Assert.Equal(data.LongLength, seen.Size);
        }

        void CheckFile(Held file)
        {
            CheckIdentity(Stamp(file, Files));
            Assert.True(Files.Streams(file, out var streams).Ok);
            Assert.Equal(new NamedStream(":bud:$DATA", bud.LongLength), Assert.Single(streams));
            var (main, error) = PastCache(file);
            var (named, other) = PastCache(file, ":bud:$DATA");
            Assert.Equal(0, error);
            Assert.Equal(0, other);
            Assert.Equal(data, main);
            Assert.Equal(bud, named);
        }
    }
}

using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    // Only the prepared file is renamed. No preliminary delete, second name for the old file or fallback.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F74_TheOriginalAndThePreparedFileThroughOneTransactionalRename(bool commit)
    {
        const string name = "elm.bin", temp = "elm.tmp";
        var directory = Box.Folder("replace");
        using var folder = HeldFolder(directory);
        var path = LocalName(folder, name);
        var prepared = LocalName(folder, temp);
        CheckNameControls(path);
        byte[] old = [1, 2, 3], oldBud = [23, 29], fresh = [5, 7, 11, 13], newBud = [31, 37, 41];
        NewStream(path, old);
        NewStream(path + ":bud", oldBud);
        NewStream(path + ":leaf", [83]);
        NewStream(prepared, fresh);
        NewStream(prepared + ":bud", newBud);
        var before = Check(name, false);
        var made = Check(temp, true);
        Assert.False(before.Id.MayBeSameAs(made.Id));

        WithTransaction(commit, transaction =>
        {
            using (var ready = InTransaction(prepared, transaction))
            {
                using (var original = InTransaction(path, transaction))
                {
                    Assert.Equal(before, Stamp(original, Files));
                    Assert.Equal(made, Stamp(ready, Files));
                    RejectWriters("old file open", path);
                    RejectWriters("prepared file open", prepared);
                    Assert.Equal(before, Stamp(original, Files));
                }
                RejectWriters("old file closed, before rename", path);
                Assert.Equal(made, Stamp(ready, Files));
                var result = WindowsFiles.Rename(ready.Handle, null, name, RenameMode.Replace);
                ExpectStatus("classic replacing rename", NtStatus.Success, result);
                Assert.Equal(NtStatus.Success, result);
                Assert.True(made.Id.IsSameAs(Stamp(ready, Files).Id));
            }
            RejectWriters("outside transaction, target", path);
            RejectWriters("outside transaction, temporary", prepared);
            ExpectNames("outside before ending", directory, name, temp);
        });

        if (commit)
        {
            ExpectNames("only replacement after commit", directory, name);
            Assert.True(made.Id.IsSameAs(Check(name, true).Id));
        }
        else
        {
            ExpectNames("both after rollback", directory, name, temp);
            Assert.Equal(before, Check(name, false));
            Assert.Equal(made, Check(temp, true));
        }

        ItemStamp Check(string leaf, bool replacement)
        {
            using var item = Item(folder, leaf, Use.Read);
            var stamp = Stamp(item, Files);
            Assert.True(stamp.Id.IsKnown && !stamp.Id.OnServer && stamp.Id.Volume == Stamp(folder, Files).Id.Volume);
            Assert.True(stamp is { IsFolder: false, ReparseTag: 0, Links: 1 });
            Assert.True(Files.Streams(item, out var streams).Ok);
            var bud = replacement ? newBud : oldBud;
            Assert.Equal(replacement ? 1 : 2, streams.Count);
            Assert.Contains(new NamedStream(":bud:$DATA", bud.LongLength), streams);
            Read("", replacement ? fresh : old);
            Read(":bud:$DATA", bud);
            if (!replacement)
            {
                Assert.Contains(new NamedStream(":leaf:$DATA", 1), streams);
                Read(":leaf:$DATA", [83]);
            }
            return stamp;

            void Read(string stream, byte[] expected)
            {
                var (bytes, error) = PastCache(item, stream);
                Assert.Equal(0, error);
                Assert.Equal(expected, bytes);
            }
        }
    }
}

using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F60_InspectAndKeepTheHeldDirectoryInItsParent(bool share)
    {
        var (local, seen) = Place(share);
        var parent = HeldFolder(seen);
        const string name = "oak", keep = "maple", busy = "cedar";
        var path = Path.Combine(local, name);
        var next = Path.Combine(local, keep);
        File.WriteAllText(Path.Combine(local, busy), "tree");
        byte[] late = [7, 12, 51];
        Assert.True(Files.CreateFolder(parent, name, out var created).Ok);
        using (created)
        {
            Check(created!, "created", false);
        }
        using (var held = Item(parent, name, Use.ChangeFolder))
        {
            Assert.True(Files.Stamp(held, out var before).Ok && before!.Id.IsKnown);
            Check(held, "opened", false);
            var child = Path.Combine(path, ".leaf");
            File.WriteAllText(child, "acorn");
            Check(held, "one child", true);
            File.Delete(child);
            Check(held, "empty again", false);
            var collision = Files.Rename(held, null, busy);
            Expect("taken name", "refused", $"{collision.Kind}, error {collision.Code}", !collision.Ok);
            Assert.Equal("tree", File.ReadAllText(Path.Combine(local, busy)));

            using (var writer = new FileStream(path + ":seed", FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                writer.Write(late);
            File.WriteAllText(child, "tree");
            var rename = Files.Rename(held, null, keep);
            Expect("same parent rename", "renamed", $"{rename.Kind}, error {rename.Code}", rename.Ok);
            Assert.True(rename.Ok);
            Assert.True(Files.Stamp(held, out var after).Ok && after!.Id.IsSameAs(before!.Id));
            ExpectNames("retained names", local, keep, busy);
            using (var located = Item(parent, keep, Use.Look))
                Assert.True(Files.Stamp(located, out var found).Ok && found!.Id.IsSameAs(before!.Id));
            using (var reader = new FileStream(next + ":seed", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var bytes = new byte[late.Length];
                reader.ReadExactly(bytes);
                Assert.Equal(-1, reader.ReadByte());
                Assert.Equal(late, bytes);
            }
            Assert.Equal("tree", File.ReadAllText(Path.Combine(next, ".leaf")));
            var restored = Files.Rename(held, null, name);
            Expect("same parent restoration", "restored", $"{restored.Kind}, error {restored.Code}", restored.Ok);
        }
        ExpectNames("restored names", local, name, busy);
        Assert.Equal(late, File.ReadAllBytes(path + ":seed"));
        Assert.Equal("tree", File.ReadAllText(Path.Combine(path, ".leaf")));

        void Check(IHeld held, string stage, bool hasChildren)
        {
            using var list = Item(parent, name, Use.ListFolder);
            Assert.True(Files.Stamp(held, out var original).Ok && Files.Stamp(list, out var current).Ok
                && original!.Id.IsSameAs(current!.Id));
            var expected = hasChildren ? FsKind.NotEmpty : FsKind.None;
            for (var pass = 0; pass < 2; pass++)
            {
                var result = Files.CheckEmpty(list);
                Expect($"{stage}, pass {pass + 1}", expected.ToString(), $"{result.Kind}, error {result.Code}", result.Kind == expected);
            }
        }
    }
}

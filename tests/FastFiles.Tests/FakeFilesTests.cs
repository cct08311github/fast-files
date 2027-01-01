using System.Buffers.Binary;
using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>Sharing, names and access checks on the in-memory disk used by operation tests.</summary>
public sealed class FakeFilesTests : IDisposable
{
    private const string Root = @"C:\";
    private readonly FakeFiles _disk = new();

    public void Dispose() => Assert.Equal(0, _disk.OpenHandles);

    private IHeld Open(FakeFiles.Node node, Use use)
    {
        Assert.True(_disk.HoldFolder(node.Parent!.Path, out var folder).Ok);
        using (folder)
        {
            Assert.True(_disk.Open(folder!, node.Name, use, out var held).Ok);
            return held!;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileCanReplaceAnOrdinaryFileButNeverAFolder(bool posix)
    {
        var folder = _disk.AddFolder(Root, "old");
        var child = _disk.AddFile(folder.Path, "child", "keep");
        var temporary = _disk.AddFile(Root, "~ff-copy", "new");
        var originalName = temporary.Path;
        var before = _disk.Snapshot();
        using var copy = Open(temporary, Use.Finish);
        Assert.Equal(FsKind.AccessDenied, _disk.Replace(copy, folder.Name, posix).Kind);
        Assert.Equal([ChangePoint.Replace], _disk.Changes);
        Assert.Equal(before, _disk.Snapshot());
        Assert.Same(folder, _disk.Find(folder.Path));
        Assert.Same(child, _disk.Find(child.Path));
        Assert.Same(temporary, _disk.Find(originalName));

        var file = _disk.AddFile(Root, "other", "old");
        Assert.True(_disk.Replace(copy, file.Name, posix).Ok);
        Assert.Equal(posix, _disk.PosixRename);
        Assert.Same(temporary, _disk.Find(file.Path));
        Assert.Null(_disk.Find(originalName));
        Assert.Same(child, _disk.Find(child.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyThePendingNameGoesWhenTheLastHandleCloses(bool throughOtherName)
    {
        var original = _disk.AddFile(Root, "first", "keep");
        var link = _disk.HardLink(Root, "second", original);
        Assert.True(_disk.HoldFolder(Root, out var folder).Ok);
        using (folder)
        {
            var reader = Open(throughOtherName ? link : original, Use.ReadShared);
            using (reader)
            {
                using (var removing = Open(original, Use.ChangeFile)) Assert.True(_disk.Delete(removing).Ok);
                Assert.Equal(NamePresence.DeletePending, _disk.Presence(folder!, original.Name, out _));
                Assert.Equal(NamePresence.Present, _disk.Presence(folder!, link.Name, out _));
                Assert.Equal(2u, link.Links);
            }
            reader.Dispose(); // Closing it twice must not remove another link.
            Assert.Equal(NamePresence.Absent, _disk.Presence(folder!, original.Name, out _));
            Assert.Same(link, _disk.Find(link.Path));
            Assert.Equal(1u, link.Links);
            Assert.Equal("keep", _disk.Text(link));
        }
    }

    [Fact]
    public void AWritableViewBlocksExclusiveReadsOfTheMainStreamUnderBothNames()
    {
        var file = _disk.AddFile(Root, "first");
        var link = _disk.HardLink(Root, "second", file);
        file.Streams[":extra:$DATA"] = [1];
        _disk.WritableViews.Add(file.Body);
        using var shared = Open(file, Use.ReadShared);
        var error = _disk.Reopen(shared, Use.Read, out var held);
        using (held)
        {
            Assert.Equal(FsKind.InUse, error.Kind);
            Assert.Null(held);
        }
        using var other = Open(link, Use.Look);
        error = _disk.OpenContent(other, "", false, true, out var reading);
        using (reading)
        {
            Assert.Equal(FsKind.InUse, error.Kind);
            Assert.Null(reading);
        }
        Assert.True(_disk.OpenContent(other, ":extra:$DATA", false, true, out var named).Ok);
        named!.Dispose();
        _disk.WritableViews.Remove(file.Body);
        using var now = Open(link, Use.Read);
        Assert.True(now.KeepsWritersOut);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AShareRefusingPermissionChangesDoesNotMakeACopyPrivate(bool protect)
    {
        _disk.MakeServer();
        var file = _disk.AddFile(Root, "~ff-copy");
        file.Protected = protect;
        using var copy = Open(file, Use.Finish);
        var before = file.Access;
        var changed = file.Changed;
        _disk.RefusePermissionChange = true;
        Assert.Equal(FsKind.AccessDenied, _disk.MakePrivate(copy).Kind);
        Assert.Same(before, file.Access);
        Assert.Equal(protect, file.Protected);
        Assert.Equal(changed, file.Changed);
        _disk.RefusePermissionChange = false;
        Assert.True(_disk.MakePrivate(copy).Ok);
        Assert.True(_disk.ReadExactAccess(copy, out var actual).Ok);
        Assert.True(FileDacl.OwnerOnly.Matches(actual));
    }

    [Theory]
    [InlineData(9, 5, 224)]
    [InlineData(11, 4, 260)]
    [InlineData(255, 1, 5128)]
    [InlineData(3275, 2, 65532)]
    [InlineData(0, 61, 268)] // Synthetic bytes wider than a real SID to exercise both bytes of the ACE length.
    public void ExactAccessKeepsTheFullLengthAndCount(int ordinary, byte subAuthorities, int length)
    {
        var file = _disk.AddFile(Root, "file");
        var entries = Enumerable.Repeat(new Ace(false, 0, 1, FakeFiles.World), ordinary).ToList();
        var sid = new byte[8 + 4 * subAuthorities];
        sid[0] = 1;
        sid[1] = subAuthorities;
        sid[7] = 5;
        entries.Add(new Ace(true, 0, 0x11223344, Convert.ToHexString(sid)));
        file.Access = new AccessList(FakeFiles.Owner, entries);
        using var held = Open(file, Use.Read);
        Assert.True(_disk.ReadExactAccess(held, out var acl).Ok);
        Assert.NotNull(acl);
        Assert.Equal(length, acl.Bytes.Length);
        Assert.Equal(length, BinaryPrimitives.ReadUInt16LittleEndian(acl.Bytes[2..]));
        Assert.Equal(entries.Count, BinaryPrimitives.ReadUInt16LittleEndian(acl.Bytes[4..]));
        var last = acl.Bytes[(8 + ordinary * 20)..];
        Assert.Equal(8 + sid.Length, BinaryPrimitives.ReadUInt16LittleEndian(last[2..]));
        Assert.Equal(0x11223344u, BinaryPrimitives.ReadUInt32LittleEndian(last[4..]));
        Assert.Equal(sid, last[8..].ToArray());
    }

    [Fact]
    public void AnOversizedAccessListIsRefusedWithoutReturningAPrefix()
    {
        var file = _disk.AddFile(Root, "file");
        var entries = Enumerable.Repeat(new Ace(false, 0, 1, FakeFiles.World), 3277).ToArray();
        file.Access = new AccessList(FakeFiles.Owner, entries);
        using var held = Open(file, Use.Read);
        Assert.Equal(FsKind.Other, _disk.ReadExactAccess(held, out var acl).Kind);
        Assert.Null(acl);
    }
}

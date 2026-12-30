using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class PermissionMatchTests
{
    // A deny and an inherited allow, both for the well-known World SID.
    private static byte[] List() =>
    [
        2, 0, 48, 0, 2, 0, 0, 0,
        1, 0, 20, 0, 2, 0, 0, 0, 1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0,
        0, 16, 20, 0, 1, 0, 0, 0, 1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0,
    ];

    [Fact]
    public void KeepEachEntryInOrderAndTheProtectionBit()
    {
        var data = List();
        var expected = FileDacl.Read(data, 4);
        Assert.NotNull(expected);
        Assert.False(expected.Matches(null));
        Assert.False(expected.Matches(FileDacl.Read(data, 0x1004)));
        Assert.False(expected.Matches(FileDacl.Read([.. data[..8], .. data[28..], .. data[8..28]], 4)));
        for (var i = 8; i < data.Length; i++)
        {
            data[i] ^= 1;
            Assert.False(expected.Matches(FileDacl.Read(data, 4)));
            data[i] ^= 1;
        }
        Assert.True(expected.Matches(FileDacl.Read(data, 4)));
        byte[] spare = [.. data, 1, 2, 3, 4];
        spare[2] += 4;
        Assert.True(expected.Matches(FileDacl.Read(spare, 4)));
    }

    [Fact]
    public void AnEmptyListIsDistinctFromNoListAndAllTruncationsAreRefused()
    {
        byte[] empty = [2, 0, 8, 0, 0, 0, 0, 0];
        Assert.NotNull(FileDacl.Read(empty, 4));
        Assert.Null(FileDacl.Read(empty, 0x1000));
        var data = List();
        for (var n = 0; n < data.Length; n++) Assert.Null(FileDacl.Read(data.AsSpan(0, n), 4));
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(2, 52)]
    [InlineData(4, 3)]
    [InlineData(8, 255)]
    [InlineData(10, 0)]
    [InlineData(10, 19)]
    [InlineData(30, 24)]
    public void InvalidOrUnknownListsAreRefused(int offset, byte value)
    {
        var data = List();
        data[offset] = value;
        Assert.Null(FileDacl.Read(data, 4));
    }

    [Fact]
    public void OnlyTwoDifferentKnownPlainFilesOnTheSameVolumeAndRouteQualify()
    {
        var old = new ItemStamp(new(1, 1), 1, 2, 3, FileAttributes.Archive, 0, 1);
        var made = old with { Id = new(1, 2) };
        Assert.True(PermissionPair.CanMatch(old, made));
        Assert.True(PermissionPair.CanMatch(made, old));
        Assert.False(PermissionPair.CanMatch(old, old));
        Assert.False(PermissionPair.CanMatch(old with { Attributes = FileAttributes.ReadOnly }, made));
        ItemStamp?[] refused =
        [
            null, made with { Id = new(0, 2) }, made with { Id = new(2, 2) },
            made with { Id = new(1, 2) { OnServer = true } }, made with { Links = 0 }, made with { Links = 2 },
            made with { ReparseTag = 0xA000_000C }, made with { Attributes = FileAttributes.ReparsePoint },
            made with { Attributes = FileAttributes.Directory }, made with { Attributes = FileAttributes.Encrypted },
            made with { Attributes = FileAttributes.Device }, made with { Attributes = FileAttributes.Offline },
        ];
        // Without a whole id, the handles that the caller holds are what tells the two apart.
        foreach (var unknown in new FileIdentity[] { new(1, 0), new(1, UInt128.MaxValue) })
            Assert.True(PermissionPair.CanMatch(old, made with { Id = unknown }));
        foreach (var item in refused)
        {
            Assert.False(PermissionPair.CanMatch(old, item));
            Assert.False(PermissionPair.CanMatch(item, old));
        }
    }

    [Theory]
    [InlineData(0x0004_0000)]
    [InlineData(0x0040_0000)]
    public void NeitherFileMayNeedRecall(int bit)
    {
        var old = new ItemStamp(new(1, 1), 1, 2, 3, FileAttributes.Archive, 0, 1);
        var online = old with { Id = new(1, 2), Attributes = FileAttributes.Archive | (FileAttributes)bit };
        Assert.False(PermissionPair.CanMatch(old, online));
        Assert.False(PermissionPair.CanMatch(online, old));
    }

    [Fact]
    public void AReadForMoveRequiresAFreshGuardedOpen()
    {
        var disk = new FakeFiles();
        var source = disk.AddFile(@"C:\", "source.bin");
        Assert.True(disk.HoldFolder(@"C:\", out var folder).Ok);
        using (folder)
        {
            Assert.True(disk.Open(folder!, source.Name, Use.Look, out var seen).Ok);
            using (seen)
            {
                var error = disk.Reopen(seen!, Use.ReadForMove, out var guard);
                using (guard)
                {
                    Assert.Equal(FsKind.Other, error.Kind);
                    Assert.Null(guard);
                }
            }
        }
        Assert.Equal(0, disk.OpenHandles);
    }

    private sealed class Pair : IDisposable
    {
        public readonly FakeFiles Disk = new();
        public readonly FakeFiles.Node Old, Made;
        public readonly IHeld Guard, Temp;

        public Pair()
        {
            Old = Disk.AddFile(@"C:\", "old");
            Made = Disk.AddFile(@"C:\", "copy");
            Old.Access = new AccessList("original", [new Ace(true, 0, 2, FakeFiles.World), new Ace(false, 16, 1, FakeFiles.World)]);
            Made.Access = new AccessList("temporary", [.. Old.Access.Aces.Reverse()]);
            Assert.True(Disk.HoldFolder(@"C:\", out var folder).Ok);
            using (folder)
            {
                Assert.True(Disk.Open(folder!, Old.Name, Use.ReadForMove, out var guard).Ok);
                Assert.True(Disk.Open(folder!, Made.Name, Use.Finish, out var temp).Ok);
                Guard = guard!;
                Temp = temp!;
            }
        }

        public FsError Match(bool apply) => Disk.MatchPermissions(Guard, Temp, apply);

        public void Dispose()
        {
            Guard.Dispose();
            Temp.Dispose();
            Assert.Equal(0, Disk.OpenHandles);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChangeKeepsTheOwnerAndNeverChangesTheGuard(bool onlyProtection)
    {
        using var pair = new Pair();
        var wanted = pair.Old.Access!;
        if (onlyProtection)
        {
            pair.Old.Protected = true;
            pair.Made.Access = new AccessList("temporary", [.. wanted.Aces]);
        }
        var initial = pair.Made.Access;
        var changed = pair.Made.Changed;
        pair.Disk.RefusePermissionChange = true;
        Assert.False(pair.Match(false).Ok);
        Assert.Equal(FsKind.AccessDenied, pair.Match(true).Kind);
        Assert.Same(initial, pair.Made.Access);
        Assert.Equal(changed, pair.Made.Changed);
        Assert.False(pair.Made.Protected);
        pair.Disk.RefusePermissionChange = false;
        Assert.True(pair.Match(true).Ok);
        Assert.Same(wanted, pair.Old.Access);
        Assert.Equal("temporary", pair.Made.Access!.Owner);
        Assert.Equal(wanted.Aces, pair.Made.Access.Aces);
        Assert.Equal(onlyProtection, pair.Made.Protected);
        Assert.Equal(onlyProtection, pair.Old.Protected);
        pair.Disk.RefusePermissionChange = true;
        Assert.True(pair.Match(true).Ok);
        Assert.True(pair.Match(false).Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnreadablePermissionsOrLostHandlesOnEitherSideStopTheChange(bool original)
    {
        using var pair = new Pair();
        var node = original ? pair.Old : pair.Made;
        var initial = node.Access;
        node.Access = null;
        Assert.False(pair.Match(false).Ok);
        Assert.False(pair.Match(true).Ok);
        Assert.Null(node.Access);
        node.Access = initial;
        (original ? pair.Guard : pair.Temp).Dispose();
        Assert.False(pair.Match(true).Ok);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AChangeOnEitherSideAfterWritingInvalidatesTheResult(bool original)
    {
        using var pair = new Pair();
        var node = original ? pair.Old : pair.Made;
        pair.Disk.AfterPermissionChange = () => node.Protected = !node.Protected;
        Assert.False(pair.Match(true).Ok);
        Assert.False(pair.Match(false).Ok);
    }

    [Fact]
    public void AnUncertainAnswerIsNotSuccessEvenWhenTheCopyChanged()
    {
        using var pair = new Pair();
        var files = new Faulty(pair.Disk, new MemoryJournal(), 1, Fault.LostAfter);
        Assert.Equal(FsKind.ConnectionLost, files.MatchPermissions(pair.Guard, pair.Temp, true).Kind);
        Assert.True(pair.Match(false).Ok);
        Assert.False(pair.Disk.MatchPermissions(pair.Temp, pair.Guard, true).Ok);
    }
}

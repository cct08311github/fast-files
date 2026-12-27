using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

public sealed class DropOperationTests
{
    private static readonly ItemStamp First = new(new FileIdentity(2, 4), 9, 10, 11, FileAttributes.Archive, 0, 1) { Created = 8 };
    private static readonly ItemStamp Second = First with { Id = new(2, 5) };

    [Fact]
    public void CompareInTheOrderOfferedAndRequireAllFiles()
    {
        ItemStamp[] set = [First, Second];
        Assert.True(DropInspection.SameFiles(set, [First with { }, Second with { }]));
        Assert.False(DropInspection.SameFiles(set, [Second, First]));
        Assert.False(DropInspection.SameFiles(set, [First]));
        Assert.False(DropInspection.SameFiles([Second], set));
        Assert.False(DropInspection.SameFiles([], []));
        Assert.False(DropInspection.SameFiles([First, First], [First, First]));
        var limit = Enumerable.Range(1, DropInspection.HandleLimit + 1)
            .Select(i => First with { Id = new(2, (uint)i) }).ToArray();
        Assert.True(DropInspection.SameFiles(limit.AsSpan(1), limit.AsSpan(1)));
        Assert.False(DropInspection.SameFiles(limit, limit));
    }

    [Theory]
    [InlineData("volume")]
    [InlineData("file")]
    [InlineData("server")]
    [InlineData("size")]
    [InlineData("modified")]
    [InlineData("changed")]
    [InlineData("created")]
    [InlineData("flags")]
    [InlineData("tag")]
    [InlineData("links")]
    public void EvenOneChangedFieldInTheLastItemRejectsBothDirections(string field)
    {
        var altered = field switch
        {
            "volume" => Second with { Id = new(3, 5) },
            "file" => Second with { Id = new(2, 6) },
            "server" => Second with { Id = Second.Id with { OnServer = true } },
            "size" => Second with { Size = 10 },
            "modified" => Second with { Modified = 11 },
            "changed" => Second with { Changed = 12 },
            "created" => Second with { Created = 9 },
            "flags" => Second with { Attributes = Second.Attributes | FileAttributes.Hidden },
            "tag" => Second with { ReparseTag = 1 },
            "links" => Second with { Links = 2 },
            _ => throw new ArgumentException(nameof(field)),
        };
        Assert.False(DropInspection.SameFiles([First, Second], [First, altered]));
        Assert.False(DropInspection.SameFiles([First, altered], [First, Second]));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(0, 4, false)]
    [InlineData(2, 0, false)]
    [InlineData(2, 4, true)]
    public void TwoUnusableIdentitiesNeverCorroborateEachOther(uint volume, uint file, bool server)
    {
        var stamp = First with { Id = new FileIdentity(volume, file) { OnServer = server } };
        Assert.False(DropInspection.SameFiles([stamp], [stamp with { }]));
    }

    [Fact]
    public void ATaskCannotEscapeItsGuards()
    {
        Assert.Throws<ArgumentException>(() =>
        {
            _ = DropInspection.WithFiles<Task>(null, null, null, default, static (_, _, _) => Task.CompletedTask, out _);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            _ = DropInspection.WithFiles<object>(null, null, null, default, static (_, _, _) => Task.CompletedTask, out _);
        });
    }

    [Fact]
    public void UntrustedNamesCannotActivateAnotherFileSystem()
    {
        var disk = new FakeFiles();
        disk.AddFolder(@"C:\", "plants");
        disk.AddFolder(@"C:\", "trees");
        disk.AddFile(@"C:\plants", "oak.bin", "leaf");
        var before = disk.Snapshot();
        var journal = new MemoryJournal();
        var counted = new Faulty(disk, journal);
        var engine = new FileOperations(counted, counted);
        var bytes = ExplorerDropTests.Files(@"C:\plants\oak.bin");
        Assert.NotNull(ExplorerDrop.Read(bytes));
        Assert.Null(engine.PrepareDrop(bytes, @"C:\trees", default));
        Assert.Throws<OperationCanceledException>(() => engine.PrepareDrop(bytes, @"C:\trees", new CancellationToken(true)));
        var remote = ExplorerDropTests.Files(@"\\host\share\etc.bin");
        Assert.Null(ExplorerDrop.Read(remote));
        Assert.Null(engine.PrepareDrop(remote, @"C:\trees", default));
        var local = ExplorerDrop.Read(bytes);
        Assert.True(DropInspection.CanInspect(local, @"C:\trees", default));
        Assert.False(DropInspection.CanInspect(local, @"\\host\share", default));
        Assert.Equal(0, counted.Calls);
        Assert.Empty(journal.Records);
        Assert.Equal(before, disk.Snapshot());
        var request = new OperationRequest(OperationKind.Copy, disk.Choose(@"C:\plants", "oak.bin"), @"C:\trees", null);
        var plan = engine.PrepareInteractive(request, default);
        Assert.True(counted.Calls > 0);
        Assert.Null(plan.Request.Items!.Drop);
        Assert.Equal(Reason.None, Assert.Single(plan.Items).Refused);
        Assert.NotNull(PasteTicket.Begin(OperationKind.Copy, request.Items, 1, 1));
    }
}

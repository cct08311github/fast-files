using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

public sealed class SandboxTests
{
    [Fact]
    public void EachTestHasItsOwnFolderBesideTheTestAssembly()
    {
        using var first = Sandbox.Create();
        using var second = Sandbox.Create();
        foreach (var test in new[] { first, second })
        {
            Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), Path.GetDirectoryName(test.Root));
            Assert.True(File.Exists(Path.Combine(test.Root, Sandbox.Marker)));
        }
        Assert.NotEqual(first.Root, second.Root);
    }

    [Fact]
    public void CleaningUpRefusesAFolderWithoutTheMarker()
    {
        using var box = Sandbox.Create();
        var other = box.Folder("other");
        var file = box.File(other, "keep.txt");
        Assert.Throws<InvalidOperationException>(() => Sandbox.Remove(other));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void CleaningUpRemovesALinkAndNotWhatItPointsTo()
    {
        using var outside = Sandbox.Create();
        var file = outside.File(outside.Folder("target"), "keep.txt");
        var box = Sandbox.Create();
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(box.Root, "folder link"), Path.Combine(outside.Root, "target"));
            File.CreateSymbolicLink(Path.Combine(box.Folder("sub"), "file link"), file);
        }
        catch (IOException) { Assert.Skip("This account may not create links."); }
        finally { box.Dispose(); }
        Assert.False(Directory.Exists(box.Root));
        Assert.True(File.Exists(file));
    }
}

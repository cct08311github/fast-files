using FastFiles.Core;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests;

public sealed class RecycleInspectionTests
{
    private const string Root = @"\\?\Volume{2ddecfe7-1a1c-419f-8c17-01a7e8818dff}\";

    [Theory]
    [InlineData("")]
    [InlineData("葉")]
    [InlineData(@"grove\seed🌱.bin")]
    public void Only_the_GUID_root_is_used_for_the_drive_query(string rest)
    {
        Assert.True(FixedDirectory.VolumeRoot(Root + rest, out var root, out var id));
        Assert.Equal(Root, root);
        Assert.Equal(new Guid("2ddecfe7-1a1c-419f-8c17-01a7e8818dff"), id);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"\\?\D:\grove")]
    [InlineData(@"\\?\UNC\grove\file")]
    [InlineData(@"\Device\HarddiskVolume9\grove")]
    [InlineData(@"\\.\Volume{2ddecfe7-1a1c-419f-8c17-01a7e8818dff}\")]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\")]
    [InlineData(@"\\?\Volume{+ddecfe7-1a1c-419f-8c17-01a7e8818dff}\")]
    [InlineData(@"\\?\Volume{0xdecfe7-1a1c-419f-8c17-01a7e8818dff}\")]
    [InlineData(@"\\?\Volume{2ddecfe7-1a1c-419f-8c17-01a7e8818dff}")]
    [InlineData(@"\\?\Volume{2ddecfe7-1a1c-419f-8c17-01a7e8818dff}/grove")]
    [InlineData(@"\\?\Volume{2ddecfe7-1a1c-419f-8c17-01a7e8818dfg}\grove")]
    public void An_unknown_or_incomplete_volume_has_no_usable_root(string path)
    {
        Assert.False(FixedDirectory.VolumeRoot(path, out var root, out var id));
        Assert.Empty(root);
        Assert.Equal(Guid.Empty, id);
    }

    [Theory]
    [InlineData(2, 0, 0, 0, false)]
    [InlineData(0, 4, 4, 0, false)]
    [InlineData(0, 4, 4, 1, true)]
    [InlineData(0, 4, 4, 2, null)]
    [InlineData(0, 4, 3, 0, null)]
    [InlineData(0, 4, 8, 0, null)]
    [InlineData(0, 3, 4, 0, null)]
    [InlineData(0, 1, 4, 0, null)]
    [InlineData(0, 11, 4, 0, null)]
    [InlineData(3, 4, 4, 0, null)]
    [InlineData(5, 4, 4, 0, null)]
    [InlineData(234, 4, 4, 0, null)]
    [InlineData(1630, 4, 4, 0, null)]
    public void Only_a_missing_value_or_an_explicit_DWORD_zero_clears_the_policy_veto(
        int status, int type, int length, int value, bool? expected) =>
        Assert.Equal(expected, RecycleInspection.Policy(status, (uint)type, (uint)length, (uint)value));

    [Theory]
    [InlineData(1, 4, 0, false)]
    [InlineData(1, 4, 1, true)]
    [InlineData(1, 4, 2, true)]
    [InlineData(1, 4, -1, true)]
    [InlineData(0, 4, 0, null)]
    [InlineData(1, 0, 0, null)]
    [InlineData(1, 3, 0, null)]
    [InlineData(1, 8, 0, null)]
    public void Require_an_explicit_elevation_answer(int success, int length, int flag, bool? expected) =>
        Assert.Equal(expected, RecycleInspection.Elevation(success, length, flag));

    [Fact]
    public void A_cancelled_inspection_returns_no_candidate_or_snapshot()
    {
        // A file that is there, so that nothing but the cancellation can be the reason.
        using var box = Facts.Sandbox.Create();
        var folder = box.Folder("grove");
        box.File(folder, "leaf.bin");
        var listing = FolderReader.Read(folder, default, null, TestContext.Current.CancellationToken);
        Assert.True(listing.Complete);
        if (OperatingSystem.IsWindows())
        {
            // An elevated runner gets no candidate by design, so only the snapshot is checked.
            RecycleInspection.Inspect(listing, [0], out var seen, TestContext.Current.CancellationToken);
            Assert.NotNull(seen);
        }
        Assert.Null(RecycleInspection.Inspect(listing, [0], out var evidence, new CancellationToken(canceled: true)));
        Assert.Null(evidence);
    }
}

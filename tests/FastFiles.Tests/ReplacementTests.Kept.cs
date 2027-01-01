using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

// What the new file must be like: private while it is written, and then as the old file was.
public sealed partial class ReplacementTests
{
    private static readonly AccessList Private = new(FakeFiles.Owner,
        [new Ace(false, 0, 0x001F_01FF, FakeFiles.OwnerRights)]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTemporaryFileIsPrivateFromBeforeItsFirstByte(bool moving)
    {
        var seen = new List<(bool Protected, string List)>();
        _disk.WhileCopying = () =>
        {
            var temp = Assert.Single(_disk.Find(_to)!.Children, n => n.Name == _journal.Records[^1].TempName);
            seen.Add((temp.Protected, string.Join(";", temp.Access!.Aces)));
        };
        var files = new Faulty(_disk, _journal);
        var result = Run(Plan(moving), engine: new FileOperations(files, files));
        Assert.Equal(Outcome.Done, result.Outcome);
        Assert.Equal((true, string.Join(";", Private.Aces)), Assert.Single(seen));
        // Made private while the first callback runs, before anything is read into the file.
        var first = files.Names.IndexOf("MakePrivate");
        Assert.Equal(files.Names.IndexOf("Copy started") + 1, first);
        Assert.True(first < files.Names.IndexOf("Copy progress"));
        var placed = _disk.Find(_final)!;
        Assert.True(placed.Protected);
        Assert.Equal(_old.Access!.Aces, placed.Access!.Aces);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFileThatCannotBeMadePrivateIsNeverWritten(bool moving)
    {
        _disk.PrivateFails = new FsError(FsKind.AccessDenied, 5);
        var written = false;
        _disk.WhileCopying = () => written = true;
        var result = Run(Plan(moving));
        Assert.Equal((Outcome.Refused, Reason.CannotKeepPermissions, 5), (result.Outcome, result.Reason, result.WindowsError));
        Assert.False(written);
        CheckTemporaryCopy(result, JournalStep.Intended, empty: true);
        Assert.Equal(2, _disk.Find(_to)!.Children.Count);
        Assert.Empty(_disk.Changes);
        Originals();
    }

    // A share with only the right to change refuses a new list, and a server may not honour the one for the owner.
    // Either way the copy goes on only when it already has the list of the file that it will replace.
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void WhereThePrivateListIsDeniedOnlyACopyWithTheSameListIsWritten(bool moving, bool ignored, bool same)
    {
        if (same)
        {
            _old.Access = FakeFiles.Everyone(
                AccessList.ObjectInherit | AccessList.ContainerInherit | AccessList.Inherited);
            _old.Protected = false;
        }
        if (ignored) _disk.IgnoresOwnerRights = true;
        else _disk.PrivateFails = new FsError(FsKind.AccessDenied, 5);
        var written = false;
        _disk.WhileCopying = () => written = true;
        var result = Run(Plan(moving));
        Assert.Equal(same, written);
        if (same)
        {
            Assert.Null(result.TempLeft);
            Assert.Single(_disk.Find(_to)!.Children);
            Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
            Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
            return;
        }
        Assert.Equal((Outcome.Refused, Reason.CannotKeepPermissions), (result.Outcome, result.Reason));
        CheckTemporaryCopy(result, JournalStep.Intended, empty: true);
        Assert.Equal(2, _disk.Find(_to)!.Children.Count);
        Originals();
    }

    // Only a denial may be passed over.
    [Fact]
    public void AnotherFailureToMakeTheCopyPrivateRefusesAlsoWhenTheListsAreTheSame()
    {
        _old.Access = FakeFiles.Everyone(
            AccessList.ObjectInherit | AccessList.ContainerInherit | AccessList.Inherited);
        _old.Protected = false;
        _disk.PrivateFails = new FsError(FsKind.Other, 1);
        var result = Run(Plan());
        Assert.Equal((Outcome.Refused, Reason.CannotKeepPermissions), (result.Outcome, result.Reason));
        CheckTemporaryCopy(result, JournalStep.Intended, empty: true);
        Assert.Equal(2, _disk.Find(_to)!.Children.Count);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Same(_old, _disk.Find(_final));
        Assert.Equal("spring", _disk.Text(_source));
        Assert.Equal("winter", _disk.Text(_old));
        Assert.Equal(new byte[] { 2, 3, 5 }, _source.Streams[Bud]);
        Assert.Equal(new byte[] { 7, 11 }, _old.Streams[Previous]);
        Assert.Empty(_disk.Changes);
    }

    [Theory]
    [InlineData("target", false)]
    [InlineData("target", true)]
    [InlineData("source", false)]
    [InlineData("source", true)]
    public void WhetherAVolumeKeepsListsMustStillBeWhatItWasAtTheQuestion(string side, bool before)
    {
        var volume = side == "target" ? _old.Volume : _source.Volume;
        volume.KeepsPermissions = before;
        var plan = Plan();
        volume.KeepsPermissions = !before;
        var result = Run(plan);
        Assert.Equal((Outcome.Refused, Reason.CannotKeepPermissions), (result.Outcome, result.Reason));
        Assert.Null(result.TempLeft);
        Assert.Empty(_journal.Records);
        Assert.Empty(_disk.Changes);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Same(_old, _disk.Find(_final));
    }

    // Protection is not part of the lines that are compared elsewhere.
    [Theory]
    [InlineData(false, "after the rename")]
    [InlineData(true, "after the rename")]
    [InlineData(true, "before the delete")]
    public void AnAccessListThatDiffersAfterTheRenameIsUnknownAndKeepsTheSource(bool moving, string when)
    {
        _disk.AtChange = at =>
        {
            if (at == ChangePoint.Replaced && when == "after the rename") _disk.Find(_final)!.Protected = false;
            return default;
        };
        var result = Run(Plan(moving), progress: p =>
        {
            if (p.Phase == OperationPhase.RemovingSource && when == "before the delete")
                _disk.Find(_final)!.Protected = false;
        });
        Assert.Equal((Outcome.Unknown, Reason.CannotKeepPermissions), (result.Outcome, result.Reason));
        Assert.DoesNotContain(ChangePoint.Delete, _disk.Changes);
        Assert.Same(_source, _disk.Find(Start));
        Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACreationTimeThatTheNameBroughtWithItIsSetBack(bool moving)
    {
        _disk.Tunnelled = _old.Created;
        var result = Run(Plan(moving));
        Assert.Equal((Outcome.Done, Reason.None), (result.Outcome, result.Reason));
        var placed = _disk.Find(_final)!;
        Assert.NotEqual(_old.Created, placed.Created);
        if (moving) Assert.Equal(_source.Created, placed.Created);
        Assert.Equal(_source.Modified, placed.Modified);
    }

    // An overwrite keeps the list of the old file, so what is set on the source is not asked about.
    [Fact]
    public void AnOwnLineOnTheSourceDoesNotGetInTheWayOfAnOverwrite()
    {
        _source.Access = FakeFiles.Everyone(0);
        var plan = Plan();
        Assert.Contains(new Warning(WarningKind.LosesPermissions, 0), plan.Warnings);
        Assert.Equal(Outcome.Done, Run(plan).Outcome);
        Assert.Equal(_old.Access!.Aces, _disk.Find(_final)!.Access!.Aces);
    }

    [Theory]
    [InlineData(3, Outcome.Done)]
    [InlineData(int.MaxValue, Outcome.Unknown)]
    public void TheFinishedCopyIsOpenedAgainWhileAScannerHasIt(int busy, Outcome outcome)
    {
        var files = new Faulty(_disk, _journal);
        var renamed = false;
        var (asked, waits) = (0, 0);
        _disk.AtChange = at =>
        {
            renamed |= at == ChangePoint.Replaced;
            return default;
        };
        files.Busy = name => renamed && name == "Open Read" && ++asked <= busy;
        var engine = new FileOperations(files, files) { Pause = _ => waits++ };
        var result = Run(Plan(moving: false), engine: engine);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(outcome == Outcome.Done ? 3 : 19, waits);
        Assert.Equal(_source.Data, _disk.Find(_final)!.Data);
    }
}

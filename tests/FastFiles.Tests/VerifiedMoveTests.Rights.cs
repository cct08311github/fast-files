using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

// What a move to another volume under a new name does not take with it, and what it tells.
public sealed partial class VerifiedMoveTests
{
    private const AccessList? Unread = null;

    private static AccessList? Rights(string kind) => kind switch
    {
        "inherited" => FakeFiles.Everyone(AccessList.Inherited),
        "own line" => FakeFiles.Everyone(0),
        "own among inherited" => new(FakeFiles.Owner,
            [.. FakeFiles.Everyone(0, 1).Aces, .. FakeFiles.Everyone(AccessList.Inherited).Aces]),
        "no line" => new(FakeFiles.Owner, []),
        _ => Unread,
    };

    [Theory]
    [InlineData("inherited", false)]
    [InlineData("own line", true)]
    [InlineData("own among inherited", true)]
    [InlineData("no line", true)]
    [InlineData("unreadable", true)]
    [InlineData("volume without lists", false)]
    public void AListOfTheFileItselfIsAskedAboutBeforeItIsLost(string kind, bool asked)
    {
        if (kind == "volume without lists") _original.Volume.KeepsPermissions = false;
        _original.Access = Rights(kind);
        var plan = Plan();
        Assert.Equal(asked ? [new Warning(WarningKind.LosesPermissions, 0)] : [], plan.Warnings);
        if (asked)
        {
            var refused = Assert.Single(new FileOperations(_disk, _journal).Execute(plan, Answer(plan), null, default).Items);
            Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (refused.Outcome, refused.Reason));
            Assert.Same(_original, _disk.Find(Start));
            Assert.Null(_disk.Find(Final));
            plan = Plan();
        }
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), Confirmed.LosesPermissions);
        var item = Assert.Single(new FileOperations(_disk, _journal).Execute(plan, answers, null, default).Items);
        Assert.Equal((Outcome.Done, Reason.None), (item.Outcome, item.Reason));
        // Undoing would not bring back what was set on the file.
        Assert.Equal(asked, item.Undo is null);
        Assert.Null(_disk.Find(Start));
        Assert.Equal(0, _disk.OpenHandles);
    }

    [Fact]
    public void ALineSetOnTheFileAfterTheQuestionStopsTheMove()
    {
        var plan = Plan();
        _original.Access = FakeFiles.Everyone(0);
        var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>(), Confirmed.LosesPermissions);
        var item = Assert.Single(new FileOperations(_disk, _journal).Execute(plan, answers, null, default).Items);
        Assert.Equal((Outcome.Refused, Reason.NotConfirmed), (item.Outcome, item.Reason));
        Assert.Same(_original, _disk.Find(Start));
        Assert.Null(_disk.Find(Final));
    }

    [Fact]
    public void ACreationTimeThatTheNewNameBroughtWithItIsSetBack()
    {
        _disk.Tunnelled = 1234;
        Assert.Equal(Outcome.Done, Run().Outcome);
        Assert.Equal(_original.Created, _disk.Find(Final)!.Created);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMoveFromAServerSaysThatOthersMayHaveChangedTheSource(bool server)
    {
        if (server) _disk.MakeServer(From);
        var plan = Plan();
        var result = new FileOperations(_disk, _journal).Execute(plan, Answer(plan), null, default);
        Assert.Equal(Outcome.Done, Assert.Single(result.Items).Outcome);
        Assert.Equal(server, result.ServerChangesNotExcluded);
    }
}

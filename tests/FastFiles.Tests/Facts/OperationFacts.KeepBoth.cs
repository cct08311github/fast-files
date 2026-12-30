using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false, OperationKind.Copy)]
    [InlineData(true, OperationKind.Copy)]
    [InlineData(false, OperationKind.Move)]
    [InlineData(true, OperationKind.Move)]
    public void F67_KeepBothAndPreserveTheNamesOfTheOtherSelections(bool share, OperationKind kind)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        const string name = "spruce.bin", busy = "spruce (2).bin", later = "spruce (3).bin", spare = "spruce (4).bin";
        var first = Box.File(from, name, "mine");
        Box.File(from, later, "other");
        var prior = Box.File(to, name, "prior");
        Directory.CreateDirectory(Path.Combine(to, busy));
        byte[] bud = [3, 5, 8], leaf = [1, 2, 4];
        File.WriteAllBytes(first + ":bud", bud);
        File.WriteAllBytes(prior + ":leaf", leaf);
        var before = Stamp(Item(HeldFolder(to), name, Use.Look), Files);
        Assert.True(before.Id.IsKnown);
        var request = new OperationRequest(kind, Choose(Path.Combine(seen, "from"), name, later), Path.Combine(seen, "to"), null);
        var plan = Plan(request);
        Assert.NotNull(plan.Items[0].Conflict);
        Assert.Null(plan.Items[1].Conflict);
        var dialog = Operations.DecideConflicts(plan);
        Assert.Equal(spare, dialog.SuggestName(default));
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.KeepBoth, false, spare));
        var answer = dialog.Confirm(Confirmed.KeepsOldPermissions);
        var result = Operations.Execute(plan, answer, null, default);
        Assert.Equal(2, result.Items.Count);
        var kept = ExpectItem("use another name", Outcome.Done, Reason.None, result);
        Assert.Equal(spare, kept.AlternateName);
        Assert.Equal((Outcome.Done, Reason.None), (result.Items[1].Outcome, result.Items[1].Reason));
        Assert.Null(result.Items[1].AlternateName);
        ExpectNames("all names after keeping both", to, name, busy, later, spare);
        Assert.Contains(_journal.Records, r => r.Number == 0 && r.Step == JournalStep.Finished);
        Assert.All(_journal.Records.Where(r => r.Number == 0), r => Assert.Equal(spare, r.TargetName));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(to, spare)));
        Assert.Equal(bud, File.ReadAllBytes(Path.Combine(to, spare) + ":bud"));
        Assert.Equal("other", File.ReadAllText(Path.Combine(to, later)));
        if (kind == OperationKind.Move)
        {
            ExpectNames("after move", from);
            ExpectUndo("return to the original name", kept);
            ExpectUndo("return the other file", result.Items[1]);
            ExpectNames("after both undos", to, name, busy);
        }
        else Assert.All(result.Items, item => Assert.Null(item.Undo));
        ExpectNames("both source files", from, name, later);
        Assert.Equal("mine", File.ReadAllText(first));
        Assert.Equal(bud, File.ReadAllBytes(first + ":bud"));
        Assert.Equal("other", File.ReadAllText(Path.Combine(from, later)));
        Assert.Equal(before, Stamp(Item(HeldFolder(to), name, Use.Look), Files));
        Assert.Equal("prior", File.ReadAllText(prior));
        Assert.Equal(leaf, File.ReadAllBytes(prior + ":leaf"));
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(to, busy)));
    }
}

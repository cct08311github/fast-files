using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F61_MovingAsideAndRestoringKeepsLateWrites(bool share, bool recovery)
    {
        var (local, seen) = Place(share);
        const string name = "larch";
        var original = Path.Combine(local, name);
        var request = new OperationRequest(OperationKind.CreateFolder, null, seen, name);
        var plan = Plan(request);
        var actions = new Faulty(Files, _journal) { RefuseCreatedCheck = recovery };
        var engine = new FileOperations(actions, actions);
        var injected = false;
        byte[] child = [17, 21, 42], stream = [11, 47, 75];
        actions.Meanwhile = n =>
        {
            if (actions.Names[n - 1] != "Rename") return;
            using (var writer = new FileStream(original + ":note", FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                writer.Write(stream);
            File.WriteAllBytes(Path.Combine(original, "fir.txt"), child);
            injected = true;
        };
        var result = engine.Execute(plan, Nothing, null, default);
        ItemResult item;
        if (recovery)
        {
            Assert.True(actions.RefusedCreatedCheck);
            item = ExpectItem("creation check failed", Outcome.Failed, Reason.SystemError, result);
            Assert.Equal(5, item.WindowsError);
        }
        else
        {
            var created = ExpectItem("created", Outcome.Done, Reason.None, result);
            Assert.NotNull(created.Undo);
            item = ExpectItem("undo", Outcome.Done, Reason.None, engine.Undo(created.Undo, default));
        }
        Assert.True(injected);
        Assert.DoesNotContain("Delete", actions.Names);
        Assert.NotNull(item.Retention?.Restore);
        var restore = item.Retention.Restore;
        Assert.True(Files.LookAt(item.Retention.Location!, out var kept).Ok && restore.Result.Id.IsSameAs(kept!.Id));
        ExpectNames("only the recovery name", local, restore.TargetName);
        Check(Path.Combine(local, restore.TargetName), "retained");
        actions.Meanwhile = null;
        File.WriteAllText(original, "occupied");
        ExpectItem("restore blocked", Outcome.Refused, Reason.NameTaken, engine.Undo(restore, default));
        Assert.Equal("occupied", File.ReadAllText(original));
        Check(Path.Combine(local, restore.TargetName), "still retained");
        File.Move(original, Path.Combine(local, "oak.txt"));
        ExpectItem("restore", Outcome.Done, Reason.None, engine.Undo(restore, default));
        ExpectNames("after restore", local, name, "oak.txt");
        Assert.True(Files.LookAt(item.Retention.OriginalPath, out var back).Ok && restore.Result.Id.IsSameAs(back!.Id));
        Assert.Equal("occupied", File.ReadAllText(Path.Combine(local, "oak.txt")));
        Check(original, "restored");
        ExpectItem("spent record", Outcome.Refused, Reason.SourceChanged, engine.Undo(restore, default));
        Assert.DoesNotContain("Delete", actions.Names);

        void Check(string path, string step)
        {
            var matches = File.ReadAllBytes(Path.Combine(path, "fir.txt")).SequenceEqual(child)
                && File.ReadAllBytes(path + ":note").SequenceEqual(stream);
            Expect(step, "both writes preserved", matches ? "both writes preserved" : "bytes differ", matches);
        }
    }
}

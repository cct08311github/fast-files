using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    private static OperationRequest Moving(string from, string to, params string[] names) =>
        new(OperationKind.Move, Choose(from, names), to, null);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void F89_TakeBackOnlyOnceAndOnlyAtTheExactName(bool share, bool move)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "forest")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "orchard")).FullName;
        var fromSeen = Path.Combine(seen, "forest");
        var toSeen = Path.Combine(seen, "orchard");
        const string original = "ash.txt";
        var current = move ? original : "fir.txt";
        var folder = move ? to : from;
        var path = Path.Combine(folder, current);
        Box.File(from, original, "meadow");

        UndoRecord Forward()
        {
            var plan = Operations.PrepareInteractive(move ? Moving(fromSeen, toSeen, original)
                : Renaming(fromSeen, original, current), default);
            Assert.Empty(plan.Warnings);
            var answers = Answers.ForPlan(plan, new Dictionary<int, ConflictChoice>());
            var done = ExpectItem("forward operation", Outcome.Done, Reason.None,
                Operations.Execute(plan, answers, null, default));
            Assert.NotNull(done.Undo);
            Assert.Equal(share, done.Undo.Result.Id.OnServer);
            Assert.Equal("meadow", File.ReadAllText(path));
            return done.Undo;
        }

        var first = Forward();
        ExpectItem("initial undo", Outcome.Done, Reason.None, Operations.Undo(first with { }, default));
        var second = Forward();
        var count = _journal.Records.Count;
        ExpectItem("consumed record", Outcome.Refused, Reason.SourceChanged, Operations.Undo(first, default));
        Assert.Equal(count, _journal.Records.Count);
        var between = Path.Combine(folder, "sprout.txt");
        var changed = current.ToUpperInvariant();
        File.Move(path, between);
        File.Move(between, Path.Combine(folder, changed));
        ExpectNames("external change of spelling", folder, changed);
        ExpectItem("different spelling", Outcome.Refused, Reason.SourceChanged, Operations.Undo(second, default));
        Assert.Equal(count, _journal.Records.Count);
        ExpectNames("same spelling left alone", folder, changed);
        ExpectNames("other folder left empty", move ? from : to);
        Assert.Equal("meadow", File.ReadAllText(Path.Combine(folder, changed)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F37_AMoveAndItsUndo(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "來源")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "目的")).FullName;
        File.SetAttributes(Box.File(from, "a.txt"), FileAttributes.ReadOnly);
        Box.File(Directory.CreateDirectory(Path.Combine(from, "資料夾")).FullName, "inside.txt");
        var (fromSeen, toSeen) = (Path.Combine(seen, "來源"), Path.Combine(seen, "目的"));

        var plan = Plan(Moving(fromSeen, toSeen, "a.txt", "資料夾"));
        // What the warning is judged by, so that a false alarm shows its reason.
        var files = new WindowsFileSystem();
        var maker = files.CurrentUser();
        Note("who moves", $"{maker}");
        foreach (var (what, path) in new[] { ("target", toSeen), ("file", Path.Combine(fromSeen, "a.txt")), ("folder", Path.Combine(fromSeen, "資料夾")) })
        {
            var status = WindowsFiles.LookAt(path, Native.ReadControl, out var handle, Native.OpenReparsePoint);
            using (handle)
            {
                var list = NtStatus.Ok(status) ? WindowsFiles.ReadAccess(handle) : null;
                Note($"access list of the {what}", list is null ? $"not read, {Status(status)}" : $"owner {list.Owner}: {string.Join(" ", list.Aces)}");
            }
        }
        // Both folders were made the same way, so nothing would be kept that a new item there would not get.
        Expect("warnings between two like folders", "0", $"{plan.Warnings.Count}", plan.Warnings.Count == 0);
        var result = Operations.Execute(plan, new(new Dictionary<int, ConflictChoice>(), Confirmed.KeepsOldPermissions), null, default);
        foreach (var item in result.Items) Expect($"move of item {item.Number}", "Done", $"{item.Outcome}, {item.Reason}", item.Outcome == Outcome.Done);
        ExpectNames("source after the move", from);
        ExpectNames("target after the move", to, "a.txt", "資料夾");
        foreach (var item in result.Items) ExpectUndo($"item {item.Number}", item);
        ExpectNames("source after the undo", from, "a.txt", "資料夾");
        ExpectNames("target after the undo", to);

        ExpectItem("a folder into itself", Outcome.Refused, Reason.IntoItself,
            Do(Moving(fromSeen, Path.Combine(fromSeen, "資料夾"), "資料夾")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F38_AMoveWarnsOfKeptRightsAndRefusesWhatIsInUse(bool share)
    {
        var (local, seen) = Place(share);
        var from = Directory.CreateDirectory(Path.Combine(local, "from")).FullName;
        var to = Directory.CreateDirectory(Path.Combine(local, "to")).FullName;
        var file = Box.File(from, "a.txt");
        // The file lets everyone write; a new file in the target would not.
        var rules = new FileInfo(file).GetAccessControl();
        rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Modify, AccessControlType.Allow));
        new FileInfo(file).SetAccessControl(rules);
        var (fromSeen, toSeen) = (Path.Combine(seen, "from"), Path.Combine(seen, "to"));

        var plan = Plan(Moving(fromSeen, toSeen, "a.txt"));
        Expect("warning for a file that keeps more rights", "1", $"{plan.Warnings.Count}", plan.Warnings.Count == 1);
        ExpectItem("without the confirmation", Outcome.Refused, Reason.NotConfirmed, Operations.Execute(plan, Nothing, null, default));

        var confirmed = new Answers(new Dictionary<int, ConflictChoice>(), Confirmed.KeepsOldPermissions);
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            ExpectItem("a file that is open for writing", Outcome.Refused, Reason.InUse, Operations.Execute(plan, confirmed, null, default));

        var folder = Directory.CreateDirectory(Path.Combine(from, "dir")).FullName;
        var inside = Box.File(folder, "open.txt");
        var request = Moving(fromSeen, toSeen, "dir");
        using (new FileStream(inside, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var item = Do(request, confirmed).Items[0];
            // Which reason Windows gives for this is not known; what matters is that nothing moves.
            Expect("a folder with an open file inside", "not moved", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}",
                item.Outcome != Outcome.Done);
        }
        ExpectNames("source", from, "a.txt", "dir");
        ExpectNames("target", to);

        // The controls: with everything closed and the warning confirmed, both move, and the file keeps its rights.
        ExpectItem("the folder with its file closed", Outcome.Done, Reason.None, Do(request, confirmed));
        ExpectItem("the file with nothing in the way", Outcome.Done, Reason.None, Do(Moving(fromSeen, toSeen, "a.txt"), confirmed));
        ExpectNames("source afterwards", from);
        ExpectNames("target afterwards", to, "a.txt", "dir");
        var kept = new FileInfo(Path.Combine(to, "a.txt")).GetAccessControl()
            .GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Any(r => r.IdentityReference.Value == new SecurityIdentifier(WellKnownSidType.WorldSid, null).Value
                && r.AccessControlType == AccessControlType.Allow
                && (r.FileSystemRights & FileSystemRights.Modify) == FileSystemRights.Modify);
        Expect("the rule of the moved file", "everyone may still write", kept ? "everyone may still write" : "lost", kept);
    }
}

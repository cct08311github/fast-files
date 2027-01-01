using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    private sealed record MoveFixture(ItemStamp Stamp, DaclSnapshot Permissions, byte[] Main, byte[] Bud, byte[]? Leaf = null);

    private static void NewStream(string path, byte[] data)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        output.Write(data);
        output.Flush(true);
    }

    private static string LocalName(IHeld folder, string name)
    {
        var id = Stamp(folder, Files).Id;
        Assert.True(id.IsKnown && !id.OnServer);
        Assert.True(Files.FileSystem(folder, out var system).Ok);
        Assert.Equal("NTFS", system, ignoreCase: true);
        return WindowsFiles.Join(FinalPath(((WindowsFileSystem.Held)folder).Handle), name);
    }

    private static void RestrictFixture(string path, bool protect)
    {
        var file = new FileInfo(path);
        var rules = file.GetAccessControl(AccessControlSections.Access);
        rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AnonymousSid, null),
            FileSystemRights.WriteData, AccessControlType.Deny));
        if (protect) rules.SetAccessRuleProtection(true, true);
        file.SetAccessControl(rules);
    }

    [Theory]
    [InlineData("exfat", Confirmed.None)]
    [InlineData("exfat", Confirmed.KeepsOldPermissions | Confirmed.LosesStreams)]
    [InlineData("exfat", Confirmed.LosesPermissions)]
    [InlineData("ntfs", Confirmed.None)]
    public void F165_MovingOverAnExistingFileAsksOnlyWhenTheTargetCannotKeepAccessLists(string kind, Confirmed given)
    {
        var from = Box.Folder("from");
        var (local, seen) = Storage(kind);
        var source = Path.Combine(from, Alder);
        var target = Path.Combine(local, Alder);
        var data = Payload(165);
        NewStream(source, data);
        NewStream(target, [3, 5, 7]);
        RestrictFixture(source, true);
        var sourceList = Access(source);
        var loses = kind == "exfat";
        if (!loses) RestrictFixture(target, true);
        var targetList = loses ? null : Access(target);
        var plan = Operations.PrepareInteractive(Moving(from, seen, Alder), default);
        Assert.True(Assert.Single(plan.Items).Conflict is { MayOverwrite: true });
        var dialog = Operations.DecideConflicts(plan);
        Assert.Equal(Reason.None, dialog.Choose(ConflictChoice.Overwrite, false));
        var shown = dialog.WarningsForConfirmation();
        if (loses) Assert.True(Assert.Single(shown) is { Kind: WarningKind.LosesPermissions, TargetKeepsNone: true });
        else Assert.Empty(shown);
        var answers = dialog.Confirm(given);
        var item = Assert.Single(Operations.Execute(plan, answers, null, default).Items);
        ExpectNames("no temporary file", local, Alder);
        if (loses && !given.HasFlag(Confirmed.LosesPermissions))
        {
            ExpectResult(item, Outcome.Refused, Reason.NotConfirmed);
            ExpectNames("source kept", from, Alder);
            ExpectContent("source", source, data);
            ExpectContent("old file", target, [3, 5, 7]);
            Assert.Equal(sourceList, Access(source));
            Assert.Empty(_journal.Records);
            return;
        }
        ExpectResult(item, Outcome.Done, Reason.None);
        ExpectNames("source removed", from);
        ExpectContent("replacement", target, data);
        if (!loses) Assert.Equal(targetList, Access(target));
        Assert.Contains(_journal.Records, record => record.Step == JournalStep.SourceRemoved);
        Assert.True(_journal.Records[^1] is { Step: JournalStep.Finished, DidReplace: true });

        static string Access(string path) => new FileInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetSecurityDescriptorSddlForm(AccessControlSections.Access);
    }
}

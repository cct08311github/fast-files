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
}

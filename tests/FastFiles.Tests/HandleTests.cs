using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests;

/// <summary>
/// A folder handle that is not open must stop before Windows is asked, so these run on every system: a call that got
/// through would fail here for want of Windows, with another error.
/// </summary>
// The attribute only quiets the analyzer; nothing of Windows is reached.
[SupportedOSPlatform("windows")]
public sealed class HandleTests
{
    public static TheoryData<string> Kinds => ["never opened", "zero", "closed"];

    private static SafeFileHandle Broken(string kind)
    {
        if (kind == "never opened") return new SafeFileHandle();
        if (kind == "zero") return new SafeFileHandle(0, false);
        var handle = new SafeFileHandle(1, false);
        handle.Dispose();
        return handle;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AFolderThatIsNotOpenIsNeverPassedOn(string kind)
    {
        var broken = Broken(kind);
        var item = new SafeFileHandle(1, false);
        Assert.Throws<ArgumentException>(() => WindowsFiles.HoldChild(broken, "x", out _));
        Assert.Throws<ArgumentException>(() => WindowsFiles.Open(broken, "x", 0, 0, out _));
        Assert.Throws<ArgumentException>(() => WindowsFiles.Rename(item, broken, "x", RenameMode.Replace));
        Assert.Throws<ArgumentException>(() => WindowsFiles.RenameByFullName(item, broken, "x", RenameMode.Replace));
        Assert.Throws<ArgumentException>(() => WindowsFiles.Rename(broken, null, "x", RenameMode.Replace));
    }

    [Theory]
    [InlineData(@"\??\C:\x")]
    [InlineData(@"a\b")]
    [InlineData("..")]
    public void EveryCallBelowAFolderTakesOneNameAndNoPath(string name)
    {
        var handle = new SafeFileHandle(1, false);
        Assert.Throws<ArgumentException>(() => WindowsFiles.HoldChild(handle, name, out _));
        Assert.Throws<ArgumentException>(() => WindowsFiles.Open(handle, name, 0, 0, out _));
        Assert.Throws<ArgumentException>(() => WindowsFiles.Rename(handle, null, name, RenameMode.Replace));
        Assert.Throws<ArgumentException>(() => WindowsFiles.RenameByFullName(handle, handle, name, RenameMode.Replace));
    }
}

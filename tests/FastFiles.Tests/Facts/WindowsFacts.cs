using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Facts;

// Keep Windows system checks isolated from the other test collections.
[CollectionDefinition("windows facts", DisableParallelization = true)]
public sealed class WindowsFactCollection;

/// <summary>
/// The base of the fact tests: they show what Windows really does where the design relies on it. They run only on
/// Windows with FASTFILES_SYSTEM_TESTS=1, one at a time, and then a missing requirement is a failure.
/// </summary>
/// <remarks>
/// Every check writes one line "FACT name | what | expected | observed | holds or DIFFERS", also when it passes, to
/// the test output and to the file named by FASTFILES_FACTS. All checks of a test run before it fails.
/// </remarks>
[Collection("windows facts")]
[SupportedOSPlatform("windows")]
public abstract class WindowsFacts : IDisposable
{
    private static readonly Lock Writing = new();
    private readonly List<string> _different = [];
    private readonly List<IDisposable> _made = [];
    private Sandbox? _box;

    protected WindowsFacts() => Assert.SkipUnless(
        OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FASTFILES_SYSTEM_TESTS") == "1",
        "Runs on Windows with FASTFILES_SYSTEM_TESTS=1.");

    private protected Sandbox Box => _box ??= Sandbox.Create();

    /// <summary>Disposed after the test, the last one first, and all before the folder is removed.</summary>
    private protected T Keep<T>(T thing) where T : IDisposable
    {
        _made.Add(thing);
        return thing;
    }

    private protected void Expect(string what, string expected, string observed, bool holds)
    {
        var line = Line(what, expected, observed, holds ? "holds" : "DIFFERS");
        if (!holds) _different.Add(line);
    }

    /// <summary>Something worth knowing that the design does not depend on.</summary>
    private protected void Note(string what, string observed) => Line(what, "-", observed, "noted");

    private static string Line(string what, string expected, string observed, string verdict)
    {
        var test = TestContext.Current.Test?.TestDisplayName.Replace("FastFiles.Tests.Facts.", "", StringComparison.Ordinal);
        var line = $"FACT {test} | {what} | expected: {expected} | observed: {observed} | {verdict}".ReplaceLineEndings(" ");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("FASTFILES_FACTS") is { Length: > 0 } file)
            lock (Writing)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
                File.AppendAllText(file, line + Environment.NewLine);
            }
        return line;
    }

    private protected static string Status(uint status) => $"0x{status:X8}";

    private protected void ExpectStatus(string what, uint expected, uint observed) =>
        Expect(what, Status(expected), Status(observed), expected == observed);

    private protected void ExpectError(string what, int expected, int observed) =>
        Expect(what, $"error {expected}", $"error {observed}", expected == observed);

    private protected SafeFileHandle Hold(string path)
    {
        var status = WindowsFiles.HoldFolder(path, out var folder);
        Assert.True(NtStatus.Ok(status), $"Could not hold {path}: {Status(status)}");
        return Keep(folder);
    }

    /// <summary>Opens an item that the test needs; the caller closes it.</summary>
    private protected static SafeFileHandle Child(SafeFileHandle folder, string name, uint access,
        uint share = Native.ShareRead | Native.ShareWrite | Native.ShareDelete, uint disposition = Native.FileOpen)
    {
        var status = WindowsFiles.Open(folder, name, access, share, out var item, disposition);
        Assert.True(NtStatus.Ok(status), $"Could not open \"{name}\": {Status(status)}");
        return item;
    }

    private protected static ItemStamp Stamp(SafeFileHandle item)
    {
        var error = WindowsFiles.ReadStamp(item, out var stamp);
        Assert.True(error == 0, $"Could not read the stamp: error {error}");
        return stamp!;
    }

    private protected static string FinalPath(SafeFileHandle item)
    {
        var error = WindowsFiles.FinalPath(item, out var path);
        Assert.True(error == 0, $"No final path: error {error}");
        return path;
    }

    /// <summary>A share of this computer on a folder of the test, gone after the test.</summary>
    private protected SmbShare Share(string folder, bool changeOnly = false) => Keep(new SmbShare(folder, changeOnly));

    /// <summary>A folder of the test, and the path under which the test uses it: the same, or by way of a share.</summary>
    private protected (string Local, string Seen) Place(bool share, string name = "work")
    {
        var local = Box.Folder(name);
        return (local, share ? Share(Box.Root).Of(local) : local);
    }

    private protected const uint ForChange = Native.Delete | Native.FileReadAttributes;
    /// <summary>The guard of the design on a file that is about to be replaced: share read and delete, no write.</summary>
    private protected const uint ForGuard = Native.Delete | Native.FileReadAttributes | Native.ReadControl;
    private protected const uint ShareOfGuard = Native.ShareRead | Native.ShareDelete;

    /// <summary>Makes a file by its exact name, also one that Windows paths would change.</summary>
    private protected static void Make(SafeFileHandle folder, string name, string content)
    {
        using var file = Child(folder, name, Native.FileWriteData, disposition: Native.FileCreate);
        RandomAccess.Write(file, System.Text.Encoding.UTF8.GetBytes(content), 0);
    }

    private protected static string Text(SafeFileHandle folder, string name)
    {
        using var file = Child(folder, name, Native.FileReadData);
        var bytes = new byte[256];
        return System.Text.Encoding.UTF8.GetString(bytes, 0, RandomAccess.Read(file, bytes, 0));
    }

    /// <summary>The names in a folder, exactly, in the order of their characters.</summary>
    private protected static string Names(string folder) => "[" + string.Join("][", Directory
        .GetFileSystemEntries(Other.Exact(folder), "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
        .Select(Path.GetFileName).Order(StringComparer.Ordinal)) + "]";

    public void Dispose()
    {
        var failures = new List<Exception>();
        for (var i = _made.Count - 1; i >= 0; i--)
            try { _made[i].Dispose(); }
            catch (Exception e) { failures.Add(e); }
        try { _box?.Dispose(); }
        catch (Exception e) { failures.Add(e); }
        if (_different.Count > 0) failures.Insert(0, new Xunit.Sdk.XunitException(string.Join(Environment.NewLine, _different)));
        GC.SuppressFinalize(this);
        if (failures.Count > 0) throw new AggregateException(failures);
    }
}

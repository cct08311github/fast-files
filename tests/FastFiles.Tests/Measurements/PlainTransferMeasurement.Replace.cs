using System.Security.AccessControl;
using System.Security.Principal;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    [Fact]
    public void ReplacePlain()
    {
        foreach (var mode in Modes())
        {
            var pair = Replacement($"r1-{mode}");
            Report(pair, mode, "R1 plain", Attempt(pair, mode, new()));

            pair = Replacement($"r3-{mode}");
            File.SetAttributes(pair.To.Path, FileAttributes.ReadOnly);
            var done = Attempt(pair, mode, new());
            var still = File.Exists(pair.To.Path) && (File.GetAttributes(pair.To.Path) & FileAttributes.ReadOnly) != 0;
            Report(pair, mode, "R3 read-only target", done, $"read-only afterwards: {still}");
            if (still) File.SetAttributes(pair.To.Path, FileAttributes.Normal);

            if (!Place.HasPermissions)
            {
                Line(Name(mode), "R4 no permission", "no permissions here", "-", "-", "-", "");
                continue;
            }
            foreach (var late in new[] { false, true })
            {
                pair = Replacement($"r4-{mode}-{late}");
                IDisposable? denied = null;
                try
                {
                    if (!late) denied = new Denied(pair.To);
                    var there = pair.To;
                    done = Attempt(pair, mode, new() { BeforeReplace = late ? _ => denied = new Denied(there) : null });
                    Report(pair, mode, "R4 delete denied " + (late ? "after the guard was opened" : "before"), done,
                        late && denied is null ? "not reached" : "");
                }
                finally { denied?.Dispose(); }
            }
        }
    }

    /// <summary>
    /// Denies this account the deletion of a file, and of what is in its folder, until disposed. The test account is an
    /// administrator without backup intent.
    /// </summary>
    private sealed class Denied : IDisposable
    {
        private readonly FileInfo _file;
        private readonly DirectoryInfo _folder;
        private readonly FileSystemAccessRule _onFile, _onFolder;

        public Denied(Spot spot)
        {
            using var me = WindowsIdentity.GetCurrent();
            _file = new FileInfo(spot.Path);
            _folder = new DirectoryInfo(spot.Local);
            _onFile = new(me.User!, FileSystemRights.Delete, AccessControlType.Deny);
            _onFolder = new(me.User!, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
            var folder = _folder.GetAccessControl();
            folder.AddAccessRule(_onFolder);
            _folder.SetAccessControl(folder);
            var file = _file.GetAccessControl();
            file.AddAccessRule(_onFile);
            _file.SetAccessControl(file);
        }

        public void Dispose()
        {
            var folder = _folder.GetAccessControl();
            folder.RemoveAccessRule(_onFolder);
            _folder.SetAccessControl(folder);
            _file.Refresh();
            if (!_file.Exists) return;
            var file = _file.GetAccessControl();
            file.RemoveAccessRule(_onFile);
            _file.SetAccessControl(file);
        }
    }

    [Fact]
    public void ReplaceOpenTarget()
    {
        (string What, uint Access, uint Share)[] others =
        [
            ("read, shares all", Native.FileReadData, Other.All),
            ("read, no share delete", Native.FileReadData, Native.ShareRead | Native.ShareWrite),
            ("write, shares all", Native.FileWriteData, Other.All),
            ("only a writable mapped view", 0, 0),
        ];
        foreach (var mode in Modes())
            foreach (var (what, access, share) in others)
                foreach (var inGap in new[] { false, true })
                {
                    var pair = Replacement($"r2-{mode}-{access:X}-{share}-{inGap}");
                    IDisposable? other = null;
                    var opened = "not reached";
                    void Open()
                    {
                        if (access == 0)
                        {
                            try
                            {
                                other = new Mapping(pair.To.SeenPath);
                                opened = "mapped";
                            }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                            {
                                opened = $"refused 0x{e.HResult:X8}";
                            }
                            return;
                        }
                        var error = Other.Open(pair.To.SeenPath, access, share, out var handle);
                        other = handle;
                        opened = error == 0 ? "opened" : $"refused error {error}";
                    }
                    var plan = new Plan();
                    if (!inGap) Open();
                    else if (mode == Mode.Classic) plan.InGap = Open;
                    else plan.BeforeReplace = _ => Open();
                    Outcome done;
                    try { done = Attempt(pair, mode, plan); }
                    finally { other?.Dispose(); }
                    var when = !inGap ? "before step 1" : mode == Mode.Classic ? "in the gap" : "before the rename";
                    Report(pair, mode, $"R2 other program: {what}, {when}", done, "the other: " + opened);
                }
    }

    [Fact]
    public void ReplaceAttributesAndStreams()
    {
        foreach (var mode in Modes())
        {
            var pair = Replacement($"r10-{mode}");
            var old = new DateTime(2019, 1, 2, 3, 4, 6, DateTimeKind.Utc);
            var born = new DateTime(2015, 1, 2, 3, 4, 6, DateTimeKind.Utc);
            var notes = new List<string>
            {
                Try("old stream", () => File.WriteAllText(pair.To.Path + ":extra", "old stream")),
                Try("source stream", () => File.WriteAllText(pair.From.Path + ":mark", "source stream")),
                Try("old permission", () => AnonymousRead(pair.To.Path)),
            };
            File.SetCreationTimeUtc(pair.From.Path, born);
            File.SetCreationTimeUtc(pair.To.Path, old);
            File.SetAttributes(pair.To.Path, FileAttributes.Hidden);
            var done = Attempt(pair, mode, new()
            {
                BeforeReplace = handles =>
                {
                    var error = WindowsFiles.KeepsStreams(handles.Folder, out var keeps);
                    notes.Add(error == 0 ? $"keeps streams: {keeps}" : $"keeps streams: error {error}");
                    notes.Add($"access list read: {handles.Guard is not null && WindowsFiles.ReadAccess(handles.Guard) is not null}");
                    var status = WindowsFiles.Open(handles.Folder, Path.GetFileName(Directory.GetFiles(pair.To.Local, "~ff-*.tmp")[0]),
                        Native.FileReadAttributes | Native.ReadControl | Native.WriteDac, Other.All, out var temp);
                    using (temp)
                        notes.Add(!NtStatus.Ok(status) ? "open temp for the access list " + Hex(status)
                            : handles.Guard is null ? "no guard" : $"CopyDacl onto temp: error {Other.CopyDacl(handles.Guard, temp)}");
                },
            });
            notes.Add(Value("creation time", () => File.GetCreationTimeUtc(pair.To.Path) is var made && made == old ? "that of the old target"
                : made == born ? "that of the source" : "another"));
            notes.Add(Value("attributes", () => File.GetAttributes(pair.To.Path).ToString().Replace(", ", "+", StringComparison.Ordinal)));
            notes.Add(Value("old stream there", () => File.Exists(pair.To.Path + ":extra").ToString()));
            notes.Add(Value("source stream there", () => File.Exists(pair.To.Path + ":mark").ToString()));
            notes.Add(Value("old permission there", () => HasAnonymous(pair.To.Path).ToString()));
            Report(pair, mode, "R10 attributes, permissions, streams", done, string.Join("; ", notes));
        }
    }

    private static readonly SecurityIdentifier Anonymous = new(WellKnownSidType.AnonymousSid, null);

    private static void AnonymousRead(string path)
    {
        var file = new FileInfo(path);
        var rules = file.GetAccessControl();
        rules.AddAccessRule(new(Anonymous, FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(rules);
    }

    private static bool HasAnonymous(string path) => new FileInfo(path).GetAccessControl()
        .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
        .Any(r => r.IdentityReference.Equals(Anonymous));

    // What a volume cannot do is what is asked here, so whatever it throws is an observation.
    private static string Value(string what, Func<string> read)
    {
        try { return $"{what}: {read()}"; }
        catch (Exception e) { return $"{what}: {e.GetType().Name}"; }
    }

    private static string Try(string what, Action act) => Value(what, () =>
    {
        act();
        return "made";
    });
}

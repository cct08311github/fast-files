using System.Runtime.Versioning;
using FastFiles.Core;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests.Measurements;

/// <summary>
/// What a plain replace and a plain move leave behind on one kind of storage
/// (FASTFILES_TRANSFER_ENV). Every observation is a line in FASTFILES_TRANSFER_RESULTS. Unsafe results do not fail a
/// test, because this measures; a test fails only when the measurement itself does not work.
/// </summary>
[Collection("windows facts")]
[SupportedOSPlatform("windows")]
public sealed partial class PlainTransferMeasurement : IDisposable
{
    private enum Mode { Classic, Posix }

    private static readonly string[] Environments = ["local", "ntfs", "refs", "exfat", "fat32", "smb-ntfs", "smb-exfat", "smb-refs"];
    private static readonly Lock Writing = new();
    // Asked once: a process measures one environment.
    private static uint? _posix;
    private static bool _saidNoPosix;

    private readonly WindowsFileSystem _files = new();
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly string _env;
    private readonly Verification _verification = new();
    private int _lines, _unsafe;
    private Storage? _storage;

    public PlainTransferMeasurement()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows()
            && Environment.GetEnvironmentVariable("FASTFILES_MEASURE_TRANSFER") == "1",
            "Runs on Windows with FASTFILES_MEASURE_TRANSFER=1.");
        _env = Environment.GetEnvironmentVariable("FASTFILES_TRANSFER_ENV") ?? "";
        Assert.True(Environments.Contains(_env), $"Unknown FASTFILES_TRANSFER_ENV \"{_env}\".");
    }

    private Storage Place => _storage ??= new Storage(_env);

    /// <summary>The folder of the test, what is tested in it, and the path under which the sequence reaches that.</summary>
    private sealed class Storage : IDisposable
    {
        private TestDisk? _disk;
        private SmbShare? _share;

        public Storage(string name)
        {
            Name = name;
            Box = Sandbox.Create();
            try { Make(); }
            catch
            {
                try { Dispose(); }
                // The first failure says more.
                catch (Exception) { }
                throw;
            }
        }

        public string Name { get; }
        public Sandbox Box { get; }
        public string Local { get; private set; } = "";
        public VirtualDisk? Disk { get; private set; }
        public bool IsSmb => Name.StartsWith("smb", StringComparison.Ordinal);
        public bool IsVhd => Name is "ntfs" or "refs" or "exfat" or "fat32";
        public bool OwnsDisk => (IsVhd || Name is "smb-exfat" or "smb-refs") && _disk is not null
            && Disk is not null && _disk.Root == Local && Path.GetDirectoryName(Local) == Box.Root
            && Path.GetDirectoryName(_disk.Image) == Box.Root;
        public bool HasPermissions => Name is "local" or "ntfs" or "refs" or "smb-ntfs" or "smb-refs";

        private void Make()
        {
            var fileSystem = Name is "smb-exfat" or "smb-refs" ? Name[4..] : IsVhd ? Name : null;
            if (fileSystem is null) Local = Box.Folder("env");
            else
            {
                // ReFS needs a larger disk; the file only grows with what is written.
                var vhdx = Name is "ntfs" or "exfat" or "fat32";
                _disk = new TestDisk(Box, fileSystem, fileSystem == "refs" ? 5120 : 256, vhdx: vhdx);
                if (vhdx && TransferEvidence.DeviceId(_disk.Image) != 3)
                    throw new InvalidOperationException("Expected a new VHDX for the transfer measurement.");
                Local = _disk.Root;
                Disk = new VirtualDisk(_disk.Image, _disk.Root);
            }
            if (IsSmb) _share = new SmbShare(Local, false);
        }

        public string Seen(string local) => _share?.Of(local) ?? local;

        /// <summary>Whether the share still leads to what it shares: a file made through it is there.</summary>
        private bool ShareWorks()
        {
            var name = $"probe-{Guid.NewGuid():N}";
            try
            {
                File.WriteAllText(Path.Combine(Seen(Local), name), "");
                var there = File.Exists(Path.Combine(Local, name));
                File.Delete(Path.Combine(Local, name));
                return there;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>After the disk came back: waits a little for the share, else makes a new one. True if it did.</summary>
        public bool Reshare()
        {
            for (var i = 0; i < 20; i++, Thread.Sleep(250))
                if (ShareWorks()) return false;
            Unshare();
            _share = new SmbShare(Local, false);
            if (!ShareWorks()) throw new InvalidOperationException("The new share does not work.");
            return true;
        }

        private void Unshare()
        {
            _share?.Dispose();
            _share = null;
        }

        public (string Local, string Seen) Folder(string name)
        {
            var local = Directory.CreateDirectory(Path.Combine(Local, name)).FullName;
            return (local, Seen(local));
        }

        /// <summary>A fresh virtual disk after a removal or a disk-full measurement.</summary>
        public void Recreate()
        {
            if (!OwnsDisk) throw new InvalidOperationException("Cannot recreate a disk outside this fixture.");
            Remove();
            Make();
        }

        private void Remove()
        {
            TransferEvidence.Finish(Unshare,
                () => { if (Disk is { Detached: true }) Disk.Attach(); },
                () =>
                {
                    _disk?.Dispose();
                    _disk = null;
                    Disk = null;
                });
        }

        // Sandbox never follows mount points. Do not remove the image while detach is uncertain.
        public void Dispose() => TransferEvidence.Finish(Remove, () => { if (_disk is null) Box.Dispose(); });
    }

    private void Line(string mode, string scenario, string call, string target, string temp, string source, string note,
        bool isUnsafe = false, bool unknown = false)
    {
        _lines++;
        if (!_verification.Record(target, temp, source, unknown)) isUnsafe = true;
        if (isUnsafe) _unsafe++;
        var key = "target " + target.Split('(')[0];
        _counts[key] = _counts.GetValueOrDefault(key) + 1;
        Write($"{_env} | {mode} | {scenario} | call: {call} | target: {target} | temp: {temp} | source: {source} | {note}"
            + (isUnsafe ? " | UNSAFE" : ""));
    }

    private static void Write(string line)
    {
        line = line.ReplaceLineEndings(" ");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
        if (Environment.GetEnvironmentVariable("FASTFILES_TRANSFER_RESULTS") is not { Length: > 0 } file) return;
        lock (Writing)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            File.AppendAllText(file, line + Environment.NewLine);
        }
    }

    [Fact]
    public void Support()
    {
        var status = PosixStatus();
        Line("posix", "support", Hex(status), "-", "-", "-",
            (NtStatus.Ok(status) ? "posix rename works here" : "posix rename is not available here") + "; " + Identity()
            + (Place.Disk is null ? "" : $"; image: {Place.Disk.Format}"));
    }

    /// <summary>The file system as the path that is used reports it, and whether a file there has a known id.</summary>
    private string Identity()
    {
        var (local, seen) = Place.Folder("identity");
        Content.Write(Path.Combine(local, "file.bin"), 1, 100);
        Assert.True(_files.HoldFolder(seen, out var folder).Ok, "Could not hold the folder.");
        using (folder)
        {
            Assert.True(_files.Open(folder!, "file.bin", Use.Look, out var file).Ok, "Could not open the file.");
            using (file)
            {
                var error = WindowsFiles.FileSystemName(Of(file!), out var fileSystem);
                var read = WindowsFiles.ReadStamp(Of(file!), out var stamp);
                return $"file system: {(error == 0 ? fileSystem : $"error {error}")}; FileIdInfo known: "
                    + (read == 0 ? $"{stamp!.Id.IsKnown}" : $"stamp error {read}");
            }
        }
    }

    private uint PosixStatus()
    {
        if (_posix is { } known) return known;
        var (local, seen) = Place.Folder("support");
        Content.Write(Path.Combine(local, "target.bin"), 1, 100);
        Content.Write(Path.Combine(local, "temp.tmp"), 2, 100);
        Assert.True(_files.HoldFolder(seen, out var folder).Ok, "Could not hold the folder.");
        using (folder)
        {
            var opened = WindowsFiles.Open(Of(folder!), "temp.tmp", Native.Delete | Native.FileReadAttributes, Other.All, out var temp);
            using (temp)
            {
                Assert.True(NtStatus.Ok(opened), $"Could not open the file: {Hex(opened)}");
                var status = WindowsFiles.Rename(temp, null, "target.bin", RenameMode.ReplaceOpen);
                if (!TransferEvidence.DefiniteSupport(status))
                {
                    Line("posix", "support", "unknown " + Hex(status), "-", "-", "-", "probe failed");
                    throw new InvalidOperationException($"POSIX rename support is unknown: {Hex(status)}");
                }
                _posix = status;
            }
        }
        return _posix.Value;
    }

    /// <summary>The modes to measure here.</summary>
    private Mode[] Modes()
    {
        var status = PosixStatus();
        if (NtStatus.Ok(status)) return [Mode.Classic, Mode.Posix];
        if (!_saidNoPosix) Line("posix", "all scenarios", "not available " + Hex(status), "-", "-", "-", "");
        _saidNoPosix = true;
        return [Mode.Classic];
    }

    /// <summary>The mode for a move: the better one that works.</summary>
    private Mode Working() => NtStatus.Ok(PosixStatus()) ? Mode.Posix : Mode.Classic;

    private static string Name(Mode mode) => mode == Mode.Classic ? "classic" : "posix";

    private static string Hex(uint status) => $"0x{status:X8}";

    private void Summary()
    {
        if (_lines > 0)
            Write($"{_env} | summary | {TestContext.Current.Test?.TestDisplayName.Split('.')[^1]} | lines {_lines} | unsafe {_unsafe} | "
                + $"unverified {_verification.Unverified} | "
                + string.Join(", ", _counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}: {c.Value}")));
    }

    public void Dispose() => TransferEvidence.Finish(_verification.RequireComplete, Summary, () => _storage?.Dispose());
}

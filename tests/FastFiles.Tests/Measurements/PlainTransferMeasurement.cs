using System.Runtime.Versioning;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests.Measurements;

/// <summary>
/// What a plain replace and a plain move, without Transactional NTFS, leave behind on one kind of storage
/// (FASTFILES_TRANSFER_ENV). Every observation is a line in FASTFILES_TRANSFER_RESULTS. Unsafe results do not fail a
/// test, because this measures; a test fails only when the measurement itself does not work.
/// </summary>
[Collection("windows facts")]
[SupportedOSPlatform("windows")]
public sealed partial class PlainTransferMeasurement : IDisposable
{
    private enum Mode { Classic, Posix }

    private static readonly string[] Environments = ["local", "ntfs", "refs", "exfat", "fat32", "smb-ntfs", "smb-exfat"];
    private static readonly Lock Writing = new();
    // Asked once: a process measures one environment.
    private static uint? _posix;
    private static bool _saidNoPosix;

    private readonly WindowsFileSystem _files = new();
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly string _env;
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
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException) { }
                throw;
            }
        }

        public string Name { get; }
        public Sandbox Box { get; }
        public string Local { get; private set; } = "";
        public VirtualDisk? Disk { get; private set; }
        public bool IsSmb => Name.StartsWith("smb", StringComparison.Ordinal);
        public bool IsVhd => Name is "ntfs" or "refs" or "exfat" or "fat32";
        public bool HasPermissions => Name is "local" or "ntfs" or "refs" or "smb-ntfs";

        private void Make()
        {
            var fileSystem = Name == "smb-exfat" ? "exfat" : IsVhd ? Name : null;
            if (fileSystem is null) Local = Box.Folder("env");
            else
            {
                // ReFS needs a larger disk; the file only grows with what is written.
                _disk = new TestDisk(Box, fileSystem, fileSystem == "refs" ? 5120 : 256);
                Local = _disk.Root;
                Disk = new VirtualDisk(_disk.Image, _disk.Root);
            }
            if (IsSmb) _share = new SmbShare(Local, false);
        }

        public string Seen(string local) => _share?.Of(local) ?? local;

        public (string Local, string Seen) Folder(string name)
        {
            var local = Directory.CreateDirectory(Path.Combine(Local, name)).FullName;
            return (local, Seen(local));
        }

        /// <summary>A new disk, for one that a removal left unusable.</summary>
        public void Recreate()
        {
            Remove();
            Make();
        }

        private void Remove()
        {
            _share?.Dispose();
            _share = null;
            if (Disk is { Detached: true }) Disk.Attach();
            Disk = null;
            _disk?.Dispose();
            _disk = null;
        }

        public void Dispose()
        {
            Remove();
            Box.Dispose();
        }
    }

    private void Line(string mode, string scenario, string call, string target, string temp, string source, string note,
        bool isUnsafe = false)
    {
        _lines++;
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
        PosixStatus();
        Line("posix", "support", Hex(_posix!.Value), "-", "-", "-",
            NtStatus.Ok(_posix.Value) ? "posix rename works here" : "posix rename is not available here");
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
                _posix = WindowsFiles.Rename(temp, null, "target.bin", RenameMode.ReplaceOpen);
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

    public void Dispose()
    {
        if (_lines > 0)
            Write($"{_env} | summary | {TestContext.Current.Test?.TestDisplayName.Split('.')[^1]} | lines {_lines} | unsafe {_unsafe} | "
                + string.Join(", ", _counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}: {c.Value}")));
        _storage?.Dispose();
    }
}

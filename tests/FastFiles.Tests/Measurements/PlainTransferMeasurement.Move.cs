using System.Runtime.InteropServices;
using FastFiles.Core.Operations;
using FastFiles.Tests.Facts;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace FastFiles.Tests.Measurements;

public sealed partial class PlainTransferMeasurement
{
    /// <summary>A source and a target of a move between what is tested and the runner's own disk.</summary>
    private Pair Move(string name, bool toEnv, bool existing, int size = 40_000)
    {
        var own = Place.Box.Folder("other", name);
        // Where both sides are the runner's disk, these are two folders of one volume.
        var (local, seen) = Place.Folder(name);
        var (from, to) = toEnv ? (new Spot(own, own, "source.bin"), new Spot(local, seen, "target.bin"))
            : (new Spot(local, seen, "source.bin"), new Spot(own, own, "target.bin"));
        var pair = new Pair(from, to, existing ? NextGeneration() : 0, NextGeneration(), existing, size);
        Content.Write(from.Path, pair.New, size);
        if (existing) Content.Write(to.Path, pair.Old, size);
        return pair;
    }

    private IEnumerable<(string Name, bool ToEnv, bool Existing)> Directions()
    {
        foreach (var toEnv in _env == "local" ? [true] : new[] { false, true })
            foreach (var existing in new[] { true, false })
                yield return ((_env == "local" ? "local to local" : toEnv ? $"local to {_env}" : $"{_env} to local")
                    + (existing ? ", target there" : ", new name"), toEnv, existing);
    }

    private static string Attempted(Action act)
    {
        try
        {
            act();
            return "possible";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"refused 0x{e.HResult:X8}"; }
    }

    [Fact]
    public void Moves()
    {
        var mode = Working();
        var number = 0;
        foreach (var (where, toEnv, existing) in Directions())
        {
            Pair Next() => Move($"m{number++}", toEnv, existing);

            var pair = Next();
            var done = Attempt(pair, mode, new() { Move = true });
            Report(pair, mode, $"M1 move ({where})", done, "after delete and close: " + done.Lookup, move: true);

            foreach (var change in new[]
            {
                "open for write", "write a named stream", "add a named stream", "set attributes and time", "rename",
            })
                SourceChanged(Next(), mode, change, where);
            MappedBefore(Next(), mode, where);

            RemovalFails(Next(), mode, "read-only source", where);
            RemovalFails(Next(), mode, "another reader", where);
            RemovalFails(Next(), mode, "data mapping", where);
            RemovalFails(Next(), mode, "image mapping", where);
            DeleteDenied(Next(), mode, where, sourceInEnv: !toEnv);

            // M4: what a look up says when a second handle that only looks is there.
            pair = Next();
            var error = 0;
            SafeFileHandle? second = null;
            done = Attempt(pair, mode, new()
            {
                Move = true,
                BeforeRemove = () => error = Other.Open(pair.From.SeenPath, Native.FileReadAttributes, Other.All, out second),
            });
            var held = done.Lookup;
            second?.Dispose();
            Report(pair, mode, $"M4 second handle open at the delete ({where})", done,
                $"second handle: error {error}; while open: {held}; after it closed: {LookUp(pair.From)}", move: true);
        }
    }

    private string LookUp(Spot spot)
    {
        if (!_files.HoldFolder(spot.Seen, out var folder).Ok) return "folder not held";
        using (folder) return Lookup(Of(folder!), spot.Name);
    }

    /// <summary>M2: what another program can still do to a source that is held, and what the delete then does.</summary>
    private void SourceChanged(Pair pair, Mode mode, string change, string where)
    {
        var path = pair.From.SeenPath;
        var prepared = change == "write a named stream" ? "; " + Try("stream before", () => File.WriteAllText(path + ":kept", "before")) : "";
        var edit = NextGeneration();
        var could = "not reached";
        var done = Attempt(pair, mode, new()
        {
            Move = true,
            BeforeRemove = () => could = change switch
            {
                "open for write" => Other.TryOpen(path, Native.FileWriteData) is var error && error != 0 ? $"refused error {error}"
                    : Attempted(() => Content.Write(path, edit, pair.Size)),
                "write a named stream" => Attempted(() => File.WriteAllText(path + ":kept", "changed")),
                "add a named stream" => Attempted(() => File.WriteAllText(path + ":added", "new")),
                "set attributes and time" => Attempted(() =>
                {
                    File.SetAttributes(path, FileAttributes.Hidden);
                    File.SetLastWriteTimeUtc(path, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
                }),
                _ => Attempted(() => File.Move(path, path + ".away")),
            },
        });
        var away = change == "rename" ? "; under the new name: " + SourceColumn(pair.From.Path + ".away") : "";
        var lost = could == "possible" && done.Removed ? "; the CHANGE IS LOST" : "";
        Report(pair, mode, $"M2 {change} before the delete ({where})", done,
            $"{could}{prepared}{lost}{away}; after delete and close: {done.Lookup}", move: true);
    }

    private void MappedBefore(Pair pair, Mode mode, string where)
    {
        var edit = NextGeneration();
        var written = false;
        Outcome done;
        string mapped;
        Mapping? view = null;
        try
        {
            mapped = Value("mapping", () =>
            {
                view = new Mapping(pair.From.SeenPath);
                return "made";
            });
            done = Attempt(pair, mode, new()
            {
                Move = true,
                BeforeRemove = () =>
                {
                    view?.Write(0, Content.Bytes(edit, pair.Size));
                    written = view is not null;
                },
            });
        }
        finally { view?.Dispose(); }
        var lost = written && done.Removed ? "; wrote through the view, the CHANGE IS LOST" : "";
        Report(pair, mode, $"M2 writable view made before step 1 ({where})", done, $"{mapped}{lost}", move: true);
    }

    /// <summary>M3: what stands in the way of the delete itself.</summary>
    private void RemovalFails(Pair pair, Mode mode, string what, string where)
    {
        if (what == "image mapping")
        {
            // Only a program can be mapped as one. Its bytes stand for the new generation.
            var program = File.ReadAllBytes(Path.Combine(Environment.SystemDirectory, "whoami.exe"));
            Content.Register(program, pair.New);
            File.WriteAllBytes(pair.From.Path, program);
        }
        IDisposable? other = null;
        var made = "not reached";
        Outcome done;
        var after = "";
        try
        {
            done = Attempt(pair, mode, new()
            {
                Move = true,
                BeforeRemove = () =>
                {
                    switch (what)
                    {
                        case "read-only source":
                            File.SetAttributes(pair.From.Path, FileAttributes.ReadOnly);
                            made = "set";
                            break;
                        case "another reader":
                            var error = Other.Open(pair.From.SeenPath, Native.FileReadData, Other.All, out var handle);
                            other = handle;
                            made = error == 0 ? "opened" : $"refused error {error}";
                            break;
                        default:
                            made = Value("view", () =>
                            {
                                other = new View(pair.From.SeenPath, what == "image mapping");
                                return "made";
                            });
                            break;
                    }
                },
            });
            if (other is not null)
            {
                after = $"; while held: {done.Lookup}";
                other.Dispose();
                other = null;
                after += $", after it closed: {LookUp(pair.From)}";
            }
        }
        finally { other?.Dispose(); }
        Report(pair, mode, $"M3 {what} ({where})", done, $"{made}; after delete and close: {done.Lookup}{after}", move: true);
        if (File.Exists(pair.From.Path)) File.SetAttributes(pair.From.Path, FileAttributes.Normal);
    }

    private void DeleteDenied(Pair pair, Mode mode, string where, bool sourceInEnv)
    {
        if (sourceInEnv && !Place.HasPermissions)
        {
            Line(Name(mode), $"M3 delete denied ({where})", "no permissions here", "-", "-", "-", "");
            return;
        }
        Outcome done;
        using (new Denied(pair.From)) done = Attempt(pair, mode, new() { Move = true });
        Report(pair, mode, $"M3 delete denied on the source ({where})", done,
            done.Temp is null ? "stopped before anything was written" : "something was written first", move: true);
    }

    /// <summary>A file mapped to be read, as data or as a program, with only the view left open.</summary>
    private sealed partial class View : IDisposable
    {
        private nint _view;

        public View(string path, bool image)
        {
            const uint readOnly = 0x02, asImage = 0x0100_0000, mapRead = 0x0004;
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var section = CreateFileMappingW(file, 0, image ? readOnly | asImage : readOnly, 0, 0, 0);
            if (section == 0) throw new IOException($"No mapping: error {Marshal.GetLastPInvokeError()}");
            _view = MapViewOfFile(section, mapRead, 0, 0, 0);
            var error = Marshal.GetLastPInvokeError();
            CloseHandle(section);
            if (_view == 0) throw new IOException($"No view: error {error}");
        }

        public void Dispose()
        {
            if (_view != 0) UnmapViewOfFile(_view);
            _view = 0;
        }

        [LibraryImport("kernel32", SetLastError = true)]
        private static partial nint CreateFileMappingW(SafeFileHandle file, nint security, uint protect, uint sizeHigh, uint sizeLow, nint name);
        [LibraryImport("kernel32", SetLastError = true)]
        private static partial nint MapViewOfFile(nint section, uint access, uint offsetHigh, uint offsetLow, nuint bytes);
        [LibraryImport("kernel32")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UnmapViewOfFile(nint view);
        [LibraryImport("kernel32")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint handle);
    }
}

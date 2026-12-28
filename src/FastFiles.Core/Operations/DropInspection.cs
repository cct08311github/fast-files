using System.Collections.Immutable;
using System.Runtime.Versioning;

namespace FastFiles.Core.Operations;

/// <summary>Read-only evidence from one whole drop. No live handles, consent or permission to change files.</summary>
internal sealed class DropInspection
{
    private DropInspection(ExplorerDrop drop, Place source, Place target, ImmutableArray<ItemStamp> files) =>
        (Drop, Source, Target, Files) = (drop, source, target, files);

    // During inspection every selected main stream remains held. Limit handles independently of the wire format.
    internal const int HandleLimit = 1024;
    internal ExplorerDrop Drop { get; }
    internal Place Source { get; }
    internal Place Target { get; }
    internal ImmutableArray<ItemStamp> Files { get; }

    internal sealed record Place(string Folder, string Device, Guid Volume, ItemStamp Stamp)
    {
        internal static Place Of(FixedDirectory folder) => new(folder.Folder, folder.Device, folder.Volume, folder.Original);
        internal bool SameObject(Place other) =>
            Folder == other.Folder && Device == other.Device && Volume == other.Volume
            && !Stamp.Id.OnServer && !other.Stamp.Id.OnServer && Stamp.Id.IsSameAs(other.Stamp.Id);
        public override string ToString() => nameof(Place);
    }

    internal static bool CanInspect(ExplorerDrop? drop, string? target, CancellationToken stop) =>
        !stop.IsCancellationRequested && drop is not null && drop.Names.Length is > 0 and <= HandleLimit
        && target is not null && !target.Contains('/') && (target.Length == 3 || !target.EndsWith('\\'))
        && PreviewFile.LocalPath(target) && CopyText.IsSafe(target) && SafeNames.Shown(target) == target
        && !target.Equals(drop.Folder, StringComparison.OrdinalIgnoreCase);

    internal static DropInspection? Inspect(ExplorerDrop? drop, string? target, CancellationToken stop,
        Action<int>? checking = null)
    {
        var captured = WithFiles(drop, target, null, stop, static (now, _, _) => now, out var restored, checking);
        return restored && !stop.IsCancellationRequested ? captured : null;
    }

    // Keep all guards and the thread mode through the synchronous action, never across a user prompt.
    // Once the action starts its outcome must survive cancellation and restoration errors.
    internal static T? WithFiles<T>(ExplorerDrop? drop, string? target, DropInspection? expected,
        CancellationToken stop, Func<DropInspection, FixedDirectory, FixedDirectory, T?> use, out bool restored,
        Action<int>? checking = null, Action? restoreFailed = null)
        where T : class
    {
        // A refusal is not restored either, but changes nothing: only restoreFailed says that the thread's mode
        // could not be put back.
        restored = false;
        if (!typeof(T).IsSealed || typeof(Task).IsAssignableFrom(typeof(T)))
            throw new ArgumentException("A sealed synchronous result is required.", nameof(use));
        if (!CanInspect(drop, target, stop) || !OperatingSystem.IsWindows()) return null;
        var started = false;
        try
        {
            const sbyte expose = 2;
            var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(expose);
            if (previous < 0) return null;
            try
            {
                return Capture<T>(drop!, target!, stop, checking, (now, from, to) =>
                {
                    if (expected is not null && !expected.Matches(now) || stop.IsCancellationRequested) return null;
                    started = true;
                    return use(now, from, to);
                });
            }
            finally
            {
                restored = Native.RtlSetThreadPlaceholderCompatibilityMode(previous) == expose;
                if (!restored) restoreFailed?.Invoke();
            }
        }
        catch (Exception error) when (!started && (error is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or EntryPointNotFoundException or NotSupportedException))
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static T? Capture<T>(ExplorerDrop drop, string target, CancellationToken stop, Action<int>? checking,
        Func<DropInspection, FixedDirectory, FixedDirectory, T?> use) where T : class
    {
        checking?.Invoke(0); // Windows tests only. Zero is before the first file system call.
        using var from = FixedDirectory.Open(drop.Folder, stop);
        if (from is null) return null;
        using var to = FixedDirectory.Open(target, stop);
        if (to is null || from.Original.Id.MayBeSameAs(to.Original.Id)
            || DropRows.Read(from, drop, stop) is not { } rows) return null;
        var files = ImmutableArray.CreateBuilder<ItemStamp>(rows.Length);
        var unique = new HashSet<FileIdentity>(rows.Length);
        var held = new WindowsFileSystem.Held?[rows.Length];
        try
        {
            for (var i = 0; i < rows.Length; i++)
            {
                held[i] = from.OpenFile(rows[i], stop, out var stamp);
                if (held[i] is null || stamp is null || !unique.Add(stamp.Id)) return null;
                files.Add(stamp);
                checking?.Invoke(i + 1);
            }
            for (var i = 0; i < held.Length; i++)
                if (stop.IsCancellationRequested || !from.Matches(held[i]!, rows[i].Name, files[i])) return null;
            if (!from.Current() || !to.Current() || stop.IsCancellationRequested) return null;
            var now = new DropInspection(drop, Place.Of(from), Place.Of(to), files.MoveToImmutable());
            return use(now, from, to);
        }
        finally
        {
            foreach (var item in held) item?.Dispose();
        }
    }

    // Reopening never authorises a later open. The engine must also check the held objects at execution.
    internal bool Current(CancellationToken stop) =>
        Inspect(Drop, Target.Folder, stop) is { } now && Matches(now);

    internal bool Matches(DropInspection now) =>
        ReferenceEquals(Drop, now.Drop) && Source.SameObject(now.Source) && Target.SameObject(now.Target)
        && now.Source.Stamp == Source.Stamp && now.Target.Stamp == Target.Stamp
        && SameFiles(Files.AsSpan(), now.Files.AsSpan());

    // FileIdentity.Equals deliberately ignores server access. Drop comparisons must check it separately.
    internal static bool SameFiles(ReadOnlySpan<ItemStamp> expected, ReadOnlySpan<ItemStamp> actual)
    {
        if (expected.Length is 0 or > HandleLimit || expected.Length != actual.Length) return false;
        var unique = new HashSet<FileIdentity>(expected.Length);
        for (var i = 0; i < expected.Length; i++)
            if (!unique.Add(expected[i].Id) || !expected[i].Id.IsSameAs(actual[i].Id) || expected[i].Id.OnServer || actual[i].Id.OnServer
                || expected[i] != actual[i]) return false;
        return true;
    }
}

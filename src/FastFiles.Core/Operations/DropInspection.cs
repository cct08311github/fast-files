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
        if (!CanInspect(drop, target, stop) || !OperatingSystem.IsWindows()) return null;
        try
        {
            const sbyte expose = 2;
            var previous = Native.RtlSetThreadPlaceholderCompatibilityMode(expose);
            if (previous < 0) return null;
            bool restored;
            DropInspection? result;
            try { result = Capture(drop!, target!, stop, checking); }
            finally { restored = Native.RtlSetThreadPlaceholderCompatibilityMode(previous) == expose; }
            return restored && !stop.IsCancellationRequested ? result : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or EntryPointNotFoundException or NotSupportedException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static DropInspection? Capture(ExplorerDrop drop, string target, CancellationToken stop, Action<int>? checking)
    {
        checking?.Invoke(0); // Windows tests only. Zero is before the first file system call.
        using var from = FixedDirectory.Open(drop.Folder, stop);
        if (from is null) return null;
        using var to = FixedDirectory.Open(target, stop);
        if (to is null || from.Original.Id.MayBeSameAs(to.Original.Id)
            || DropRows.Read(from, drop, stop) is not { } rows) return null;
        var files = ImmutableArray.CreateBuilder<ItemStamp>(rows.Length);
        var held = new WindowsFileSystem.Held?[rows.Length];
        try
        {
            for (var i = 0; i < rows.Length; i++)
            {
                held[i] = from.OpenFile(rows[i], stop, out var stamp);
                if (held[i] is null || stamp is null) return null;
                files.Add(stamp);
                checking?.Invoke(i + 1);
            }
            for (var i = 0; i < held.Length; i++)
                if (stop.IsCancellationRequested || !from.Matches(held[i]!, rows[i].Name, files[i])) return null;
            if (!from.Current() || !to.Current() || stop.IsCancellationRequested) return null;
            return new DropInspection(drop, Place.Of(from), Place.Of(to), files.MoveToImmutable());
        }
        finally
        {
            foreach (var item in held) item?.Dispose();
        }
    }

    // Reopening never authorises a later open. The engine must also check the held objects at execution.
    internal bool Current(CancellationToken stop) =>
        Inspect(Drop, Target.Folder, stop) is { } now && Source.SameObject(now.Source) && Target.SameObject(now.Target)
        && now.Source.Stamp == Source.Stamp && now.Target.Stamp == Target.Stamp
        && now.Files.AsSpan().SequenceEqual(Files.AsSpan());
}

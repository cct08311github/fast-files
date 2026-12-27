using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace FastFiles.Core.Operations;

/// <summary>Untrusted names only. A drive letter proves neither locality nor the identity of any file.</summary>
internal sealed class ExplorerDrop
{
    // Limit the input independently of the number of files. The native caller can check before copying.
    internal const int MaxBytes = 8 * 1024 * 1024;
    private const int Header = 20, MaxPadding = 4096, PathLimit = 260;

    private ExplorerDrop(string folder, ImmutableArray<string> names) => (Folder, Names) = (folder, names);

    internal string Folder { get; }
    internal ImmutableArray<string> Names { get; }

    /// <summary>Read one complete, bounded Unicode DROPFILES snapshot. Never consult the file system.</summary>
    internal static ExplorerDrop? Read(ReadOnlySpan<byte> bytes)
    {
        if (!BitConverter.IsLittleEndian || bytes.Length is < Header or > MaxBytes || bytes.Length % 2 != 0) return null;
        // pFiles is a byte offset. Ignore the drop point and fNC. Require a Unicode list at an aligned offset.
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (offset < Header || offset > Header + MaxPadding || offset > bytes.Length || offset % 2 != 0
            || BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]) != 1) return null;
        var gap = (int)offset - Header;
        if (bytes.Slice(Header, gap).ContainsAnyExcept((byte)0)) return null;

        // Check the terminator, allocation padding and item count before allocating strings or collections.
        var text = MemoryMarshal.Cast<byte, char>(bytes[(int)offset..]);
        var end = text.IndexOf("\0\0".AsSpan());
        if (end <= 0 || text[0] == '\0') return null;
        var tail = text[(end + 2)..];
        if (gap + 2 * tail.Length > MaxPadding || tail.ContainsAnyExcept('\0')) return null;
        var paths = text[..end];
        var count = 0;
        foreach (var range in paths.Split('\0'))
        {
            // The shortest possible name with its drive and root separator is four code units.
            if (paths[range].Length is < 4 or >= PathLimit || ++count > Launching.MenuLimit) return null;
        }

        string? folder = null;
        var names = ImmutableArray.CreateBuilder<string>(count);
        var distinct = new HashSet<string>(count, StringComparer.OrdinalIgnoreCase);
        foreach (var range in paths.Split('\0'))
        {
            var path = paths[range];
            if (path.Length >= PathLimit || names.Count == count) return null;
            var slash = path.LastIndexOf('\\');
            if (slash < 2 || path[slash - 1] == '\\') return null;
            // Only a drive root keeps the separator. Do not normalise even the spelling of the drive.
            var parent = path[..(slash == 2 ? 3 : slash)];
            if (folder is null)
            {
                folder = parent.ToString();
                if (folder.Contains('/') || !PreviewFile.LocalPath(folder)
                    || folder.Length > 3 && !folder[3..].Split('\\').All(Allowed)) return null;
            }
            else if (!parent.SequenceEqual(folder)) return null;

            var name = path[(slash + 1)..].ToString();
            if (!Allowed(name) || !distinct.Add(name)) return null;
            names.Add(name);
        }
        return folder is null || names.Count != count ? null : new ExplorerDrop(folder, names.MoveToImmutable());
    }

    private static bool Allowed(string name) =>
        Launching.CanSendName(name) && CopyText.IsSafe(name) && SafeNames.Shown(name) == name;
}

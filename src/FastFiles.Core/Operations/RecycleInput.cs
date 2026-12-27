using System.Globalization;
using System.Text;

namespace FastFiles.Core.Operations;

/// <summary>
/// One candidate for inspection, never permission to delete. Both executables compile this file.
/// No drive, policy, capacity or confirmation claims are accepted over the wire.
/// </summary>
internal sealed partial class RecycleInput
{
    private RecycleInput() { }

    internal string Folder { get; private init; } = "";
    internal Guid VolumeId { get; private init; }
    internal ulong Volume { get; private init; }
    internal UInt128 FolderId { get; private init; }
    internal string Name { get; private init; } = "";
    internal UInt128 FileId { get; private init; }
    internal long Size { get; private init; }
    internal long Modified { get; private init; }
    internal long Created { get; private init; }
    internal long Changed { get; private init; }
    internal FileAttributes Attributes { get; private init; }

    private static readonly UTF8Encoding Utf8 = new(false, true);

    // One drive path in its exact spelling. Count the separator once, including at a drive root.
    private bool Valid()
    {
        if (Folder.Length is < 3 or >= 260 || !char.IsAsciiLetter(Folder[0]) || Folder[1] != ':' || Folder[2] != '\\'
            || Folder.Contains('/') || Folder.Contains(@"\\", StringComparison.Ordinal)
            || Folder.Length > 3 && Folder[^1] == '\\' || !Launching.CanSendFolder(Folder)
            || !Launching.CanSendName(Name) || Folder.Length + (Folder.Length == 3 ? 0 : 1) + Name.Length >= 260
            || HasLayoutControl(Folder) || HasLayoutControl(Name)) return false;

        // A single ordinary file. Reject unknown attributes as well as links, placeholders and protected files.
        const FileAttributes allowed = FileAttributes.Archive | FileAttributes.NotContentIndexed;
        return VolumeId != Guid.Empty && Volume is not (0 or ulong.MaxValue) && FolderId != 0 && FolderId != UInt128.MaxValue
            && FileId != 0 && FileId != UInt128.MaxValue && FileId != FolderId
            && Size >= 0 && ValidTime(Modified) && ValidTime(Created) && ValidTime(Changed)
            && (Attributes == FileAttributes.Normal || Attributes != 0 && (Attributes & ~allowed) == 0);
    }

    private static bool ValidTime(long time) => time > DateTime.FromFileTimeUtc(0).Ticks && time <= DateTime.MaxValue.Ticks;

    private static bool HasLayoutControl(string text)
    {
        foreach (var rune in text.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator) return true;
        return false;
    }

    // Each ID has 16 hexadecimal digits for the volume and 32 for the object. Times are UTC ticks.
    private string Wire() => FormattableString.Invariant(
        $"{Folder}\0{Volume:X16}{FolderId:X32}\0{Name}\0{Volume:X16}{FileId:X32}\0{Size}\0{Modified}\0{Created}\0{Changed}\0{(int)Attributes}\0{VolumeId:N}\0");

    internal byte[] Encode() => Utf8.GetBytes(Wire());

    // At most 259 UTF-16 units at three bytes each, two 48-digit IDs, five numbers, a volume GUID and ten NULs.
    // Read one byte past that budget to reject an oversized or concatenated request before decoding.
    internal static RecycleInput? Read(Stream source)
    {
        try
        {
            Span<byte> bytes = stackalloc byte[1025];
            var length = source.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length == bytes.Length) return null;
            var text = Utf8.GetString(bytes[..length]);
            var parts = text.Split('\0', 12);
            var culture = CultureInfo.InvariantCulture;
            const NumberStyles hex = NumberStyles.AllowHexSpecifier, number = NumberStyles.None;
            if (parts is not [var folder, { Length: 48 } parent, var name, { Length: 48 } item,
                    var size, var modified, var created, var changed, var attributes, var volumeId, ""]
                || !Guid.TryParseExact(volumeId, "N", out var id)
                || !ulong.TryParse(parent.AsSpan(0, 16), hex, culture, out var volume)
                || !UInt128.TryParse(parent.AsSpan(16), hex, culture, out var folderId)
                || !UInt128.TryParse(item.AsSpan(16), hex, culture, out var fileId)
                || !long.TryParse(size, number, culture, out var bytesInFile)
                || !long.TryParse(modified, number, culture, out var written)
                || !long.TryParse(created, number, culture, out var made)
                || !long.TryParse(changed, number, culture, out var change)
                || !int.TryParse(attributes, number, culture, out var flags)) return null;

            var candidate = new RecycleInput
            {
                Folder = folder, Volume = volume, VolumeId = id, FolderId = folderId, Name = name, FileId = fileId,
                Size = bytesInFile, Modified = written, Created = made, Changed = change, Attributes = (FileAttributes)flags,
            };
            // Check both volume numbers, the exact spelling of every number and the final terminator.
            return candidate.Valid() && candidate.Wire() == text ? candidate : null;
        }
        catch (Exception e) when (e is DecoderFallbackException or IOException or ObjectDisposedException
            or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

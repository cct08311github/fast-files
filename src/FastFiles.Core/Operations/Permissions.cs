using System.Buffers.Binary;

namespace FastFiles.Core.Operations;

/// <summary>One line of an access list. The flags are those of Windows, such as "inherited by files".</summary>
internal sealed record Ace(bool Deny, byte Flags, uint Mask, string Sid);

/// <summary>The owner and access list of a file or folder, as far as the warning about a move needs them.</summary>
internal sealed record AccessList(string Owner, IReadOnlyList<Ace> Aces)
{
    public const byte ObjectInherit = 0x1, ContainerInherit = 0x2, InheritOnly = 0x8;
    /// <summary>S-1-3-0, which in an inherited line stands for whoever owns the item.</summary>
    public static readonly string CreatorOwner = Convert.ToHexString([1, 1, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0]);

    /// <summary>
    /// Reads an ACL as Windows stores it: an ACL header of 8 bytes, then entries of type, flags, size, mask and SID.
    /// Null when an entry is of a kind other than allow or deny, because then what is allowed is not known.
    /// </summary>
    public static AccessList? Read(ReadOnlySpan<byte> owner, ReadOnlySpan<byte> acl)
    {
        if (acl.Length < 8) return null;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(acl[4..]);
        var aces = new List<Ace>(count);
        var rest = acl[8..];
        for (var i = 0; i < count; i++)
        {
            if (rest.Length < 16 || rest[0] > 1) return null;
            var size = BinaryPrimitives.ReadUInt16LittleEndian(rest[2..]);
            if (size < 16 || size > rest.Length || 8 + 8 + 4 * rest[9] > size) return null;
            aces.Add(new Ace(rest[0] == 1, rest[1], BinaryPrimitives.ReadUInt32LittleEndian(rest[4..]),
                Convert.ToHexString(rest.Slice(8, 8 + 4 * rest[9]))));
            rest = rest[size..];
        }
        return new AccessList(Convert.ToHexString(owner), aces);
    }

    // The rights "all", "read", "write" and "run" in the terms of files.
    private static uint Specific(uint mask) =>
        (mask & 0x0FFF_FFFF)
        | ((mask & 0x1000_0000) != 0 ? 0x001F_01FFu : 0) | ((mask & 0x8000_0000) != 0 ? 0x0012_0089u : 0)
        | ((mask & 0x4000_0000) != 0 ? 0x0012_0116u : 0) | ((mask & 0x2000_0000) != 0 ? 0x0012_00A0u : 0);

    private static Dictionary<string, uint> Sum(IEnumerable<Ace> aces, bool deny, string owner) =>
        aces.Where(a => a.Deny == deny).GroupBy(a => a.Sid == CreatorOwner ? owner : a.Sid)
            .ToDictionary(g => g.Key, g => g.Aggregate(0u, (sum, a) => sum | Specific(a.Mask)));

    /// <summary>
    /// Whether an item moved into a folder keeps rights that a new item there would not get, or lacks a refusal that it
    /// would get. True when either list is not known, so it errs towards warning. Groups inside groups, the rights of
    /// a share and deeper items with lists of their own are not looked at.
    /// </summary>
    public static bool MayKeepMore(AccessList? item, AccessList? folder, bool isFolder)
    {
        if (item is null || folder is null) return true;
        var has = item.Aces.Where(a => (a.Flags & InheritOnly) == 0).ToList();
        var inherited = folder.Aces.Where(a => (a.Flags & (isFolder ? ContainerInherit : ObjectInherit)) != 0).ToList();
        var (allowed, would) = (Sum(has, false, item.Owner), Sum(inherited, false, item.Owner));
        var (denied, wouldDeny) = (Sum(has, true, item.Owner), Sum(inherited, true, item.Owner));
        return allowed.Any(a => (a.Value & ~would.GetValueOrDefault(a.Key)) != 0)
            || wouldDeny.Any(d => (d.Value & ~denied.GetValueOrDefault(d.Key)) != 0);
    }
}

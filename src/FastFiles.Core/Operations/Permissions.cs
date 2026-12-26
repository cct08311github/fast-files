using System.Buffers.Binary;

namespace FastFiles.Core.Operations;

/// <summary>One line of an access list. The flags are those of Windows, such as "inherited by files".</summary>
internal sealed record Ace(bool Deny, byte Flags, uint Mask, string Sid);

/// <summary>
/// Who is making new items here: the user, and the owner that Windows gives what this program makes, which for an
/// elevated program is the group of administrators.
/// </summary>
internal readonly record struct Account(string User, string Owner);

/// <summary>The owner and access list of a file or folder, as far as the warning about a move needs them.</summary>
internal sealed record AccessList(string Owner, IReadOnlyList<Ace> Aces)
{
    /// <summary>The same owner and the same lines in the same order.</summary>
    public bool SameAs(AccessList? other) => other is not null && Owner == other.Owner && Aces.SequenceEqual(other.Aces);

    public const byte ObjectInherit = 0x1, ContainerInherit = 0x2, NoPropagate = 0x4, InheritOnly = 0x8, Inherited = 0x10;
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

    private const uint FullControl = 0x001F_01FF;

    /// <summary>
    /// Whether an item moved into a folder keeps rights that a new item there would not get, or lacks a refusal that it
    /// would get. A folder is compared also in what it passes on. CREATOR OWNER stands for the owner that a new item
    /// gets. True also for an owner who could not change the list of a new item there, for a list with an allow before
    /// a refusal, and when anything is not known, so it errs towards warning. Groups inside groups, the rights of a
    /// share and deeper items with lists of their own are not looked at.
    /// </summary>
    public static bool MayKeepMore(AccessList? item, AccessList? folder, bool isFolder, Account? me)
    {
        if (item is null || folder is null || me is not { } maker) return true;
        var itself = isFolder ? ContainerInherit : ObjectInherit;
        var given = folder.Aces.Where(a => (a.Flags & itself) != 0).ToList();
        // The owner can always change the list, which adds nothing for one who gets full control there anyway. An elevated
        // program makes things owned by the administrators, so there the user as owner counts like anybody else.
        if (item.Owner != maker.Owner
            && (Sum(given, false, maker.Owner).GetValueOrDefault(item.Owner) != FullControl
                || given.Any(a => a.Deny && a.Sid == item.Owner))) return true;
        // Windows goes down the list in its order, so an allow can get there before a refusal that a new item would
        // have first. Lists inherited over several levels have that too.
        var allowed = false;
        foreach (var ace in item.Aces)
        {
            if (!ace.Deny) allowed = true;
            else if (allowed) return true;
        }
        if (More(item.Aces.Where(a => (a.Flags & InheritOnly) == 0), given, maker.Owner)) return true;
        if (!isFolder) return false;
        // What files and folders made in it later would get, compared with what the new place would have it pass on.
        foreach (var kind in (ReadOnlySpan<byte>)[ObjectInherit, ContainerInherit])
            if (More(item.Aces.Where(a => (a.Flags & kind) != 0),
                folder.Aces.Where(a => (a.Flags & kind) != 0 && (a.Flags & NoPropagate) == 0), maker.Owner))
                return true;
        return false;
    }

    private static bool More(IEnumerable<Ace> has, IEnumerable<Ace> would, string me)
    {
        var (mine, theirs) = (has.ToList(), would.ToList());
        var (allowed, allow) = (Sum(mine, false, me), Sum(theirs, false, me));
        var (denied, deny) = (Sum(mine, true, me), Sum(theirs, true, me));
        return allowed.Any(a => (a.Value & ~allow.GetValueOrDefault(a.Key)) != 0)
            || deny.Any(d => (d.Value & ~denied.GetValueOrDefault(d.Key)) != 0);
    }
}

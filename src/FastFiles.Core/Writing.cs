namespace FastFiles.Core;

/// <summary>
/// Names as they are written, apart from upper and lower case and from full and half width. Unlike
/// <see cref="FindFolding"/> it keeps every character variant, simplified or compatibility, apart.
/// </summary>
internal sealed class Writing : IEqualityComparer<string>
{
    public static readonly Writing Comparer = new();

    private static char Plain(char c) => char.ToUpperInvariant(c switch
    {
        >= '\uFF01' and <= '\uFF5E' => (char)(c - 0xFEE0),
        '\u3000' => ' ',
        _ => c,
    });

    public bool Equals(string? a, string? b)
    {
        if (a is null || b is null || a.Length != b.Length) return a == b;
        for (var i = 0; i < a.Length; i++)
            if (Plain(a[i]) != Plain(b[i])) return false;
        return true;
    }

    public int GetHashCode(string name)
    {
        var hash = new HashCode();
        foreach (var c in name) hash.Add(Plain(c));
        return hash.ToHashCode();
    }
}

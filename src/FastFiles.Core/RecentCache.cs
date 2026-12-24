using System.Diagnostics.CodeAnalysis;

namespace FastFiles.Core;

/// <summary>
/// Keeps what was used lately and throws the rest away a little at a time, because disposing thousands of things at
/// once makes the program stop for a moment. There are two groups: what was used since the last turn, and what was
/// not. At a turn the second group is disposed.
/// </summary>
public sealed class RecentCache<TKey, TValue>(int limit)
    where TKey : notnull
    where TValue : class, IDisposable
{
    private Dictionary<TKey, TValue> _recent = [], _older = [];

    public bool TryGet(TKey key, [NotNullWhen(true)] out TValue? value)
    {
        if (_recent.TryGetValue(key, out value)) return true;
        if (!_older.Remove(key, out value)) return false;
        _recent.Add(key, value);
        return true;
    }

    /// <summary>Only after <see cref="TryGet"/> found nothing.</summary>
    public void Add(TKey key, TValue value) => _recent.Add(key, value);

    /// <summary>
    /// Call only when nothing that was got before is still needed until it is got again. Everything used since the
    /// last call stays, however much it is.
    /// </summary>
    public void Trim()
    {
        if (_recent.Count <= limit) return;
        DisposeAll(_older);
        (_recent, _older) = (_older, _recent);
    }

    public void Clear()
    {
        DisposeAll(_recent);
        DisposeAll(_older);
    }

    private static void DisposeAll(Dictionary<TKey, TValue> values)
    {
        foreach (var value in values.Values) value.Dispose();
        values.Clear();
    }
}

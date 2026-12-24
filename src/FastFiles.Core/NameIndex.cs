using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.InteropServices;

namespace FastFiles.Core;

/// <summary>All names below one folder, for searching. Names lie behind each other in blocks, which needs little memory.</summary>
public sealed class NameIndex
{
    private const int BlockSize = 1 << 16;
    private readonly List<char[]> _blocks = [];
    private readonly List<int> _firsts = [];
    private int _used = BlockSize;
    private readonly List<(int Block, ushort Start, ushort Length, int Parent)> _names = [];
    private readonly string _root;

    public NameIndex(string root) => _root = root;

    public int Count => _names.Count;

    /// <summary>Folders that could not be read.</summary>
    public int Skipped { get; private set; }

    /// <summary>Adds a name below another one, or below the root when the parent is -1. Returns its number.</summary>
    public int Add(ReadOnlySpan<char> name, int parent)
    {
        // A zero, which no name has, stands behind each name, so that nothing is found across two names.
        if (_used + name.Length + 1 > BlockSize)
        {
            _firsts.Add(_names.Count);
            _blocks.Add(new char[BlockSize]);
            _used = 0;
        }
        name.CopyTo(_blocks[^1].AsSpan(_used));
        _names.Add((_blocks.Count - 1, (ushort)_used, checked((ushort)name.Length), parent));
        _used += name.Length + 1;
        return _names.Count - 1;
    }

    /// <summary>Reads all folders below the root. Never follows links, because they can lead in circles.</summary>
    public static NameIndex Build(string root, Action<int>? progress, CancellationToken stop)
    {
        var index = new NameIndex(root);
        var options = new EnumerationOptions { BufferSize = 1 << 16, AttributesToSkip = 0, IgnoreInaccessible = false };
        var waiting = new Stack<(string Folder, int Number)>();
        waiting.Push((root, -1));
        while (waiting.TryPop(out var next))
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                foreach (var folder in new FileSystemEnumerable<(string Path, int Number)>(next.Folder,
                    (ref FileSystemEntry e) => (e.ToFullPath(), index._names.Count - 1), options)
                {
                    ShouldIncludePredicate = (ref FileSystemEntry e) =>
                    {
                        index.Add(e.FileName, next.Number);
                        return e.IsDirectory && (e.Attributes & FileAttributes.ReparsePoint) == 0;
                    },
                }) waiting.Push(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                index.Skipped++;
            }
            progress?.Invoke(index.Count);
        }
        return index;
    }

    /// <summary>
    /// The numbers of all names that match. Looks for the longest word in whole blocks, which is many times faster than
    /// name by name, and then for the other words only in the names it was found in.
    /// </summary>
    public int[] Search(NameFilter filter)
    {
        if (filter.LongestWord is not { } word) return [];
        // The general way to ignore upper and lower case is slow for single letters and for Chinese, which has no case.
        var caseless = word.All(c => c >= '\u2E80' && c < '\uA000' || c < 128 && !char.IsAsciiLetter(c));
        var letter = word.Length == 1 && char.IsAsciiLetter(word[0]);
        var (lower, upper) = (char.ToLowerInvariant(word[0]), char.ToUpperInvariant(word[0]));
        var values = caseless || letter ? null : SearchValues.Create([word], StringComparison.OrdinalIgnoreCase);
        return NameFilter.Collect(_blocks.Count, 8, (from, to, found) =>
        {
            var names = CollectionsMarshal.AsSpan(_names);
            for (var block = from; block < to; block++)
            {
                var text = _blocks[block].AsSpan();
                var number = _firsts[block];
                var end = block + 1 < _blocks.Count ? _firsts[block + 1] : names.Length;
                for (var at = 0; at < text.Length;)
                {
                    var rest = text[at..];
                    var hit = caseless ? rest.IndexOf(word) : letter ? rest.IndexOfAny(lower, upper) : rest.IndexOfAny(values!);
                    if (hit < 0) break;
                    hit += at;
                    while (number < end && names[number].Start + names[number].Length <= hit) number++;
                    if (number == end) break;
                    ref readonly var name = ref names[number];
                    at = name.Start + name.Length;
                    if (hit >= name.Start && (filter.IsOneWord || filter.Matches(text.Slice(name.Start, name.Length)))) found.Add(number);
                }
            }
        });
    }

    public string NameOf(int number)
    {
        var (block, start, length, _) = _names[number];
        return new string(_blocks[block], start, length);
    }

    public string PathOf(int number)
    {
        var parts = new Stack<string>();
        for (var i = number; i >= 0; i = _names[i].Parent) parts.Push(NameOf(i));
        return Path.Combine([_root, .. parts]);
    }
}

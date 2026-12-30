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
    // Separate from the location so that the location records need no extra padding.
    private readonly List<bool> _folders = [];
    private readonly string _root;

    public NameIndex(string root) => _root = root;

    public int Count => _names.Count;

    /// <summary>Folders that could not be read.</summary>
    public int Skipped { get; private set; }

    /// <summary>Adds a name below another one, or below the root when the parent is -1. Returns its number.</summary>
    public int Add(ReadOnlySpan<char> name, int parent, bool folder = false)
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
        _folders.Add(folder);
        _used += name.Length + 1;
        return _names.Count - 1;
    }

    /// <summary>Reads all folders below the root. Never follows links, because they can lead in circles.</summary>
    public static NameIndex Build(string root, Action<int>? progress, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        // Bind both enumeration and PathOf to the same absolute root, including when it contained "." or "..".
        try { root = Path.GetFullPath(root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new NameIndex(root) { Skipped = 1 };
        }
        if (!SafeNames.IsOrdinaryPath(root)) return new NameIndex(root) { Skipped = 1 };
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
                        stop.ThrowIfCancellationRequested();
                        var folder = e.IsDirectory;
                        index.Add(e.FileName, next.Number, folder);
                        return folder && (e.Attributes & FileAttributes.ReparsePoint) == 0;
                    },
                }) waiting.Push(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                index.Skipped++;
            }
            progress?.Invoke(index.Count);
        }
        stop.ThrowIfCancellationRequested();
        return index;
    }

    /// <summary>
    /// The numbers of all names that match. Folds a whole block at once and looks for the longest word in it, which is
    /// many times faster than name by name, and then for the other words only in the names it was found in.
    /// </summary>
    public int[] Search(NameFilter filter, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        if (filter.LongestWord is not { } word || word.Contains('\0')) return [];
        return NameFilter.Collect(_blocks.Count, 1, (from, to, found) =>
        {
            var names = CollectionsMarshal.AsSpan(_names);
            var folded = ArrayPool<char>.Shared.Rent(BlockSize);
            try
            {
                for (var block = from; block < to; block++)
                {
                    stop.ThrowIfCancellationRequested();
                    var number = _firsts[block];
                    var end = block + 1 < _blocks.Count ? _firsts[block + 1] : names.Length;
                    // Only up to the end of the last name; the rest of the block is unused.
                    var text = folded.AsSpan(0, names[end - 1].Start + names[end - 1].Length);
                    FindFolding.Fold(_blocks[block].AsSpan(0, text.Length), text);
                    for (var at = 0; at < text.Length;)
                    {
                        var hit = text[at..].IndexOf(word, StringComparison.Ordinal);
                        if (hit < 0) break;
                        hit += at;
                        while (number < end && names[number].Start + names[number].Length <= hit) number++;
                        if (number == end) break;
                        ref readonly var name = ref names[number];
                        at = name.Start + name.Length;
                        if (hit >= name.Start && (filter.IsOneWord || filter.MatchesFolded(text.Slice(name.Start, name.Length)))) found.Add(number);
                    }
                }
            }
            finally { ArrayPool<char>.Shared.Return(folded); }
        }, stop);
    }

    public bool IsFolder(int number) => _folders[number];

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

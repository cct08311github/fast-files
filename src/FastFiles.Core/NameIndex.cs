using System.IO.Enumeration;

namespace FastFiles.Core;

/// <summary>All names below one folder, for searching. Names lie behind each other in blocks, which needs little memory.</summary>
public sealed class NameIndex
{
    private const int BlockSize = 1 << 16;
    private readonly List<char[]> _blocks = [];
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
        if (_used + name.Length > BlockSize)
        {
            _blocks.Add(new char[BlockSize]);
            _used = 0;
        }
        name.CopyTo(_blocks[^1].AsSpan(_used));
        _names.Add((_blocks.Count - 1, (ushort)_used, checked((ushort)name.Length), parent));
        _used += name.Length;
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

    /// <summary>The numbers of all names that match.</summary>
    public int[] Search(NameFilter filter) => filter.IsEmpty ? [] : NameFilter.Collect(Count, (from, to, found) =>
    {
        var names = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_names);
        for (var i = from; i < to; i++)
        {
            ref readonly var name = ref names[i];
            if (filter.Matches(_blocks[name.Block].AsSpan(name.Start, name.Length))) found.Add(i);
        }
    });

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

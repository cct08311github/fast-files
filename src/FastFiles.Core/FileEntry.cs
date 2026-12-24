namespace FastFiles.Core;

/// <summary>One line of a folder. The time is UTC, in ticks.</summary>
public readonly record struct FileEntry(string Name, long Size, long Modified, FileAttributes Attributes)
{
    public bool IsFolder => (Attributes & FileAttributes.Directory) != 0;

    /// <summary>A junction, a symbolic link, or a file that only exists in the cloud.</summary>
    public bool IsLink => (Attributes & FileAttributes.ReparsePoint) != 0;

    public ReadOnlySpan<char> Extension => IsFolder ? default : Path.GetExtension(Name.AsSpan());
}

public enum SortColumn { Name, Extension, Size, Modified }

public readonly record struct SortOrder(SortColumn Column, bool Descending);

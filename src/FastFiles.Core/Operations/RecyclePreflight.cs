namespace FastFiles.Core.Operations;

// These observations must come from the held parent and its child, including their final DOS paths.
// Never infer a local drive from the spelling of the selected path, or trust policy data from a request.
internal sealed record RecycleObservation(string FolderPath, string FilePath, ItemStamp Folder, ItemStamp File,
    string Device, DriveType Drive, string FileSystem, bool? NoRecycleFiles, bool? Elevated, Guid VolumeId)
{
    public override string ToString() => nameof(RecycleObservation);
}

internal sealed partial class RecycleInput
{
    // Only a local preflight has these observations. A well-formed packet cannot stand in for one.
    private RecycleObservation? Original { get; init; }

    internal bool Matches(RecycleInput? received, Listing? listing, ReadOnlySpan<int> indexes, RecycleObservation? observed) =>
        Original is not null && received is { Original: null } && observed == Original
        && received.Wire() == Wire() && Preflight(listing, indexes, observed)?.Wire() == Wire();

    /// <summary>
    /// Bind one unambiguous listing row to the objects actually found. The listing has no file IDs.
    /// A successful comparison does not establish capacity, Windows warning behaviour or consent.
    /// </summary>
    internal static RecycleInput? Preflight(Listing? listing, ReadOnlySpan<int> indexes, RecycleObservation? observed)
    {
        if (listing is not { Complete: true, Problem: null } || indexes is not [var index]
            || Selection.From(listing, [index], out _) is not { Items: [{ HasCaseTwin: false }] } selection
            || observed is not { Drive: DriveType.Fixed, NoRecycleFiles: false, Elevated: false,
                Folder: { IsFolder: true, ReparseTag: 0, Links: 1, Id: { IsKnown: true, OnServer: false } },
                File: { Links: 1 } }
            || !PreviewFile.LocalVolume(observed.Device)
            || !string.Equals(observed.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)
            || observed.FolderPath != selection.Folder) return null;

        var parent = observed.Folder;
        var file = observed.File;
        const FileAttributes allowed = FileAttributes.Directory | FileAttributes.Archive | FileAttributes.NotContentIndexed;
        if ((parent.Attributes & ~allowed) != 0 || parent.Size != 0 || !ValidTime(parent.Created)
            || !ValidTime(parent.Modified) || !ValidTime(parent.Changed)
            || !PreviewFile.Matches(listing[index], file, null) || file.Id.Volume != parent.Id.Volume) return null;

        var candidate = new RecycleInput
        {
            Original = observed, Folder = selection.Folder, VolumeId = observed.VolumeId,
            Volume = parent.Id.Volume, FolderId = parent.Id.File,
            Name = selection.Items[0].Name, FileId = file.Id.File, Size = file.Size, Modified = file.Modified,
            Created = file.Created, Changed = file.Changed, Attributes = file.Attributes,
        };
        if (!candidate.Valid()) return null;
        var separator = candidate.Folder.Length == 3 ? "" : @"\";
        return observed.FilePath == candidate.Folder + separator + candidate.Name ? candidate : null;
    }
}

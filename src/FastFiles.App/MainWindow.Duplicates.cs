namespace FastFiles.App;

internal sealed partial class MainWindow
{
    // Made at the first use, and only one at a time. It can be open beside the find window.
    private DuplicatesWindow? _duplicates;

    private void OpenDuplicates()
    {
        if (!FindAllowed() || Program.Raised) return;
        if (_duplicates is { } open)
        {
            BringBack(open);
            return;
        }
        _duplicates = new DuplicatesWindow(_active.Folder, GoToFound, CopyFound);
        ShowSide(_duplicates, () => _duplicates = null);
    }
}

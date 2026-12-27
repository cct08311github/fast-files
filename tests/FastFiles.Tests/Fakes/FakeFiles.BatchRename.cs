using FastFiles.Core.Operations;

namespace FastFiles.Tests.Fakes;

internal sealed partial class FakeFiles
{
    internal Action? AfterRenameScan { get; set; }

    public bool ScanRenameNames(IHeld folder, RenameNames names, CancellationToken stop)
    {
        if (Lost(folder)) return false;
        foreach (var child in Of(folder).Children)
            if (stop.IsCancellationRequested || !names.Observe(child.Name)) return false;
        AfterRenameScan?.Invoke();
        return !stop.IsCancellationRequested;
    }

    internal IFileSystem? RenameScope { get; set; }
    internal int RenameFolderCalls { get; private set; }
    internal bool FailRenameSetup { get; set; }
    internal bool FailRenameRestore { get; set; }
    internal bool FailRenameCleanup { get; set; }

    public T? WithRenameFolder<T>(string path, CancellationToken stop, Func<IFileSystem, T> use, out bool restored)
        where T : class
    {
        RenameFolderCalls++;
        restored = true;
        if (FailRenameSetup) throw new InvalidOperationException();
        if (stop.IsCancellationRequested || Find(path) is not { IsFolder: true, Tag: 0, Volume.OnServer: false } parent
            || parent.Path != path) return null;
        try
        {
            var result = use(RenameScope ?? this);
            if (FailRenameCleanup) throw new IOException();
            return result;
        }
        finally { restored = !FailRenameRestore; }
    }
}

internal sealed partial class Faulty
{
    public bool ScanRenameNames(IHeld folder, RenameNames names, CancellationToken stop) =>
        Do(nameof(ScanRenameNames), () => files.ScanRenameNames(folder, names, stop) ? default : new FsError(FsKind.Other)).Ok;

    public T? WithRenameFolder<T>(string path, CancellationToken stop, Func<IFileSystem, T> use, out bool restored)
        where T : class
    {
        // Inject a refusal at acquisition only. A post-action fault must preserve any returned rows.
        restored = true;
        if (!Do(nameof(WithRenameFolder), () => default).Ok) return null;
        return files.WithRenameFolder(path, stop, bounded =>
            use(ReferenceEquals(files, bounded) ? this : new Faulty(bounded, journal) { CountWith = CountWith ?? this }), out restored);
    }
}

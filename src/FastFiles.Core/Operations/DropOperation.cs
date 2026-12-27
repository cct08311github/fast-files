namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    /// <summary>Maximum size of the complete native file list, including its header and allocation padding.</summary>
    public const int MaximumDropBytes = ExplorerDrop.MaxBytes;

    /// <summary>The most files one drop may name.</summary>
    public const int MaximumDropFiles = DropInspection.HandleLimit;

    // Only a short-lived engine working against the already held directories can plan this selection.
    private DropInspection? _drop { get; init; }

    /// <summary>Inspect one Unicode file list on a worker. Confirm the resulting copy just like a keyboard copy.</summary>
    public OperationPlan? PrepareDrop(ReadOnlySpan<byte> snapshot, string target, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (!CanDrop() || ExplorerDrop.Read(snapshot) is not { } drop) return null;
        var plan = DropInspection.WithFiles<OperationPlan>(drop, target, null, stop, (now, from, to) =>
        {
            if (!OperatingSystem.IsWindows()) return null;
            var request = new OperationRequest(OperationKind.Copy, Selection.FromDrop(now), target, null);
            var engine = ForDrop(now, from, to);
            var prepared = engine.PrepareInteractive(request, stop);
            return Fits(prepared, now) && from.Current() && to.Current() ? prepared : null;
        }, out var restored, restoreFailed: () => _reports?.Report(DiagnosticStage.Copying));
        stop.ThrowIfCancellationRequested();
        return restored ? plan : null;
    }

    private bool CanDrop() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
        && _files is WindowsFileSystem && _drop is null;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private FileOperations ForDrop(DropInspection evidence, FixedDirectory from, FixedDirectory to) =>
        new(new WindowsFileSystem(from, to), _journal, _clock, _reports) { _drop = evidence };

    // A suggestion and the eventual operation each need their own fresh inspection. Never retry after a refusal.
    private T? WithDrop<T>(OperationPlan plan, DropInspection expected, CancellationToken stop,
        Func<FileOperations, T?> action, out bool restored, Action? restoreFailed = null) where T : class
    {
        restored = false;
        if (!CanDrop() || !Fits(plan, expected)) return null;
        return DropInspection.WithFiles<T>(expected.Drop, expected.Target.Folder, expected, stop, (_, from, to) =>
        {
            if (!OperatingSystem.IsWindows() || stop.IsCancellationRequested) return null;
            return action(ForDrop(expected, from, to));
        }, out restored, restoreFailed: restoreFailed);
    }

    private static bool Fits(OperationPlan plan, DropInspection expected)
    {
        if (!plan.IsOriginal || plan.Request is not { Kind: OperationKind.Copy, Items: { } items, NewName: null }
            || !ReferenceEquals(items.Drop, expected) || items.Folder != expected.Source.Folder
            || plan.Request.TargetFolder != expected.Target.Folder || plan.AcrossVolumes || plan.RemoveVerifiedSource
            || plan.SourceFolder is not { Id.OnServer: false } source || !source.Id.IsSameAs(expected.Source.Stamp.Id)
            || plan.TargetFolder is not { Id.OnServer: false } target || !target.Id.IsSameAs(expected.Target.Stamp.Id)
            || plan.Warnings.Count != 0 || plan.Items.Count != expected.Files.Length) return false;
        for (var i = 0; i < plan.Items.Count; i++)
        {
            var item = plan.Items[i];
            if (item.Number != i || item.Refused != Reason.None || item.RelativePath != expected.Drop.Names[i]
                || !SameTransferStamp(expected.Files[i], item.Source)) return false;
        }
        return true;
    }
}

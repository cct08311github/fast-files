namespace FastFiles.Core.Operations;

// The last step of what is made under a temporary name: giving it its own, without ever replacing anything.
public sealed partial class FileOperations
{
    private static readonly TimeSpan[] PlaceWaits =
        [.. new[] { 100, 200, 400, 800, 1500 }.Select(n => TimeSpan.FromMilliseconds(n))];

    private enum Placing { Done, NotRenamed, Unknown }

    /// <summary>Name and stamp are those of the finished item, only when it is done.</summary>
    private readonly record struct Placement(Placing How, Reason Reason = Reason.None, int Code = 0, string Name = "",
        ItemStamp? Stamp = null);

    /// <summary>
    /// The content of the item is complete: it is never removed here, and cancelling no longer counts. When it cannot
    /// be renamed it stays under its temporary name.
    /// </summary>
    private Placement PlaceNew(Step step, Folder target, IHeld made, ItemStamp ours, int first, Func<int, string?> candidate)
    {
        var waited = 0;
        var error = new FsError(FsKind.NameTaken);
        try
        {
            for (int number = first, tried = 0; tried < 10_000; number++, tried++)
            {
                if (candidate(number) is not { } name) return new(Placing.NotRenamed, Reason.InvalidName);
                while (true)
                {
                    // A look that fails decides nothing: the rename never replaces.
                    if (LookedAt(target, name) is not null)
                    {
                        error = new(FsKind.NameTaken);
                        break;
                    }
                    error = _files.Rename(made, null, name);
                    if (error.Ok) return Done(name);
                    if (error.Kind == FsKind.NameTaken) break;
                    if (error.Kind is FsKind.InUse or FsKind.AccessDenied)
                    {
                        if (waited == PlaceWaits.Length) return NotRenamed();
                        Pause(PlaceWaits[waited++]);
                        continue;
                    }
                    var there = LookedAt(target, name);
                    if (there is not null && there.Id.IsSameAs(ours.Id)) return Done(name);
                    if (there is null && error.Kind == FsKind.ConnectionLost)
                        return new(Placing.Unknown, Reason.ConnectionLost, error.Code);
                    return NotRenamed();
                }
            }
            return NotRenamed();
        }
        catch (Exception e)
        {
            step.Fault = e;
            return new(Placing.Unknown, Reason.SystemError, e.HResult);
        }

        Placement Done(string name)
        {
            var stamp = ours;
            try { if (_files.Stamp(made, out var now).Ok) stamp = now!; }
            catch (Exception) { }
            return new(Placing.Done, Name: name, Stamp: stamp);
        }

        Placement NotRenamed() => new(Placing.NotRenamed, Why(error, "", false, Reason.TargetChanged), error.Code);
    }
}

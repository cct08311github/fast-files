namespace FastFiles.Core.Operations;

// The last step of what is made under a temporary name: giving it its own, without ever replacing anything.
public sealed partial class FileOperations
{
    private static readonly TimeSpan[] PlaceWaits =
        [.. new[] { 100, 200, 400, 800, 1500 }.Select(n => TimeSpan.FromMilliseconds(n))];

    // One budget for the whole operation, including attempts to recheck a busy child.
    private sealed class PlacementRetries(FileOperations engine)
    {
        private int _waited;

        public bool Wait(CancellationToken stop)
        {
            if (_waited == PlaceWaits.Length) return false;
            var delay = PlaceWaits[_waited++];
            if (engine.Pause is { } pause) pause(delay);
            else if (stop.CanBeCanceled) stop.WaitHandle.WaitOne(delay);
            else Thread.Sleep(delay);
            return true;
        }
    }

    private enum Placing { Done, NotRenamed, Stopped, Unknown }

    /// <summary>Name and stamp are those of the finished item, only when it is done.</summary>
    private readonly record struct Placement(Placing How, Reason Reason = Reason.None, int Code = 0, string Name = "",
        ItemStamp? Stamp = null);

    /// <summary>
    /// Keep the temporary item on failure. Only after a definite refusal can a retry be stopped.
    /// </summary>
    private Placement PlaceNew(Step step, Folder target, IHeld made, ItemStamp ours, int first,
        Func<int, string?> candidate, Action checkAfterWait, PlacementRetries retries, CancellationToken stop)
    {
        var error = new FsError(FsKind.NameTaken);
        try
        {
            var last = Math.Min((long)first + 9_999, int.MaxValue);
            for (long index = first; index <= last; index++)
            {
                // The first look and rename form one attempt. Stop between candidates, never in the
                // middle of an attempt whose result we still have to resolve.
                if (index > first && stop.IsCancellationRequested) return new(Placing.Stopped, Reason.Cancelled);
                if (candidate((int)index) is not { } name) return new(Placing.NotRenamed, Reason.InvalidName);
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
                        // The rename was definitely refused. A failed wait or recheck cannot have renamed it.
                        try
                        {
                            stop.ThrowIfCancellationRequested();
                            if (!retries.Wait(stop)) return NotRenamed();
                            checkAfterWait();
                        }
                        catch (Halt halt) { return new(Placing.Stopped, halt.Reason, halt.Code); }
                        catch (OperationCanceledException) when (stop.IsCancellationRequested)
                        {
                            return new(Placing.Stopped, Reason.Cancelled);
                        }
                        catch (Exception e)
                        {
                            step.Fault = e;
                            return new(Placing.Stopped, Reason.SystemError, e.HResult);
                        }
                        continue;
                    }
                    var there = LookedAt(target, name);
                    if (there is not null && there.Id.IsSameAs(ours.Id)) return Done(name);
                    if (error.Kind == FsKind.ConnectionLost && there is not { Id.IsKnown: true })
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

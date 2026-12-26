using System.Globalization;

namespace FastFiles.Core.Operations;

public sealed partial class FileOperations
{
    private static bool KeepingBoth(Run run, PlannedItem item) =>
        run.Answers.Bound && run.Answers.For(item.Number) == ConflictChoice.KeepBoth;

    // A free name is only a candidate. The final operation must still be a non-replacing rename.
    private string DestinationName(Run run, PlannedItem planned, Folder target, string name)
    {
        if (planned.Conflict is null)
        {
            if (Taken(target, name) is not null) throw Refuse(Reason.NameTaken);
            return name;
        }
        if (!KeepingBoth(run, planned)) throw Refuse(Reason.NotConfirmed);
        var reserved = run.Reserved ??= RequestedNames(run.Plan);
        string candidate;
        if (run.Answers.Names.TryGetValue(planned.Number, out var entered))
        {
            if (!CanRename(planned, entered)) throw Refuse(Reason.InvalidName);
            if (reserved.Contains(entered) || Taken(target, entered) is not null) throw Refuse(Reason.NameTaken);
            candidate = entered;
        }
        else
        {
            // A later manual edit has priority over all automatically generated names in this batch.
            if (run.Answers.Names.Count > 0)
                run.TypedNames ??= run.Answers.Names.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
            candidate = FindSpare(target, planned, reserved, run.Stop, run.TypedNames);
        }
        Cancelled(run);
        reserved.Add(candidate);
        run.Now.AlternateName = candidate;
        return candidate;
    }

    // A copy of a.txt must not take the place of a (2).txt still to come in this same selection.
    private static HashSet<string> RequestedNames(OperationPlan plan) =>
        plan.Items.Select(i => i.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private string FindSpare(Folder target, PlannedItem planned, HashSet<string> reserved, CancellationToken stop,
        HashSet<string>? typed = null)
    {
        var name = planned.RelativePath;
        // Do not carry a character represented by a box into an automatically generated name.
        if (!SafeNames.IsNewName(name) || SafeNames.Shown(name) != name) throw Refuse(Reason.InvalidName);
        var ending = planned.Source.IsFolder ? "" : SafeNames.EndingOf(name);
        if (ending.Length == name.Length && !SafeNames.IsProgram(name)) ending = "";
        var stem = name.Length - ending.Length;
        for (var number = 2; number < int.MaxValue; number++)
        {
            if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
            var suffix = "(" + number.ToString(CultureInfo.InvariantCulture) + ")";
            if (stem != 0) suffix = " " + suffix;
            var room = 255 - ending.Length - suffix.Length;
            if (room < 0) throw Refuse(Reason.InvalidName);
            var cut = SafeNames.TextBoundary(name, Math.Min(stem, room));
            if (cut == 0 && stem != 0) throw Refuse(Reason.InvalidName);
            var candidate = name[..cut] + suffix + ending;
            if (!CanRename(planned, candidate)) throw Refuse(Reason.InvalidName);
            if (reserved.Contains(candidate) || typed?.Contains(candidate) == true || Taken(target, candidate) is not null) continue;
            if (stop.IsCancellationRequested) throw new Halt(Outcome.Cancelled, Reason.Cancelled);
            return candidate;
        }
        throw Refuse(Reason.NameTaken);
    }
}

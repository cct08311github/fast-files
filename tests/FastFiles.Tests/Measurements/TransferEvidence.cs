using System.Runtime.ExceptionServices;
using FastFiles.Core.Operations;

namespace FastFiles.Tests.Measurements;

/// <summary>The generation of a whole file, or a reason why there is none.</summary>
internal readonly record struct Seen(int Generation, string What)
{
    public bool Whole => Generation != 0;

    public string Target(int wanted, int old) =>
        !Whole ? What : Generation == wanted ? "new" : Generation == old ? "old" : "other";

    public string Temp(int? expected) =>
        What == "missing" ? "none" : Whole && expected.HasValue && Generation != expected ? "other" : What;

    public string EditNote(int edit, int wanted, bool inGap) =>
        Generation == edit ? "; the edit is kept" : Generation != wanted ? "; edit outcome unknown"
        : inGap ? "; the edit is lost in the accepted gap" : "; the edit is lost";
}

/// <summary>A snapshot taken at the failed call, before any handle is released.</summary>
internal readonly record struct TransferFailure(string Stage, uint Code, bool Interrupted, int LastClosure = 0)
{
    public bool Affected(int opened) => Stage is "rename" or "flush" && LastClosure > opened;

    public override string ToString() => $"{Stage} 0x{Code:X8}";
}

/// <summary>One thread closes sessions, another records failures. Match them only after both have finished.</summary>
internal sealed class ShareClosures
{
    private readonly List<int> _closed = [];
    private readonly List<(int Opened, int Failed)> _failures = [];
    private volatile int _started, _finished;

    public int Started => _started;
    public int Finished => _finished;
    public int Closed => _closed.Count;
    public int Affected => _failures.Count(f => _closed.Exists(c => f.Opened < c && c <= f.Failed));

    public void Begin() => _started++;

    public void End(bool closed)
    {
        if (closed) _closed.Add(_started);
        _finished = _started;
    }

    public void Observe(TransferFailure failure, int opened)
    {
        if (failure.Affected(opened)) _failures.Add((opened, failure.LastClosure));
    }
}

/// <summary>Both names after an error reply. A known outcome consumes this attempt, an unknown one ends the batch.</summary>
internal readonly record struct ReadBack(Seen Target, Seen Temp)
{
    public (bool? Renamed, int? Next) Resolve(int attempted, int confirmed, string stage = "rename")
    {
        if (stage is "rename" or "flush" && Target.Generation == attempted && Temp.What == "missing")
            return (true, attempted + 1);
        if (stage == "rename" && Target.Generation == confirmed && Temp.Generation == attempted)
            return (false, attempted + 1);
        return (null, null);
    }

    public static ReadBack Check(Func<ReadBack> read, int attempted, int confirmed)
    {
        var first = read();
        // A transient lookup may clear. Never overwrite evidence of damage or an unrelated file.
        if (first.Resolve(attempted, confirmed).Renamed.HasValue || first.Target.Target(attempted, confirmed) is "PARTIAL" or "other"
            || first.Temp.Temp(attempted) is "PARTIAL" or "other")
            return first;
        return read();
    }
}

internal sealed class Observation(TimeSpan limit)
{
    public int Whole { get; private set; }
    public int Partial { get; private set; }
    public bool TimedOut { get; private set; }
    public bool SawStop { get; private set; }
    public bool Complete => SawStop && !TimedOut && Whole > 0;

    public bool Continue(bool stop, TimeSpan elapsed)
    {
        TimedOut |= elapsed >= limit;
        SawStop |= stop;
        return !TimedOut && !SawStop;
    }

    public void Read(int length, int expected, int generation)
    {
        if (length == expected && generation != 0) Whole++;
        else Partial++;
    }
}

/// <summary>A new volume or batch cannot supply the missing evidence of a previous round.</summary>
internal sealed class Verification
{
    public int Unverified { get; private set; }

    public bool Record(string target, string temp, string source, bool unknown)
    {
        if (!unknown && !TransferEvidence.Unverified(target) && !TransferEvidence.Unverified(temp)
            && !TransferEvidence.Unverified(source)) return true;
        Unverified++;
        return false;
    }

    public void RequireComplete()
    {
        if (Unverified != 0) throw new InvalidOperationException($"{Unverified} observations could not be verified.");
    }
}

/// <summary>One counter for one mode and flush policy on one disk in one measurement.</summary>
internal sealed class DenseInterruptions(bool ntfs)
{
    public const int Wanted = 60;
    public int Renames { get; private set; }
    public int Flushes { get; private set; }
    public int Count => Renames + Flushes;
    public bool Enough => Count >= (ntfs ? Wanted : 1);

    public bool Record(TransferFailure failure, bool intact)
    {
        if (!failure.Interrupted || ntfs && !intact) return false;
        // Rename reports an NTSTATUS, Flush reports a Win32 error. Count only the NTFS
        // removal outcomes seen on the test disk (volume dismounted or device not ready).
        if (failure.Stage == "rename" && (!ntfs || failure.Code == 0xC000026E)) Renames++;
        else if (failure.Stage == "flush" && (!ntfs || failure.Code == 21)) Flushes++;
        else return false;
        return true;
    }
}

internal static class TransferEvidence
{
    public static uint DeviceId(string image) => Path.GetExtension(image).ToLowerInvariant() switch
    {
        ".vhd" => 2,
        ".vhdx" => 3,
        _ => throw new InvalidOperationException("The test disk must be a VHD or VHDX."),
    };

    public static bool ShareMeasured(int closings, int renamed, int affected) =>
        closings >= 40 && renamed > 0 && affected > 0;

    public static bool DefiniteSupport(uint status) =>
        status is NtStatus.Success or NtStatus.InvalidInfoClass or NtStatus.InvalidParameter or NtStatus.NotSupported;

    public static bool CanRecreate(bool isolatedDisk, int previous) => isolatedDisk && previous < 5;

    public static void Finish(params Action[] steps)
    {
        ExceptionDispatchInfo? first = null;
        foreach (var step in steps)
        {
            try { step(); }
            catch (Exception e) { first ??= ExceptionDispatchInfo.Capture(e); }
        }
        first?.Throw();
    }

    public static bool Unverified(string column) =>
        column == "unverified" || column.StartsWith("unreadable", StringComparison.Ordinal);

    public static bool Unsafe(string target, string source, bool hadTarget, bool move, bool success = false) =>
        target == "PARTIAL" || Unverified(target) || (target == "missing" && hadTarget)
        || ((success || move && source != "whole") && target != "new");
}

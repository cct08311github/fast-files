using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Fakes;

/// <summary>
/// Runs one operation once for every call it makes and every way that call can go wrong, on a disk of this computer
/// and on the same as a server.
/// </summary>
internal static class Matrix
{
    /// <summary>What one run left: the disk, the result (null when the program ended) and the journal.</summary>
    public sealed record Run(FakeFiles Disk, OperationResult? Result, MemoryJournal Journal, Fault Fault, int At, string Call);

    public static void Every(string what, Func<FakeFiles> make, Func<FakeFiles, FileOperations, OperationResult> operate,
        Action<Run> check)
    {
        Every(what, server =>
        {
            var made = make();
            if (server) made.MakeServer();
            return made;
        }, operate, check);
    }

    // An undo must be issued through the same route being exercised, before injecting any failure.
    public static void Every(string what, Func<bool, FakeFiles> make, Func<FakeFiles, FileOperations, OperationResult> operate,
        Action<Run> check)
    {
        Once(what, () => make(false), operate, check, [.. Enum.GetValues<Fault>().Where(f => f is not (Fault.OtherAfter or Fault.TakenAfter))]);
        Once(what + " on a server", () => make(true), operate, check, Enum.GetValues<Fault>());
    }

    private static void Once(string what, Func<FakeFiles> make, Func<FakeFiles, FileOperations, OperationResult> operate,
        Action<Run> check, Fault[] faults)
    {
        var disk = make();
        var counting = new Faulty(disk, new MemoryJournal());
        // Without a fault it has to work, or the runs below would prove nothing.
        var clean = operate(disk, new FileOperations(counting, counting)).Items;
        Assert.NotEmpty(clean);
        Assert.All(clean, i => Assert.Equal(Outcome.Done, i.Outcome));
        Assert.True(counting.Calls > 0, $"{what}: nothing was counted, so there is nothing to break.");
        var lines = new List<string>();
        // The lines up to a failure are what tells how it came there, so they are written either way.
        try
        {
            foreach (var fault in faults)
                for (var at = 1; at <= counting.Calls; at++)
                {
                    disk = make();
                    var journal = new MemoryJournal();
                    var faulty = new Faulty(disk, journal, at, fault);
                    OperationResult? result = null;
                    try { result = operate(disk, new FileOperations(faulty, faulty)); }
                    catch (Crash) { }
                    // A program that ended tells nothing, whatever the code did with the exception meanwhile.
                    if (faulty.Crashed) result = null;
                    var run = new Run(disk, result, journal, fault, at, faulty.Names[at - 1]);
                    var outcome = result is null ? "crash" : string.Join(",", result.Items.Select(i => $"{i.Outcome}/{i.Reason}"));
                    lines.Add($"MATRIX {what} | {fault} | {at} {run.Call} | {outcome}");
                    try
                    {
                        Assert.Equal(0, disk.OpenHandles);
                        check(run);
                    }
                    catch (Exception e)
                    {
                        var message = $"{what}: {fault} at call {at} ({run.Call}), {outcome}: {e.Message}";
                        throw new Xunit.Sdk.XunitException(message, e);
                    }
                }
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("FASTFILES_MATRIX") is { Length: > 0 } file)
                lock (Writing) File.AppendAllLines(file, lines);
        }
    }

    private static readonly Lock Writing = new();
}

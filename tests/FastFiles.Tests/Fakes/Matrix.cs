using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Fakes;

/// <summary>Runs one operation once for every call it makes and every way that call can go wrong.</summary>
internal static class Matrix
{
    /// <summary>What one run left: the disk, the result (null when the program ended) and the journal.</summary>
    public sealed record Run(FakeFiles Disk, OperationResult? Result, MemoryJournal Journal, Fault Fault, int At, string Call);

    public static void Every(string what, Func<FakeFiles> make, Func<FakeFiles, FileOperations, OperationResult> operate,
        Action<Run> check)
    {
        var disk = make();
        var counting = new Faulty(disk, new MemoryJournal());
        operate(disk, new FileOperations(counting, counting));
        var lines = new List<string>();
        foreach (var fault in Enum.GetValues<Fault>())
            for (var at = 1; at <= counting.Calls; at++)
            {
                disk = make();
                var journal = new MemoryJournal();
                var faulty = new Faulty(disk, journal, at, fault);
                OperationResult? result = null;
                try { result = operate(disk, new FileOperations(faulty, faulty)); }
                catch (Crash) { }
                var run = new Run(disk, result, journal, fault, at, faulty.Names[at - 1]);
                var outcome = result is null ? "crash" : string.Join(",", result.Items.Select(i => $"{i.Outcome}/{i.Reason}"));
                lines.Add($"MATRIX {what} | {fault} | {at} {run.Call} | {outcome}");
                try
                {
                    Assert.Equal(0, disk.OpenHandles);
                    check(run);
                }
                catch (Exception e) { Assert.Fail($"{what}: {fault} at call {at} ({run.Call}), {outcome}: {e.Message}"); }
            }
        if (Environment.GetEnvironmentVariable("FASTFILES_MATRIX") is { Length: > 0 } file)
            lock (Writing) File.AppendAllLines(file, lines);
    }

    private static readonly Lock Writing = new();
}

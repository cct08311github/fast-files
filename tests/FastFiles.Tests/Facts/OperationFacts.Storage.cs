using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

// The storage and the steps of the checks that run the engine on each kind of file system.
public sealed partial class OperationFacts
{
    private const string Alder = "alder.bin";

    // A folder on a disposable disk, or with "smb-" the same folder reached through a share of that disk.
    private (string Local, string Seen) Storage(string kind, bool vhdx = false)
    {
        var share = kind.StartsWith("smb-", StringComparison.Ordinal);
        var system = share ? kind[4..] : kind;
        // ReFS needs a larger disk; the file only grows with what is written.
        var disk = Keep(new TestDisk(Box, system, system == "refs" ? 5120 : 256, vhdx: vhdx));
        var local = Directory.CreateDirectory(Path.Combine(disk.Root, "there")).FullName;
        return (local, share ? Share(disk.Root).Of(local) : local);
    }

    private static bool KeepsNamedStreams(string kind) => !kind.EndsWith("exfat", StringComparison.Ordinal)
        && !kind.EndsWith("fat32", StringComparison.Ordinal);

    private static byte[] Payload(int seed, int length = (1 << 20) + 17)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    // Prepared and run as the window does it. "between" is what another program does after the question.
    private (PlannedItem Planned, ItemResult Item) Transfer(OperationRequest request, ConflictChoice? choice = null,
        Action? between = null, IProgress<OperationProgress>? progress = null, CancellationToken stop = default)
    {
        var plan = Operations.PrepareInteractive(request, default);
        var planned = Assert.Single(plan.Items);
        Note("plan", $"{planned.Refused}, overwrite {planned.Conflict?.MayOverwrite}, reason {planned.Conflict?.WhyNot}");
        var choices = new Dictionary<int, ConflictChoice>();
        if (choice is { } chosen) choices.Add(planned.Number, chosen);
        var answers = Answers.ForPlan(plan, choices, Confirmed.KeepsOldPermissions | Confirmed.LosesPermissions);
        between?.Invoke();
        var item = Assert.Single(Operations.Execute(plan, answers, progress, stop).Items);
        Note("result", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}, " +
            $"last step {_journal.Records.LastOrDefault()?.Step}");
        return (planned, item);
    }

    private void ExpectResult(ItemResult item, Outcome outcome, Reason reason) =>
        Expect("result", $"{outcome}, {reason}", $"{item.Outcome}, {item.Reason}, error {item.WindowsError}",
            item.Outcome == outcome && item.Reason == reason);

    private void ExpectContent(string what, string path, byte[] expected)
    {
        var found = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var sameLength = found?.Length == expected.Length;
        var offset = sameLength ? found.AsSpan().CommonPrefixLength(expected) : 0;
        var actual = found is null ? "missing" : $"{found.Length} bytes";
        if (sameLength && offset < expected.Length) actual += $", first difference at byte offset {offset}";
        Expect(what, $"{expected.Length} bytes as written", actual, sameLength && offset == expected.Length);
    }
}

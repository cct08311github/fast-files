using FastFiles.Core.Operations;
using FastFiles.Tests.Fakes;
using Xunit;

namespace FastFiles.Tests;

/// <summary>
/// What one more file costs, in calls to <see cref="IFileSystem"/>. These are not round trips to a server: one call
/// can be several of them, and the client answers some itself. Somebody who adds calls has to raise these numbers, and
/// so has to mean it.
/// </summary>
public sealed class CallCountTests
{
    [Theory]
    [InlineData(OperationKind.Copy, false, 3, 19)]
    [InlineData(OperationKind.Copy, true, 3, 21)]
    [InlineData(OperationKind.Move, false, 4, 10)]
    [InlineData(OperationKind.Move, true, 4, 12)]
    public void OneMoreFileCostsNoMoreThanThis(OperationKind kind, bool server, int planned, int run)
    {
        (int Plan, int Run) Count(int files)
        {
            var disk = new FakeFiles();
            disk.AddFolder(@"C:\", "from");
            disk.AddFolder(@"C:\", "to");
            var names = Enumerable.Range(0, files).Select(i => $"f{i}").ToArray();
            foreach (var name in names) disk.AddFile(@"C:\from", name);
            if (server) disk.MakeServer();
            var faulty = new Faulty(disk, new MemoryJournal());
            var operations = new FileOperations(faulty, faulty);
            var plan = operations.Prepare(new(kind, disk.Choose(@"C:\from", names), @"C:\to", null), default);
            var mark = faulty.Calls;
            var result = operations.Execute(plan, new(new Dictionary<int, ConflictChoice>()), null, default);
            Assert.All(result.Items, i => Assert.Equal(Outcome.Done, i.Outcome));
            // The journal and what a running copy reports are no calls to the files.
            static bool OfFiles(string name) =>
                !name.StartsWith("Journal ", StringComparison.Ordinal) && !name.StartsWith("Copy ", StringComparison.Ordinal);
            return (faulty.Names.Take(mark).Count(OfFiles), faulty.Names.Skip(mark).Count(OfFiles));
        }
        var (two, three) = (Count(2), Count(3));
        // On the server the two probes of the held folders are additional. The budget for everything else is unchanged.
        int probes = server ? 2 : 0;
        Assert.Equal((planned, run + probes), (three.Plan - two.Plan, three.Run - two.Run));
    }
}

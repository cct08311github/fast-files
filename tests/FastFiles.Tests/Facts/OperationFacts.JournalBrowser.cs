using FastFiles.Core.Operations;
using Xunit;

namespace FastFiles.Tests.Facts;

public sealed partial class OperationFacts
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F85_ListOnlyPrivateLocalJournals(bool extraGrant)
    {
        // The access list belongs solely to this synthetic folder, just as in F68.
        var folder = FileJournalTests.CreateSettings(Box.Root, extraGrant);
        var ids = new HashSet<Guid>();
        for (var i = 0; i <= JournalBrowser.PageSize; i++)
        {
            var id = Guid.NewGuid();
            ids.Add(id);
            Box.File(folder, $"operations-{id:N}.ffj", "short");
        }
        Box.File(folder, "settings.txt", "leave alone");
        Box.File(folder, "error-001.log");
        Directory.CreateDirectory(Path.Combine(folder, $"operations-{Guid.NewGuid():N}.ffj"));
        using (var held = Hold(folder))
            Make(held, $"operations-{Guid.NewGuid():N}.ffj.", "trailing dot");
        var before = Names(folder);
        var pages = JournalBrowser.Runs(Box.Root).ToArray();
        var found = pages.SelectMany(page => page.Runs).Select(run => run.Id).ToArray();
        if (extraGrant)
        {
            var refused = Assert.Single(pages);
            Expect("private folder required before listing", "Unavailable", refused.Problem.ToString(),
                refused.Problem == JournalProblem.Unavailable);
            Assert.Empty(found);
            Assert.Equal(JournalProblem.Unavailable, Assert.Single(JournalBrowser.ReadPages(Box.Root, ids.First())).Problem);
        }
        else
        {
            Expect("all matching files listed exactly once", ids.Count.ToString(), found.Length.ToString(),
                ids.Count == found.Length && ids.SetEquals(found));
            Assert.Equal([JournalProblem.LimitReached, JournalProblem.None], pages.Select(page => page.Problem));
            Assert.Equal(JournalProblem.Damaged, Assert.Single(JournalBrowser.ReadPages(Box.Root, ids.First())).Problem);
        }
        Assert.Equal(before, Names(folder));
        Assert.Equal("leave alone", File.ReadAllText(Path.Combine(folder, "settings.txt")));
    }
}

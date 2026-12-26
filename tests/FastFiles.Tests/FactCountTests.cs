using System.Reflection;
using System.Runtime.Versioning;
using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

// The attribute only quiets the analyzer; the fact tests are counted, not run.
[SupportedOSPlatform("windows")]
public sealed class FactCountTests
{
    [Fact]
    public void TheCountThatTheWorkflowExpectsIsTheCountOfTheFactTests()
    {
        var tests = typeof(WindowsFacts).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(WindowsFacts)))
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .Where(m => m.GetCustomAttribute<FactAttribute>() is not null).ToList();
        var cases = tests.Sum(m =>
        {
            if (m.GetCustomAttribute<TheoryAttribute>() is null) return 1;
            var rows = m.GetCustomAttributes<InlineDataAttribute>().Count();
            // Only rows written at the test can be counted.
            Assert.True(rows > 0, m.Name);
            return rows;
        });
        Assert.Equal((FactCount.Tests, FactCount.Cases), (tests.Count, cases));
    }
}

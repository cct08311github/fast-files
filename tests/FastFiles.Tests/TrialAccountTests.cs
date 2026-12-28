using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

// These tests inject only strings and observations. They cannot create an account.
public sealed class TrialAccountTests
{
    private const uint InitializationFailure = 0xc0000142;

    private static Dictionary<string, string> HostedJob() => new()
    {
        ["GITHUB_REPOSITORY_ID"] = "1509793838",
        ["RUNNER_OS"] = "Windows",
        ["GITHUB_JOB"] = "build",
        ["GITHUB_WORKFLOW"] = "Windows build",
        ["FASTFILES_SYSTEM_TESTS"] = "1",
    };

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(0xc0000005u)]
    [InlineData(uint.MaxValue)]
    public void NeverRepeatACompletedFailedOrTimedOutOperation(uint exit) =>
        Assert.False(TrialAccountGate.MayTry(exit, true, _ => throw new InvalidOperationException(), Unexpected));

    [Fact]
    public void RequiresTheExactHostedJob()
    {
        var job = HostedJob();
        Assert.False(TrialAccountGate.MayTry(InitializationFailure, false, job.GetValueOrDefault, Unexpected));
        foreach (var key in job.Keys.ToArray())
        {
            var original = job[key];
            job.Remove(key);
            Assert.False(TrialAccountGate.MayTry(InitializationFailure, true, job.GetValueOrDefault, Unexpected));
            job[key] = original + "x";
            Assert.False(TrialAccountGate.MayTry(InitializationFailure, true, job.GetValueOrDefault, Unexpected));
            job[key] = original;
        }
    }

    [Fact]
    public void RequiresFreshEvidenceThatNothingStarted()
    {
        var job = HostedJob();
        var reads = 0;
        bool Check(bool empty) => TrialAccountGate.MayTry(InitializationFailure, true,
            job.GetValueOrDefault, () => { reads++; return empty; });
        Assert.False(Check(false));
        Assert.True(Check(true));
        Assert.Equal(2, reads);
        Assert.Throws<IOException>(() => TrialAccountGate.MayTry(InitializationFailure, true,
            job.GetValueOrDefault, () => throw new IOException()));
    }

    private static bool Unexpected() => throw new InvalidOperationException();
}

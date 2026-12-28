using FastFiles.Tests.Facts;
using Xunit;

namespace FastFiles.Tests;

// These tests use only strings, bytes and observations. They cannot create an account.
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
        Assert.False(TrialAccountGate.IsTestJob(false, job.GetValueOrDefault));
        Assert.True(TrialAccountGate.IsTestJob(true, job.GetValueOrDefault));
        foreach (var key in job.Keys.ToArray())
        {
            var original = job[key];
            job.Remove(key);
            Assert.False(TrialAccountGate.IsTestJob(true, job.GetValueOrDefault));
            Assert.False(TrialAccountGate.MayTry(InitializationFailure, true, job.GetValueOrDefault, Unexpected));
            job[key] = original + "x";
            Assert.False(TrialAccountGate.IsTestJob(true, job.GetValueOrDefault));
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

    [Fact]
    public void OnlyBothPrelaunchDenialsQualifyOnAnUnusedPrivateDisk()
    {
        var job = HostedJob();
        bool Ready((int, int) mapping, uint? exit = null, bool display = false, bool hosted = true,
            Func<bool>? unused = null) =>
            TrialAccountGate.CanStartPrivateTrial(display, mapping, exit, hosted,
                job.GetValueOrDefault, unused ?? Unexpected);

        foreach (var code in new[] { -2, -1, 0, 2, 87 })
        {
            Assert.False(Ready((code, 5)));
            Assert.False(Ready((5, code)));
            Assert.False(Ready((code, code)));
        }
        foreach (var exit in new uint[] { 0, 1, 5, 0xc0000005, InitializationFailure, uint.MaxValue })
        {
            Assert.False(Ready((5, 5), exit));
            Assert.False(Ready((0, 0), exit, display: true));
            if (exit != InitializationFailure) Assert.False(Ready((0, 0), exit));
        }
        Assert.True(Ready((0, 0), InitializationFailure, unused: () => true));
        Assert.False(Ready((5, 5), display: true));
        Assert.False(Ready((5, 5), hosted: false));
        Assert.False(Ready((5, 5), unused: () => false));
        Assert.Throws<IOException>(() => Ready((5, 5), unused: () => throw new IOException()));
        Assert.True(Ready((5, 5), unused: () => true));
        job["GITHUB_JOB"] = "check-package";
        Assert.False(Ready((5, 5)));
    }

    [Fact]
    public void ReadOnlyACompleteAlignedListInsideTheReturnedBuffer()
    {
        var offset = IntPtr.Size;
        var buffer = new byte[offset + 28];
        buffer[offset + 2] = 28;
        Assert.Equal(28, TrialAccountGate.AclLength(buffer, offset));
        Assert.Equal(0, TrialAccountGate.AclLength(buffer.AsSpan(0, buffer.Length - 1), offset));
        foreach (long position in new long[] { long.MinValue, -1, 0, offset - 4, offset + 1, buffer.Length - 4, long.MaxValue })
            Assert.Equal(0, TrialAccountGate.AclLength(buffer, position));
        foreach (byte length in new byte[] { 0, 4, 7, 13, 27, 32, 255 })
        {
            buffer[offset + 2] = length;
            Assert.Equal(0, TrialAccountGate.AclLength(buffer, offset));
        }
        buffer[offset + 2] = 28;
        buffer[offset + 3] = 1;
        Assert.Equal(0, TrialAccountGate.AclLength(buffer, offset));
    }

    private static bool Unexpected() => throw new InvalidOperationException();
}

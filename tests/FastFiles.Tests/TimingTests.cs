using System.Reflection;
using System.Runtime.InteropServices;
using FastFiles.App;
using Xunit;

namespace FastFiles.Tests;

public sealed class TimingTests
{
    [Theory]
    [InlineData("timeBeginPeriod")]
    [InlineData("timeEndPeriod")]
    public void Timer_imports_are_limited_to_the_system_directory(string name)
    {
        var method = typeof(Timing).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        Assert.Equal("winmm", method.GetCustomAttribute<LibraryImportAttribute>()?.LibraryName);
        Assert.Equal(DllImportSearchPath.System32, method.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()?.Paths);
    }

    [Fact]
    public void Only_successful_transitions_change_the_requested_timer_state()
    {
        var period = new Timing.Period();
        var starts = 0;
        var ends = 0;
        uint Begin(uint milliseconds)
        {
            Assert.Equal(1u, milliseconds);
            return ++starts == 1 ? 97u : 0u;
        }
        uint End(uint milliseconds)
        {
            Assert.Equal(1u, milliseconds);
            return ++ends == 1 ? 97u : 0u;
        }
        void Set(bool active) => period.Set(active, Begin, End);

        Set(true);
        Set(false);
        Assert.Equal((1, 0), (starts, ends));
        Set(true);
        Set(true);
        Set(false);
        Set(true);
        Assert.Equal((2, 1), (starts, ends));
        Set(false);
        Set(false);
        Assert.Equal((2, 2), (starts, ends));
        Set(true);
        Set(false);
        Assert.Equal((3, 3), (starts, ends));
    }
}

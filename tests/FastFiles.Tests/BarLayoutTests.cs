using FastFiles.Core;
using Xunit;

namespace FastFiles.Tests;

public class BarLayoutTests
{
    [Theory]
    [InlineData(300, 3)]
    [InlineData(150, 2)]
    [InlineData(149, 1)]
    [InlineData(39, 0)]
    [InlineData(0, 0)]
    public void Only_whole_buttons_have_a_place_and_so_only_they_can_be_pressed(double room, int there)
    {
        var places = BarLayout.Fit([40, 110, 50], room);
        Assert.Equal(there, places.Count(p => p.Width > 0));
        Assert.All(places, p => Assert.True(p.Left + p.Width <= room));
        // Nothing after the first that does not fit takes its place.
        Assert.All(places.Skip(there), p => Assert.Equal(0, p.Width));
    }
}

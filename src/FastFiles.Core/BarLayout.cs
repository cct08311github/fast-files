namespace FastFiles.Core;

/// <summary>
/// Which words of a row of buttons are there. One answer for drawing and for pressing, so that nothing that is not seen
/// can be pressed.
/// </summary>
public static class BarLayout
{
    /// <summary>The left edge and the width of each button: in order, whole ones only, the rest with no width.</summary>
    public static (double Left, double Width)[] Fit(IReadOnlyList<double> widths, double room)
    {
        var places = new (double, double)[widths.Count];
        var left = 0.0;
        for (var i = 0; i < widths.Count && left + widths[i] <= room; i++)
        {
            places[i] = (left, widths[i]);
            left += widths[i];
        }
        return places;
    }
}

namespace FastFiles.Core;

/// <summary>Sizes that fall on whole pixels of the screen, so that text and lines stay sharp at 125 % and the like.</summary>
public static class DevicePixels
{
    public static double Snap(double value, double scale) => Math.Round(value * scale) / scale;

    /// <summary>Where something of this height starts when it stands in the middle of a box: on a whole pixel too.</summary>
    public static double Centre(double top, double box, double content, double scale) => Snap(top + (box - content) / 2, scale);

    /// <summary>A line of one unit: as many whole pixels as fit in it, and never less than one.</summary>
    public static double Line(double scale) => Math.Max(1, Math.Floor(scale)) / scale;
}

namespace FastFiles.Tests.Facts;

/// <summary>
/// How many fact tests there are, and how many cases they run. The workflow reads this line and fails when fewer wrote
/// their results; <see cref="FactCountTests"/> fails when the line is out of date.
/// </summary>
internal static class FactCount
{
    public const int Tests = 161, Cases = 488;
}

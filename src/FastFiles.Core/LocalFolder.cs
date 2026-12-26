namespace FastFiles.Core;

/// <summary>What the registry says about the folder for local program data, turned into a path.</summary>
public static class LocalFolder
{
    /// <summary>
    /// Null when no complete local path comes out. A value written with another variable than the profile is not guessed
    /// at: then <paramref name="ask"/> gets it from Windows, so that a saved choice is not lost.
    /// </summary>
    public static string? FromRegistry(string value, string home, Func<string> ask)
    {
        const string profile = "%USERPROFILE%";
        if (value.StartsWith(profile, StringComparison.OrdinalIgnoreCase)) value = home + value[profile.Length..];
        if (value.Contains('%')) value = ask();
        return Settings.IsLocalFull(value) ? value : null;
    }
}

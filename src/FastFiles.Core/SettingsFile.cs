namespace FastFiles.Core;

/// <summary>
/// The settings file of one run. A file that was there and could not be read may hold choices, so it is never written
/// over with the usual ones.
/// </summary>
public sealed class SettingsFile(string path)
{
    public bool Unreadable { get; private set; }

    public Settings Load()
    {
        // One read gives both answers: a second one could succeed where the first failed, and the usual choices
        // would then be written over what the user chose.
        var text = Settings.ReadSmall(path, Settings.MostBytes);
        Unreadable = text is null && File.Exists(path);
        return text is null ? new Settings() : Settings.Parse(text);
    }

    public bool Save(Settings settings) => !Unreadable && settings.TrySave(path);
}

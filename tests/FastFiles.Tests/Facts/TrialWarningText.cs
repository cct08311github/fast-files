namespace FastFiles.Tests.Facts;

// Only the English dialog of the disposable runner is a test target. Never retain its text.
internal static class TrialWarningText
{
    internal static bool AboutThisFile(string message, string leaf)
    {
        var stem = Path.GetFileNameWithoutExtension(leaf);
        if (string.IsNullOrEmpty(stem) || !message.Split('\n').Any(line => line == leaf || line == stem)) return false;
        const StringComparison mode = StringComparison.OrdinalIgnoreCase;
        return message.Contains("permanently delete", mode)
            && (message.Contains("too big to recycle", mode) || message.Contains("too large to recycle", mode)
                || message.Contains("too large for the Recycle Bin", mode));
    }

    internal static bool CanDecline(string caption, bool own, bool button, bool enabled, bool visible) =>
        own && button && enabled && visible && caption is "No" or "Cancel" or "&No" or "&Cancel";
}

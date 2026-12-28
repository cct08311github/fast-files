using System.Text;

namespace FastFiles.Tests.Facts;

internal enum TrialChoice { Incomplete, NoRoot, NoControls, NoButton, Unrelated, Ambiguous, Matched }

internal readonly record struct TrialControl(string? Caption, bool Own, bool? Visible, bool? IsButton, bool? Enabled);

// Only the English dialog of the disposable runner is a test target. Never retain its text.
internal static class TrialWarningText
{
    internal const int MaxWindows = 32, MaxControls = 128, MaxCaption = 1024;

    // Never take the first of two identical warnings, or a match from a partly readable set.
    internal static int Window(ReadOnlySpan<TrialChoice> views, out TrialChoice choice)
    {
        choice = TrialChoice.Incomplete;
        if (views.Length is < 1 or > MaxWindows) return -1;
        var selected = -1;
        choice = TrialChoice.Unrelated;
        for (var i = 0; i < views.Length; i++)
        {
            var view = views[i];
            if (view == TrialChoice.Unrelated) continue;
            if (view == TrialChoice.Ambiguous || view == TrialChoice.Matched && selected >= 0)
            {
                choice = TrialChoice.Ambiguous;
                return -1;
            }
            if (view == TrialChoice.Matched) selected = i;
            else choice = view;
        }
        if (choice != TrialChoice.Unrelated || selected < 0) return -1;
        choice = TrialChoice.Matched;
        return selected;
    }

    // A failed property read must not hide a second eligible button.
    internal static int Button(string? title, string leaf, IReadOnlyList<TrialControl> controls) =>
        Button(title, leaf, controls, out _);

    internal static int Button(string? title, string leaf, IReadOnlyList<TrialControl> controls, out TrialChoice choice)
    {
        choice = TrialChoice.Incomplete;
        if (title is null or { Length: > MaxCaption } || controls.Count is < 1 or > MaxControls) return -1;
        var message = new StringBuilder(title);
        var selected = -1;
        var multiple = false;
        for (var i = 0; i < controls.Count; i++)
        {
            var control = controls[i];
            if (!control.Own || control.Visible is null) return -1;
            if (control.Visible == false) continue;
            if (control.Caption is not { Length: <= MaxCaption } caption) return -1;
            message.Append('\n').Append(caption);
            if (!Negative(caption)) continue;
            if (control.IsButton is null || control.IsButton == true && control.Enabled is null) return -1;
            if (control.IsButton != true || control.Enabled != true) continue;
            if (selected >= 0) multiple = true;
            selected = i;
        }
        if (!AboutThisFile(message.ToString(), leaf)) choice = TrialChoice.Unrelated;
        else if (selected < 0) choice = TrialChoice.NoButton;
        else choice = multiple ? TrialChoice.Ambiguous : TrialChoice.Matched;
        return choice == TrialChoice.Matched ? selected : -1;
    }

    internal static bool SameChoice(string first, string second, bool? sameRoot, bool? sameButton) =>
        sameRoot == true && sameButton == true && first == second && Negative(first);

    private static bool Negative(string caption) => caption is "No" or "Cancel" or "&No" or "&Cancel";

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
        own && button && enabled && visible && Negative(caption);
}

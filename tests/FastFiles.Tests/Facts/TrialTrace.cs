using System.Globalization;

namespace FastFiles.Tests.Facts;

internal enum TrialField
{
    PreFlags, Decision, Item, Target, Finish, Ordered, Perform, Aborted, Source, Outcome,
    Watch, Choice, WatchFailure, WatchWin32, Query, PostFlags, Bin, CallbackFailure,
    Rejected, RejectedResult, Access, Owner, Before, Modal,
    VisibleStyle, OwnerThread, ObserverThread, StationRead,
}

// Distinct from the required evidence. The parent never displays filenames or user-controlled text.
internal sealed class TrialTrace
{
    private readonly string _kind;
    private readonly Action<string> _mark;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _made = [];

    internal TrialTrace(string kind, Action<string> mark)
    {
        if (!Known(kind)) throw new ArgumentException(nameof(kind));
        _kind = kind;
        _mark = mark;
    }

    private static bool Known(string kind) => kind is "candidate" or "cancel" or "move" or "large";

    internal void Record(TrialField field, int? value)
    {
        if (!Enum.IsDefined(field)) throw new ArgumentOutOfRangeException(nameof(field));
        if (value is null) return;
        var name = $"observe-{_kind}-{field}-{value.Value:X8}";
        lock (_gate)
            if (_made.Add(name)) _mark(name);
    }

    internal static string? Describe(string name)
    {
        if (name.Length > 52 || !name.EndsWith(".ok", StringComparison.Ordinal)) return null;
        var parts = name[..^3].Split('-');
        if (parts is not ["observe", var kind, var key, var digits] || !Known(kind)
            || !Enum.TryParse<TrialField>(key, out var field) || Enum.GetName(field) != key
            || digits.Length != 8 || !uint.TryParse(digits, NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var value) || digits != $"{value:X8}") return null;
        return $"{kind} {field} 0x{value:X8}";
    }
}

using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using FastFiles.Core;

namespace FastFiles.App;

/// <summary>The brushes and fonts of the window, made from <see cref="Tokens"/> for light, dark and high contrast.</summary>
internal sealed partial record Look(IBrush Ground, IBrush Sheet, IBrush Ink, IBrush Quiet, IBrush Selected, IBrush SelectedRow,
    IBrush Added, IBrush Removed, IBrush Warning)
{
    /// <summary>What is quiet or a sign elsewhere, on a marked row.</summary>
    public IBrush OnMarked { get; private init; } = Quiet;
    /// <summary>The frame of the cursor on a marked row.</summary>
    public IBrush MarkedFrame { get; private init; } = Ink;
    public IBrush MarkedWarning { get; private init; } = Warning;
    /// <summary>What draws the eye where a row is not marked.</summary>
    public IBrush Accent { get; private init; } = Selected;

    public static readonly FontFamily Font = new(Tokens.Fonts);
    public static readonly Typeface Face = new(Font);
    public static readonly Typeface WholeName = new(new FontFamily($"{Tokens.WholeNameFont}, {Tokens.Fonts}"));
    private static readonly Lazy<Func<int, bool>?> ChineseHas = new(() =>
        FontManager.Current.TryGetGlyphTypeface(new Typeface(Tokens.ChineseFont), out var font) && font.FamilyName == Tokens.ChineseFont
            ? font.CharacterToGlyphMap.ContainsGlyph : null);

    private static readonly Look Light = Make(Tokens.Light), Dark = Make(Tokens.Dark);

    /// <summary>Set by the window when Windows asks for high contrast, which then replaces every colour.</summary>
    public static bool HighContrast { get; set; }

    public static Look For(ThemeVariant? theme) => HighContrast && OperatingSystem.IsWindows() ? OfWindows()
        : theme == ThemeVariant.Dark ? Dark : Light;

    /// <summary>The font for a whole name: one name is never drawn in two Chinese fonts.</summary>
    public static Typeface FaceOf(string name) => ChineseHas.Value is { } has && Words.NeedsWholeFont(name, has) ? WholeName : Face;

    private static IBrush Brush(string color) => new ImmutableSolidColorBrush(Color.Parse(color));

    /// <summary>The brush of a role, see <see cref="RowColors"/>.</summary>
    public IBrush Of(Role role) => role switch
    {
        Role.Ground => Ground, Role.Sheet => Sheet, Role.Ink => Ink, Role.Quiet => Quiet, Role.Selected => Selected,
        Role.SelectedRow => SelectedRow, Role.Warning => Warning, Role.OnMarked => OnMarked, Role.MarkedFrame => MarkedFrame,
        Role.MarkedWarning => MarkedWarning, _ => Accent,
    };

    private static Look From(Func<Role, IBrush> of, IBrush added, IBrush removed) => new(of(Role.Ground), of(Role.Sheet), of(Role.Ink),
        of(Role.Quiet), of(Role.Selected), of(Role.SelectedRow), added, removed, of(Role.Warning))
    {
        OnMarked = of(Role.OnMarked), MarkedFrame = of(Role.MarkedFrame), MarkedWarning = of(Role.MarkedWarning), Accent = of(Role.Accent),
    };

    private static Look Make(Palette p) => From(role => Brush(RowColors.Of(p, role)), Brush(p.Added), Brush(p.Removed));

    private static Look OfWindows()
    {
        static IBrush System(Role role)
        {
            var c = GetSysColor(WindowsColors.Of(role));
            return new ImmutableSolidColorBrush(Color.FromRgb((byte)c, (byte)(c >> 8), (byte)(c >> 16)));
        }
        return From(System, System(Role.Ink), System(Role.Ink));
    }

    [LibraryImport("user32")] private static partial uint GetSysColor(int index);

    /// <summary>A text box in the colours of the window; without a frame it is only its text until it has some.</summary>
    public void Dress(TextBox box, bool framed)
    {
        foreach (var state in (string[])["", "PointerOver", "Focused"])
        {
            box.Resources[$"TextControlBackground{state}"] = framed ? Sheet : Brushes.Transparent;
            box.Resources[$"TextControlBorderBrush{state}"] = framed ? (state == "Focused" ? Of(RowColors.Of(RowPart.BoxFrame, false)) : Ground) : Brushes.Transparent;
            box.Resources[$"TextControlForeground{state}"] = Ink;
            box.Resources[$"TextControlPlaceholderForeground{state}"] = Quiet;
        }
        box.CaretBrush = Ink;
        // The hint is text too, and must be as readable as the rest.
        box.PlaceholderForeground = Quiet;
        // The theme draws the hint at half strength, which no colour can make up for. Its own template says so, which
        // a style cannot overrule.
        if (box.Tag is not null) return;
        box.Tag = box;
        box.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Control>("PART_Placeholder") is { } hint) hint.Opacity = 1;
        };
    }
}

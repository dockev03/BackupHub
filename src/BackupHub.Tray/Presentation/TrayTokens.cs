using Avalonia.Media;
using Avalonia.Styling;

namespace BackupHub.Tray.Presentation;

/// <summary>
/// The only place of the tray where a colour is written: the tokens of docs/DESIGN-SYSTEM.md. The fixed state colours
/// (success, label-blue, danger, warning, label-gray) are shared by both themes; the surfaces come in a light and a dark
/// <see cref="ThemePalette"/>. The accent of the brand is never used for a state: orange means "warning" here.
/// </summary>
internal static class TrayTokens
{
    public static readonly Color Success = Color.Parse("#22C55E");
    public static readonly Color Info = Color.Parse("#3B82F6");
    public static readonly Color Danger = Color.Parse("#EF4444");
    public static readonly Color Warning = Color.Parse("#F59E0B");
    public static readonly Color Muted = Color.Parse("#8B9099");
    public static readonly Color OnColor = Color.Parse("#FFFFFF");
    public static readonly Color Ink = Color.Parse("#16171A");

    /// <summary>The soft drop shadow of the toasts (the "--shadow" token, translucent black).</summary>
    public static readonly Color Shadow = Color.Parse("#33000000");

    /// <summary>The accent of the default brand, used when the brand file gives none (or an invalid one).</summary>
    public static readonly Color DefaultAccent = Color.Parse("#F26A2E");

    /// <summary>Plus Jakarta Sans is not shipped with the tray: the system font of Windows stands in (decision 09b-2).</summary>
    public const string FontFamily = "Segoe UI Variable Text, Segoe UI, Inter, sans-serif";

    public static readonly ThemePalette Light = new(
        Background: Color.Parse("#ECEDEF"),
        Surface: Color.Parse("#FFFFFF"),
        Surface2: Color.Parse("#F5F5F7"),
        Border: Color.Parse("#E4E5E8"),
        Text: Color.Parse("#111214"),
        MutedText: Color.Parse("#7B7F87"),
        SubtleText: Color.Parse("#B3B6BC"),
        Ink: Color.Parse("#16171A"),
        InkForeground: Color.Parse("#FFFFFF"),
        SuccessSoft: Color.Parse("#DCFCE7"),
        DangerSoft: Color.Parse("#FEE2E2"));

    public static readonly ThemePalette Dark = new(
        Background: Color.Parse("#0E0F11"),
        Surface: Color.Parse("#17181B"),
        Surface2: Color.Parse("#1F2024"),
        Border: Color.Parse("#26282D"),
        Text: Color.Parse("#F3F4F6"),
        MutedText: Color.Parse("#9097A1"),
        SubtleText: Color.Parse("#5B616B"),
        Ink: Color.Parse("#F3F4F6"),
        InkForeground: Color.Parse("#111214"),
        SuccessSoft: Color.Parse("#12301F"),
        DangerSoft: Color.Parse("#3A1717"));

    public static ThemePalette For(ThemeVariant? variant) => variant == ThemeVariant.Dark ? Dark : Light;

    /// <summary>The accent written by the brand (#RRGGBB), or the default accent when it is absent or malformed.</summary>
    public static Color AccentOf(string? brandValue) =>
        brandValue is { Length: 7 } && brandValue[0] == '#' && Color.TryParse(brandValue, out var color) ? color : DefaultAccent;

    /// <summary>Mixes <paramref name="top"/> over <paramref name="bottom"/>: the soft backgrounds (accent, warning, info) derive from their colour.</summary>
    public static Color Blend(Color top, Color bottom, double amount)
    {
        byte Mix(byte a, byte b) => (byte)Math.Round((a * amount) + (b * (1 - amount)));
        return Color.FromRgb(Mix(top.R, bottom.R), Mix(top.G, bottom.G), Mix(top.B, bottom.B));
    }
}

/// <summary>The surface colours of one theme (light or dark), named as the tokens of the design system.</summary>
internal sealed record ThemePalette(
    Color Background,
    Color Surface,
    Color Surface2,
    Color Border,
    Color Text,
    Color MutedText,
    Color SubtleText,
    Color Ink,
    Color InkForeground,
    Color SuccessSoft,
    Color DangerSoft)
{
    public Color SoftOf(Color colour) => TrayTokens.Blend(colour, Surface, 0.16);
}

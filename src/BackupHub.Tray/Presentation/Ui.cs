using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Presentation;

/// <summary>Small builders shared by the status window and the toasts: every colour comes from a <see cref="ThemePalette"/>.</summary>
internal static class Ui
{
    public static readonly FontFamily Font = new(TrayTokens.FontFamily);

    public static IBrush Brush(Color color) => new SolidColorBrush(color);

    public static Color StateColour(TrayState state) => state switch
    {
        TrayState.Ok => TrayTokens.Success,
        TrayState.Running => TrayTokens.Info,
        TrayState.Failed => TrayTokens.Danger,
        TrayState.Warning => TrayTokens.Warning,
        _ => TrayTokens.Muted,
    };

    public static Color ResultColour(JobResult result) => result switch
    {
        JobResult.Succeeded => TrayTokens.Success,
        JobResult.Running => TrayTokens.Info,
        JobResult.Failed => TrayTokens.Danger,
        _ => TrayTokens.Muted,
    };

    public static TextBlock Text(string text, ThemePalette palette, double size = 13, FontWeight weight = FontWeight.Normal, bool muted = false) => new()
    {
        Text = text,
        FontFamily = Font,
        FontSize = size,
        FontWeight = weight,
        Foreground = Brush(muted ? palette.MutedText : palette.Text),
        TextWrapping = TextWrapping.Wrap,
    };

    public static Border Dot(Color color, double size = 10) => new()
    {
        Width = size,
        Height = size,
        CornerRadius = new CornerRadius(size / 2),
        Background = Brush(color),
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static Border Card(ThemePalette palette, Control child, double padding = 16) => new()
    {
        Background = Brush(palette.Surface),
        BorderBrush = Brush(palette.Border),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(22),
        Padding = new Thickness(padding),
        Child = child,
    };

    /// <summary>A pill button. The hover colours go through the resource keys of the Fluent template, so no stock colour shows.</summary>
    public static Button Pill(string text, Color background, Color hover, Color foreground, Color border, Action onClick, bool enabled = true)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = text, FontFamily = Font, FontSize = 13, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(16, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Background = Brush(background),
            Foreground = Brush(foreground),
            BorderBrush = Brush(border),
            BorderThickness = new Thickness(1),
            IsEnabled = enabled,
            Opacity = enabled ? 1 : 0.5,
        };
        foreach (var (key, value) in new (string, Color)[]
        {
            ("ButtonBackground", background), ("ButtonBackgroundPointerOver", hover), ("ButtonBackgroundPressed", hover), ("ButtonBackgroundDisabled", background),
            ("ButtonForeground", foreground), ("ButtonForegroundPointerOver", foreground), ("ButtonForegroundPressed", foreground), ("ButtonForegroundDisabled", foreground),
            ("ButtonBorderBrush", border), ("ButtonBorderBrushPointerOver", border), ("ButtonBorderBrushPressed", border), ("ButtonBorderBrushDisabled", border),
        })
        {
            button.Resources[key] = Brush(value);
        }

        button.Click += (_, _) => onClick();
        return button;
    }
}

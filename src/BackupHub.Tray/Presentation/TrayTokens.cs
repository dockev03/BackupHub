using Avalonia.Media;

namespace BackupHub.Tray.Presentation;

/// <summary>
/// The only place of the tray where a colour is written: the fixed tokens of docs/DESIGN-SYSTEM.md (success, label-blue,
/// danger, warning, label-gray, ink). The accent of the brand is never used for a state: orange means "warning" here.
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
}

using System.Diagnostics;

namespace BackupHub.Tray.Presentation;

/// <summary>
/// The two things the tray may open, both given by the agent: the web console and the folder of the logs. Anything else
/// (another scheme, credentials in the address, a relative or missing path) is refused instead of handed to the shell.
/// </summary>
internal static class ShellTargets
{
    public static Uri? TryParseConsoleUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && string.IsNullOrEmpty(uri.UserInfo)
            ? uri
            : null;

    public static string? TryParseLogFolder(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value) && Directory.Exists(value) ? value : null;
}

/// <summary>Opens a target in the shell of the user. A seam, so that the controller is testable without a desktop.</summary>
internal interface IShellLauncher
{
    void Open(string target);
}

internal sealed class ShellLauncher : IShellLauncher
{
    public void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
}

using Avalonia;
using Avalonia.Controls;
using BackupHub.Tray.Resources;

namespace BackupHub.Tray;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // One tray per session and per brand: a second start (logon shortcut and manual launch) ends quietly.
        using var single = new Mutex(true, @"Local\" + BrandInfo.ServiceName() + ".tray", out var first);
        if (!first)
        {
            return 0;
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();
}

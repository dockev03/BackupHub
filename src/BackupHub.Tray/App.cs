using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Ipc;
using BackupHub.Tray.Localization;
using BackupHub.Tray.Presentation;
using BackupHub.Tray.Resources;

namespace BackupHub.Tray;

/// <summary>
/// No window: the application lives in the notification area. It ends only with the session of the user (or if its
/// process is killed, which changes nothing for the backups): there is no "Quit" anywhere.
/// </summary>
internal sealed class App : Application
{
    public override void Initialize()
    {
        // Light and dark follow Windows (the default variant), live.
        RequestedThemeVariant = ThemeVariant.Default;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var client = new IpcClient(new NamedPipeTransport(IpcProtocol.PipeName(BrandInfo.ServiceName())));
            var link = new AgentLink(client, TimeProvider.System);
            var controller = new TrayController(link, client, new ShellLauncher(), TimeProvider.System, BrandInfo.ProductName(), MotionPreference.ReducedMotion(), new TraySettingsStore(TraySettingsStore.DefaultPath(BrandInfo.ServiceName())));
            TrayIcon.SetIcons(this, [controller.Icon]);
            controller.Start();
            desktop.Exit += (_, _) => controller.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}

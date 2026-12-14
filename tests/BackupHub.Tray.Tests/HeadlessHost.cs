using Avalonia;
using Avalonia.Headless;
using Avalonia.Skia;
using Avalonia.Themes.Fluent;

namespace BackupHub.Tray.Tests;

/// <summary>A tiny application for the rendering tests: Skia in memory, no window, no display.</summary>
public sealed class HeadlessApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessApp>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>Runs code on the UI thread of the headless application (one session for the whole run).</summary>
internal static class HeadlessHost
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(HeadlessApp)));

    public static Task<T> RunAsync<T>(Func<T> action) => Session.Value.Dispatch(action, TestContext.Current.CancellationToken);
}

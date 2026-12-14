using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Localization;
using BackupHub.Tray.Presentation;
using BackupHub.Tray.Resources;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Tests;

/// <summary>These tests switch the process-wide UI language: nothing else may run while they do.</summary>
[CollectionDefinition(nameof(UiCultureGroup), DisableParallelization = true)]
public sealed class UiCultureGroup;

/// <summary>
/// Draws the real status window and the toasts in the headless platform, in light and dark, in French and English.
/// PNG files are written only when TRAY_SHOTS names a folder; the test always checks that each frame renders.
/// </summary>
[Collection(nameof(UiCultureGroup))]
public sealed class StatusWindowPreviewTests
{
    private static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr");
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    public static TheoryData<string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var theme in new[] { "light", "dark" })
        {
            foreach (var scenario in new[] { "ok", "running", "failed", "stopped" })
            {
                data.Add(scenario, theme, "fr");
            }

            data.Add("failed", theme, "en");
            data.Add("running", theme, "en");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task TheStatusWindow_Renders(string scenario, string theme, string language)
    {
        var culture = language == "fr" ? French : English;
        var png = await HeadlessHost.RunAsync(() =>
        {
            Strings.UiCulture = culture;
            try
            {
                var status = Scenario(scenario);
                var assessment = TrayStateResolver.Resolve(status, DateTimeOffset.UtcNow);
                var notice = scenario == "failed" ? TrayController.NoticeFor("FORBIDDEN") : null;
                using var logo = new Bitmap(BrandInfo.OpenLogo()!);
                var window = new StatusWindow("BackupHub", TrayTokens.AccentOf(BrandInfo.TrayAccent()), logo, () => { }, () => { }, _ => { })
                {
                    RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light,
                };
                window.Update(StatusWindowModel.Build(assessment, status, notice, culture), LanguageChoice.System);
                window.Show();
                return Capture(window);
            }
            finally
            {
                Strings.UiCulture = French;
            }
        });

        Save($"status-{scenario}-{theme}-{language}.png", png);
    }

    [Theory]
    [InlineData("failed", "light", "fr")]
    [InlineData("failed", "dark", "fr")]
    [InlineData("recovered", "light", "en")]
    [InlineData("recovered", "dark", "en")]
    public async Task TheToasts_Render(string kind, string theme, string language)
    {
        var culture = language == "fr" ? French : English;
        var png = await HeadlessHost.RunAsync(() =>
        {
            Strings.UiCulture = culture;
            try
            {
                var request = kind == "failed"
                    ? new ToastRequest(ToastKind.Failed, Strings.Get("Toast_FailedTitle"), Strings.Format("Toast_FailedOne", null, "Base clients"))
                    : new ToastRequest(ToastKind.Recovered, Strings.Get("Toast_RecoveredTitle"), Strings.Format("Toast_RecoveredOne", null, "Base clients"));
                var toast = new ToastWindow(request, theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light, true, () => { });
                toast.Show();
                return Capture(toast);
            }
            finally
            {
                Strings.UiCulture = French;
            }
        });

        Save($"toast-{kind}-{theme}-{language}.png", png);
    }

    private static byte[] Capture(Window window)
    {
        using var frame = window.CaptureRenderedFrame()!;
        using var stream = new MemoryStream();
        frame.Save(stream, new PngBitmapEncoderOptions());
        window.Close();
        return stream.ToArray();
    }

    private static void Save(string name, byte[] png)
    {
        png.Length.Should().BeGreaterThan(2_000);
        if (Environment.GetEnvironmentVariable("TRAY_SHOTS") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name), png);
        }
    }

    private static IpcStatus? Scenario(string name)
    {
        var now = DateTimeOffset.UtcNow;
        var documentsId = Guid.NewGuid();
        var documents = TestData.Job("Documents", lastSuccess: now.AddHours(-3), outcome: IpcRunOutcome.Succeeded, nextRun: now.AddHours(5), id: documentsId);
        var photos = TestData.Job("Photos", lastSuccess: now.AddDays(-1), outcome: IpcRunOutcome.Succeeded, nextRun: now.AddHours(9));
        var clients = TestData.Job("Base clients", lastSuccess: now.AddHours(-20), outcome: IpcRunOutcome.Failed, nextRun: now.AddHours(1));
        var never = TestData.Job("Archives");
        return name switch
        {
            "ok" => TestData.Status([documents, photos]),
            "running" => TestData.Status([documents, photos, never], running: new IpcRunProgress(Guid.NewGuid(), documentsId, now, 0.46)),
            "failed" => TestData.Status([documents, photos, clients]),
            _ => null,
        };
    }
}

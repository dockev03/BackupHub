using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using BackupHub.Agent.Ipc;
using BackupHub.Tray.Presentation;
using BackupHub.Tray.State;

namespace BackupHub.Tray.Tests;

/// <summary>
/// Draws what the tray shows (the five icons, their tooltips, the menu in three situations) on one sheet, in light and
/// dark, to look at the result without a Windows desktop. Writes PNG files only when TRAY_SHOTS names a folder; the test
/// always checks that the sheet renders.
/// </summary>
public sealed class TrayPreviewTests
{
    private sealed record Theme(string Name, Color Desk, Color Surface, Color Text, Color Muted, Color Border, Color Taskbar);

    private static readonly Theme Light = new("light", Color.Parse("#ECEDEF"), Color.Parse("#FFFFFF"), Color.Parse("#111214"), Color.Parse("#7B7F87"), Color.Parse("#E4E5E8"), Color.Parse("#F3F3F3"));
    private static readonly Theme Dark = new("dark", Color.Parse("#0E0F11"), Color.Parse("#17181B"), Color.Parse("#F3F4F6"), Color.Parse("#9097A1"), Color.Parse("#26282D"), Color.Parse("#202020"));

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public async Task ThePreviewSheet_Renders_AndIsSavedWhenAskedFor(string name)
    {
        var theme = name == "light" ? Light : Dark;
        var folder = Environment.GetEnvironmentVariable("TRAY_SHOTS");

        var png = await HeadlessHost.RunAsync(() =>
        {
            var window = new Window { Width = 1180, Height = 960, Content = Sheet(theme), Background = new SolidColorBrush(theme.Desk) };
            window.Show();
            using var frame = window.CaptureRenderedFrame()!;
            using var stream = new MemoryStream();
            frame.Save(stream, new PngBitmapEncoderOptions());
            window.Close();
            return stream.ToArray();
        });

        png.Length.Should().BeGreaterThan(10_000);
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, $"tray-{theme.Name}.png"), png, TestContext.Current.CancellationToken);
        }
    }

    private static ScrollViewer Sheet(Theme theme)
    {
        var now = DateTimeOffset.UtcNow;
        var running = new IpcRunProgress(Guid.NewGuid(), Guid.NewGuid(), now, 0.46);
        var jobs = new[]
        {
            TestData.Job("Documents", lastSuccess: now.AddHours(-3), outcome: IpcRunOutcome.Succeeded, nextRun: now.AddHours(5)),
            TestData.Job("Photos", lastSuccess: now.AddDays(-1), outcome: IpcRunOutcome.Succeeded, nextRun: now.AddHours(9)),
            TestData.Job("Base clients", lastSuccess: now.AddHours(-20), outcome: IpcRunOutcome.Failed, nextRun: now.AddHours(1)),
        };
        var ok = TestData.Status(jobs.Where(j => j.LastOutcome == IpcRunOutcome.Succeeded));
        var failed = TestData.Status(jobs);
        var warning = TestData.Status(jobs.Take(2), IpcConnectionState.Disconnected);
        var runningStatus = TestData.Status(jobs, running: running);

        var scenarios = new (string Title, IpcStatus? Status, string? Notice)[]
        {
            ("Tout va bien", ok, null),
            ("Sauvegarde en cours", runningStatus, null),
            ("Dernière sauvegarde en échec", failed, null),
            ("Serveur injoignable", warning, null),
            ("Service arrêté", null, null),
            ("Utilisateur standard : action refusée", ok, TrayController.NoticeFor("FORBIDDEN")),
        };

        var grid = new UniformGrid { Columns = 3, Margin = new Thickness(24) };
        foreach (var (title, status, notice) in scenarios)
        {
            grid.Children.Add(Card(theme, title, status, notice));
        }

        return new ScrollViewer { Content = grid };
    }

    private static Border Card(Theme theme, string title, IpcStatus? status, string? notice)
    {
        var assessment = TrayStateResolver.Resolve(status, DateTimeOffset.UtcNow);
        var tooltip = TooltipFormatter.Format("BackupHub", assessment, status);
        var menu = TrayMenuModel.Build(new TrayMenuContext(assessment, status, status is null ? null : @"C:\ProgramData\BackupHub\logs", notice, "BackupHub"));

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(Label(theme, title, 13, FontWeight.SemiBold, theme.Text));

        // The notification area: the icon at 16, 24 and 32 px on a taskbar.
        var taskbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(12, 8), HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var size in new[] { 16, 24, 32 })
        {
            taskbar.Children.Add(new Image { Source = TrayIconRenderer.Render(assessment.State, 0, TrayIconRenderer.DefaultSize), Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center });
        }

        stack.Children.Add(new Border { Background = new SolidColorBrush(theme.Taskbar), CornerRadius = new CornerRadius(10), Child = taskbar });

        // The tooltip, then the menu, in the same ink surface as the design system's popovers.
        stack.Children.Add(new Border
        {
            Background = new SolidColorBrush(theme.Text),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = Label(theme, tooltip, 12, FontWeight.Normal, theme.Surface),
        });
        stack.Children.Add(MenuView(theme, menu));
        return new Border { Margin = new Thickness(8), Padding = new Thickness(16), CornerRadius = new CornerRadius(26), Background = new SolidColorBrush(theme.Surface), BorderBrush = new SolidColorBrush(theme.Border), BorderThickness = new Thickness(1), Child = stack };
    }

    private static Border MenuView(Theme theme, IReadOnlyList<MenuEntry> entries)
    {
        var panel = new StackPanel { Spacing = 1 };
        foreach (var entry in entries)
        {
            if (entry.IsSeparator)
            {
                panel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(theme.Border), Margin = new Thickness(0, 4) });
                continue;
            }

            var suffix = entry.Children is { Count: > 0 } ? "   ›" : string.Empty;
            panel.Children.Add(Label(theme, entry.Text + suffix, 12.5, FontWeight.Normal, entry.Enabled ? theme.Text : theme.Muted));
            if (entry.Id == TrayMenuIds.RunNow && entry.Children is { Count: > 0 } children)
            {
                foreach (var child in children)
                {
                    panel.Children.Add(new Border { Margin = new Thickness(18, 0, 0, 0), Child = Label(theme, "• " + child.Text, 12, FontWeight.Normal, child.Enabled ? theme.Muted : theme.Border) });
                }
            }
        }

        return new Border { Background = new SolidColorBrush(theme.Desk), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 8), Child = panel };
    }

    private static TextBlock Label(Theme theme, string text, double size, FontWeight weight, Color color) =>
        new() { Text = text, FontSize = size, FontWeight = weight, Foreground = new SolidColorBrush(color), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2) };
}

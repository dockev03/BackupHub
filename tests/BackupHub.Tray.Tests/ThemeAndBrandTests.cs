using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using BackupHub.Tray.Presentation;
using BackupHub.Tray.Resources;

namespace BackupHub.Tray.Tests;

/// <summary>The palettes are the tokens of docs/DESIGN-SYSTEM.md; the brand gives the accent and the logo, never a state colour.</summary>
public sealed partial class ThemeAndBrandTests
{
    private static string Root
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BackupHub.sln")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    private static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    [Theory]
    [InlineData("--bg", 0)]
    [InlineData("--surface", 1)]
    [InlineData("--surface-2", 2)]
    [InlineData("--border", 3)]
    [InlineData("--text", 4)]
    [InlineData("--muted", 5)]
    [InlineData("--subtle", 6)]
    public void ThePalettes_AreTheTokensOfTheDesignSystem(string token, int index)
    {
        var (light, dark) = Row(token);
        var lightPalette = new[] { TrayTokens.Light.Background, TrayTokens.Light.Surface, TrayTokens.Light.Surface2, TrayTokens.Light.Border, TrayTokens.Light.Text, TrayTokens.Light.MutedText, TrayTokens.Light.SubtleText };
        var darkPalette = new[] { TrayTokens.Dark.Background, TrayTokens.Dark.Surface, TrayTokens.Dark.Surface2, TrayTokens.Dark.Border, TrayTokens.Dark.Text, TrayTokens.Dark.MutedText, TrayTokens.Dark.SubtleText };

        Hex(lightPalette[index]).Should().Be(light);
        Hex(darkPalette[index]).Should().Be(dark);
    }

    [Fact]
    public void TheInkAndTheSoftStateColours_AreTheTokensToo()
    {
        var (ink, inkDark) = Row("--ink` / `--ink-fg");
        ink.Should().Be(Hex(TrayTokens.Light.Ink));
        inkDark.Should().Be(Hex(TrayTokens.Dark.Ink));
        var (successSoft, successSoftDark) = SoftRow("--success");
        Hex(TrayTokens.Light.SuccessSoft).Should().Be(successSoft);
        Hex(TrayTokens.Dark.SuccessSoft).Should().Be(successSoftDark);
        var (dangerSoft, dangerSoftDark) = SoftRow("--danger");
        Hex(TrayTokens.Light.DangerSoft).Should().Be(dangerSoft);
        Hex(TrayTokens.Dark.DangerSoft).Should().Be(dangerSoftDark);
    }

    [Fact]
    public void TheStateColours_AreTheFixedTokens_AndTheAccentIsNotAmongThem()
    {
        Hex(TrayTokens.Success).Should().Be("#22C55E");
        Hex(TrayTokens.Danger).Should().Be("#EF4444");
        Hex(TrayTokens.Warning).Should().Be("#F59E0B");
        Hex(TrayTokens.Info).Should().Be("#3B82F6");
        new[] { TrayTokens.Success, TrayTokens.Danger, TrayTokens.Warning, TrayTokens.Info, TrayTokens.Muted }.Should().NotContain(TrayTokens.DefaultAccent);
        Ui.StateColour(State.TrayState.Failed).Should().Be(TrayTokens.Danger);
    }

    [Fact]
    public void TheVariantOfWindows_PicksThePalette()
    {
        TrayTokens.For(ThemeVariant.Dark).Should().BeSameAs(TrayTokens.Dark);
        TrayTokens.For(ThemeVariant.Light).Should().BeSameAs(TrayTokens.Light);
        TrayTokens.For(null).Should().BeSameAs(TrayTokens.Light);
    }

    [Theory]
    [InlineData("#112233", "#112233")]
    [InlineData("#f26a2e", "#F26A2E")]
    [InlineData(null, "#F26A2E")]
    [InlineData("", "#F26A2E")]
    [InlineData("red", "#F26A2E")]
    [InlineData("#12345", "#F26A2E")]
    [InlineData("#1234567", "#F26A2E")]
    [InlineData("#GG0000", "#F26A2E")]
    public void TheAccent_ComesFromTheBrand_OrTheDefaultWhenAbsentOrInvalid(string? value, string expected) =>
        Hex(TrayTokens.AccentOf(value)).Should().Be(expected);

    [Fact]
    public void TheBuiltClient_IsStampedWithTheAccentAndCarriesTheLogoOfTheBrand()
    {
        var brand = File.ReadAllText(Path.Combine(Root, "branding", "default", "agent-brand.json"));
        var accent = Regex.Match(brand, "\"trayAccent\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
        var icon = Regex.Match(brand, "\"trayIcon\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;

        BrandInfo.TrayAccent().Should().Be(accent);
        using var logo = BrandInfo.OpenLogo();
        logo.Should().NotBeNull();
        using var stream = new MemoryStream();
        logo!.CopyTo(stream);
        stream.ToArray().Should().Equal(File.ReadAllBytes(Path.Combine(Root, "branding", "default", icon)));
    }

    [Fact]
    public async Task TheLogoOfTheBrand_CanBeDecoded()
    {
        var size = await HeadlessHost.RunAsync(() =>
        {
            using var stream = BrandInfo.OpenLogo()!;
            using var bitmap = new Bitmap(stream);
            return bitmap.PixelSize.Width;
        });

        size.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task TheStatusWindow_ShowsTheNameOfTheBrandAndFollowsTheTheme()
    {
        var shown = await HeadlessHost.RunAsync(() =>
        {
            var status = TestData.Status();
            var model = StatusWindowModel.Build(State.TrayStateResolver.Resolve(status, TestData.Now), status, null);
            var window = new StatusWindow("Acme Backup", TrayTokens.AccentOf("#112233"), null, () => { }, () => { }, _ => { });
            window.RequestedThemeVariant = ThemeVariant.Dark;
            window.Update(model, Localization.LanguageChoice.System);
            window.Show();
            var texts = Texts(window.Content!);
            var background = ((SolidColorBrush)window.Background!).Color;
            window.Close();
            return (texts, background, window.Title);
        });

        shown.Title.Should().Be("Acme Backup");
        shown.texts.Should().Contain("Acme Backup");
        shown.background.Should().Be(TrayTokens.Dark.Background);
    }

    private static List<string> Texts(object content)
    {
        var found = new List<string>();
        void Walk(Avalonia.Visual visual)
        {
            if (visual is TextBlock { Text: { } text })
            {
                found.Add(text);
            }

            foreach (var child in visual.GetVisualChildren())
            {
                Walk(child);
            }
        }

        Walk((Avalonia.Visual)content);
        return found;
    }

    private static (string Light, string Dark) Row(string token)
    {
        var line = File.ReadAllLines(Path.Combine(Root, "docs", "DESIGN-SYSTEM.md")).First(l => l.StartsWith("| `" + token + "`", StringComparison.Ordinal));
        var hex = HexValue().Matches(line).Select(m => m.Value.ToUpperInvariant()).ToList();
        return (hex[0], hex.Count > 1 ? hex[1] : hex[0]);
    }

    private static (string Light, string Dark) SoftRow(string token)
    {
        var line = File.ReadAllLines(Path.Combine(Root, "docs", "DESIGN-SYSTEM.md")).First(l => l.StartsWith("| `" + token + "` / `-soft`", StringComparison.Ordinal));
        var hex = HexValue().Matches(line).Select(m => m.Value.ToUpperInvariant()).ToList();
        return (hex[1], hex[^1]);
    }

    [GeneratedRegex("#[0-9A-Fa-f]{6}")]
    private static partial Regex HexValue();
}

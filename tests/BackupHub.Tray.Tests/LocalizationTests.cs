using System.Globalization;
using System.Text.RegularExpressions;
using BackupHub.Tray.Localization;
using BackupHub.Tray.Resources;

namespace BackupHub.Tray.Tests;

public sealed partial class LocalizationTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "tray-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    [Fact]
    public void EveryKey_ExistsInBothLanguages_WithTheSamePlaceholders()
    {
        foreach (var key in Strings.Keys())
        {
            var french = Strings.Get(key, Localization.Localization.French);
            var english = Strings.Get(key, Localization.Localization.English);

            Placeholders().Matches(english).Select(m => m.Value).Order().Should().Equal(Placeholders().Matches(french).Select(m => m.Value).Order(), key);
        }
    }

    [Fact]
    public void English_IsNotJustTheFrenchCopied()
    {
        var same = Strings.Keys()
            .Where(k => Strings.Get(k, Localization.Localization.English) == Strings.Get(k, Localization.Localization.French))
            .ToList();

        // Language names, the bare product placeholder and the symmetric format are the only identical values.
        same.Should().BeSubsetOf(["Language_French", "Language_English", "About_Product", "Tooltip_Title"]);
    }

    [Theory]
    [InlineData(LanguageChoice.System, "en-US", "en")]
    [InlineData(LanguageChoice.System, "en-GB", "en")]
    [InlineData(LanguageChoice.System, "fr-FR", "fr")]
    [InlineData(LanguageChoice.System, "de-DE", "fr")]
    [InlineData(LanguageChoice.French, "en-US", "fr")]
    [InlineData(LanguageChoice.English, "fr-FR", "en")]
    public void TheLanguage_FollowsTheSystemUnlessTheUserChose(LanguageChoice choice, string system, string expected) =>
        Localization.Localization.Resolve(choice, CultureInfo.GetCultureInfo(system)).TwoLetterISOLanguageName.Should().Be(expected);

    [Fact]
    public void TheChoice_IsSavedPerUser_AndReadBack()
    {
        var store = new TraySettingsStore(Path.Combine(_folder, "tray.json"));
        store.LoadLanguage().Should().Be(LanguageChoice.System);

        store.SaveLanguage(LanguageChoice.English);

        new TraySettingsStore(Path.Combine(_folder, "tray.json")).LoadLanguage().Should().Be(LanguageChoice.English);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"language\":\"klingon\"}")]
    [InlineData("{\"language\":42}")]
    [InlineData("{\"language\":\"7\"}")]
    public void AHostileOrBrokenFile_MeansTheSystemLanguage(string content)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "tray.json");
        File.WriteAllText(path, content);

        new TraySettingsStore(path).LoadLanguage().Should().Be(LanguageChoice.System);
    }

    [Fact]
    public void AFileTooBig_IsIgnored_AndAnUnwritablePlaceDoesNotThrow()
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "tray.json");
        File.WriteAllText(path, "{\"language\":\"english\"" + new string(' ', 10_000) + "}");
        new TraySettingsStore(path).LoadLanguage().Should().Be(LanguageChoice.System);

        // A file where the folder should be: the write fails quietly.
        var blocker = Path.Combine(_folder, "blocker");
        File.WriteAllText(blocker, "x");
        var act = () => new TraySettingsStore(Path.Combine(blocker, "tray.json")).SaveLanguage(LanguageChoice.French);
        act.Should().NotThrow();
    }

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex Placeholders();
}

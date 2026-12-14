using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BackupHub.Tray.Localization;

/// <summary>What the user chose in the status window. The default follows the language of Windows.</summary>
public enum LanguageChoice
{
    System,
    French,
    English,
}

/// <summary>The two languages of the tray (French is the neutral resource, English the satellite).</summary>
internal static class Localization
{
    public static readonly CultureInfo French = CultureInfo.GetCultureInfo("fr");
    public static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    /// <summary>A system language other than English or French falls back on French, like the resources do.</summary>
    public static CultureInfo Resolve(LanguageChoice choice, CultureInfo system) => choice switch
    {
        LanguageChoice.French => French,
        LanguageChoice.English => English,
        _ => system.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase) ? English : French,
    };
}

/// <summary>
/// The only setting of the tray, kept per user (<c>%LOCALAPPDATA%\&lt;service name&gt;\tray.json</c>): a missing,
/// unreadable or hostile file means "system language", and a write that fails is ignored (the choice then lasts for
/// the session only). Nothing here can reach the agent: the tray has no configuration of the service.
/// </summary>
internal sealed class TraySettingsStore(string path)
{
    private const int MaxBytes = 4096;

    public static string DefaultPath(string serviceName) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), serviceName, "tray.json");

    public LanguageChoice LoadLanguage()
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxBytes)
            {
                return LanguageChoice.System;
            }

            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("language", out var value)
                && value.ValueKind == JsonValueKind.String
                && value.GetString() is { } text
                && Enum.TryParse<LanguageChoice>(text, true, out var choice)
                && Enum.IsDefined(choice)
                    ? choice
                    : LanguageChoice.System;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return LanguageChoice.System;
        }
    }

    public void SaveLanguage(LanguageChoice choice)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, "{\"language\":\"" + choice.ToString().ToLowerInvariant() + "\"}", new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not saved: the choice lasts until the tray ends.
        }
    }
}

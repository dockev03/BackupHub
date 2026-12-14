using System.Globalization;
using System.Reflection;
using System.Resources;

namespace BackupHub.Tray.Resources;

/// <summary>Every visible text of the tray lives in Strings.resx: no sentence in the code, no product name.</summary>
internal static class Strings
{
    private static readonly ResourceManager Manager = new("BackupHub.Tray.Resources.Strings", typeof(Strings).Assembly);

    /// <summary>
    /// The language of the texts and dates when a call does not name one: the system language until the user picks
    /// another in the status window (see <see cref="Localization"/>). Set on the UI thread only.
    /// </summary>
    public static CultureInfo UiCulture { get; set; } = CultureInfo.CurrentUICulture;

    public static string Get(string key, CultureInfo? culture = null) =>
        Manager.GetString(key, culture ?? UiCulture) ?? throw new MissingManifestResourceException("Missing string: " + key);

    public static string Format(string key, CultureInfo? culture, params object[] args) =>
        string.Format(culture ?? UiCulture, Get(key, culture), args);

    /// <summary>All the keys of the neutral resource, for the tests that guard the texts.</summary>
    public static IReadOnlyList<string> Keys()
    {
        // The set belongs to the manager (shared with Get): it must not be disposed here.
        var set = Manager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
        return [.. set.Cast<System.Collections.DictionaryEntry>().Select(e => (string)e.Key)];
    }
}

/// <summary>The brand stamped into the assembly at build time (build/AgentBrand.props): never a name typed in the code.</summary>
internal static class BrandInfo
{
    public static string ServiceName() => Metadata("BackupHub.ServiceName") ?? Assembly.GetExecutingAssembly().GetName().Name!.ToLowerInvariant();

    public static string ProductName() => Metadata("BackupHub.ProductName") ?? Assembly.GetExecutingAssembly().GetName().Name!;

    /// <summary>The accent colour written in the brand file (#RRGGBB), null when the brand does not give one.</summary>
    public static string? TrayAccent() => Metadata("BackupHub.TrayAccent");

    /// <summary>The logo of the brand (file named by <c>trayIcon</c>), embedded at build time; null when there is none.</summary>
    public static Stream? OpenLogo() => Assembly.GetExecutingAssembly().GetManifestResourceStream("BackupHub.Tray.BrandIcon");

    private static string? Metadata(string key)
    {
        var value = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

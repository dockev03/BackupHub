using System.Text.RegularExpressions;

namespace BackupHub.Domain.Branding;

/// <summary>One text setting of the brand: its key, where it sits in <c>brand.json</c> and its validation rule.</summary>
/// <param name="Validate">Returns an error message, or null when the value is acceptable.</param>
public sealed record BrandField(string Key, IReadOnlyList<string> JsonPath, Func<string, string?> Validate);

/// <summary>
/// The overridable brand settings (W01). Every layer (database, mounted folder, embedded default) and the
/// administration API speak this flat key space; <see cref="BrandJsonReader"/> maps it to the nested
/// <c>brand.json</c>. Rules mirror the front's <c>parseBrand</c>: a value that passes can never inject CSS or markup.
/// </summary>
public static partial class BrandFields
{
    public const int ProductNameMaxLength = 60;
    public const int TaglineMaxLength = 120;
    public const int FooterMaxLength = 200;
    public const int UrlMaxLength = 2048;
    public const int EmailMaxLength = 254;

    /// <summary>Maximum size of a <c>brand.json</c> read from the mounted folder.</summary>
    public const int BrandJsonMaxBytes = 64 * 1024;

    private static readonly Regex HexColor = HexColorPattern();
    private static readonly Regex CssLength = CssLengthPattern();
    private static readonly Regex FontName = FontNamePattern();
    private static readonly Regex HttpUrl = HttpUrlPattern();
    private static readonly Regex Email = EmailPattern();
    private static readonly Regex AssetFile = AssetFilePattern();

    public static IReadOnlyList<BrandField> All { get; } =
    [
        new("productName", ["productName"], Text(ProductNameMaxLength, optional: false)),
        new("tagline", ["tagline"], Text(TaglineMaxLength, optional: true)),
        new("defaultLocale", ["defaultLocale"], OneOf("fr", "en")),
        new("accent", ["theme", "accent"], Matches(HexColor, "Must be a #RRGGBB color.")),
        new("accentSecondary", ["theme", "accentSecondary"], Matches(HexColor, "Must be a #RRGGBB color.")),
        new("accentSoft", ["theme", "accentSoft"], Matches(HexColor, "Must be a #RRGGBB color.")),
        new("accentForeground", ["theme", "accentForeground"], Matches(HexColor, "Must be a #RRGGBB color.")),
        new("radius", ["theme", "radius"], Matches(CssLength, "Must be a length from 0px to 60px.")),
        new("defaultTheme", ["theme", "defaultTheme"], OneOf("light", "dark")),
        new("fontSans", ["theme", "fontSans"], Matches(FontName, "Must be a font name (letters, digits, spaces, hyphens).")),
        new("fontMono", ["theme", "fontMono"], Matches(FontName, "Must be a font name (letters, digits, spaces, hyphens).")),
        new("supportLink", ["links", "support"], Url()),
        new("legalLink", ["links", "legal"], Url()),
        new("documentationLink", ["links", "documentation"], Url()),
        new("supportEmail", ["supportEmail"], EmailAddress()),
        new("footer", ["footer"], Text(FooterMaxLength, optional: true)),
    ];

    private static readonly Dictionary<string, BrandField> ByKey = All.ToDictionary(f => f.Key, StringComparer.Ordinal);

    public static BrandField? Find(string key) => ByKey.GetValueOrDefault(key);

    /// <summary>A plain file name with an image extension: no path separator, no traversal.</summary>
    public static bool IsAssetFileName(string? name) => name is { Length: > 0 and <= 128 } && AssetFile.IsMatch(name);

    private static Func<string, string?> Text(int maxLength, bool optional) => value =>
    {
        if (value.Length == 0 || string.IsNullOrWhiteSpace(value))
        {
            return optional && value.Length == 0 ? null : "Must not be empty.";
        }

        if (value.Length > maxLength)
        {
            return $"Must be at most {maxLength} characters.";
        }

        // Brand texts are escaped wherever they are shown; markup and control characters are refused up front as well.
        return value.Any(c => char.IsControl(c) || c is '<' or '>') ? "Must not contain markup or control characters." : null;
    };

    private static Func<string, string?> OneOf(params string[] allowed) => value =>
        allowed.Contains(value, StringComparer.Ordinal) ? null : $"Must be one of: {string.Join(", ", allowed)}.";

    private static Func<string, string?> Matches(Regex pattern, string message) => value =>
        pattern.IsMatch(value) ? null : message;

    private static Func<string, string?> Url() => value =>
        value.Length == 0 || (value.Length <= UrlMaxLength && HttpUrl.IsMatch(value)) ? null : "Must be an http(s) URL.";

    private static Func<string, string?> EmailAddress() => value =>
        value.Length == 0 || (value.Length <= EmailMaxLength && Email.IsMatch(value)) ? null : "Must be an e-mail address.";

    // \z, never $: "$" also matches before a trailing newline.
    [GeneratedRegex(@"^#[0-9a-fA-F]{6}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex HexColorPattern();

    [GeneratedRegex(@"^(?:[0-9]|[1-5][0-9]|60)px\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex CssLengthPattern();

    [GeneratedRegex(@"^[\p{L}\p{N} -]{1,64}\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex FontNamePattern();

    [GeneratedRegex(@"^https?://[^\s""'<>]+\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex HttpUrlPattern();

    [GeneratedRegex(@"^[^\s@<>""]+@[^\s@<>""]+\.[^\s@<>""]+\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]+)*\.(?:svg|png|webp|ico)\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 200)]
    private static partial Regex AssetFilePattern();
}

namespace BackupHub.Domain.Branding;

public sealed record BrandLogos(string Light, string Dark, string Icon, string Favicon)
{
    public string For(BrandAssetSlot slot) => slot switch
    {
        BrandAssetSlot.Light => Light,
        BrandAssetSlot.Dark => Dark,
        BrandAssetSlot.Icon => Icon,
        BrandAssetSlot.Favicon => Favicon,
        _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, null),
    };
}

public sealed record BrandTheme(
    string Accent,
    string AccentSecondary,
    string AccentSoft,
    string AccentForeground,
    string Radius,
    string DefaultTheme,
    string FontSans,
    string FontMono);

public sealed record BrandLinks(string Support, string Legal, string Documentation);

/// <summary>
/// The effective brand, in the shape of <c>brand.json</c> (WHITE-LABEL.md). Public: it is what
/// <c>GET /api/v1/branding</c> returns, so it holds nothing private. <see cref="Version"/> changes with any
/// text or image, so the front can refresh title, favicon and logos.
/// </summary>
public sealed record BrandDocument(
    string ProductName,
    string Tagline,
    string DefaultLocale,
    BrandLogos Logos,
    BrandTheme Theme,
    BrandLinks Links,
    string SupportEmail,
    string Footer,
    string Version)
{
    /// <summary>Builds the document from a complete set of <see cref="BrandFields"/> values.</summary>
    public static BrandDocument From(IReadOnlyDictionary<string, string> values, BrandLogos logos, string version)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(logos);
        string V(string key) => values.TryGetValue(key, out var value)
            ? value
            : throw new InvalidOperationException($"Brand value '{key}' is missing.");

        return new BrandDocument(
            V("productName"),
            V("tagline"),
            V("defaultLocale"),
            logos,
            new BrandTheme(V("accent"), V("accentSecondary"), V("accentSoft"), V("accentForeground"), V("radius"), V("defaultTheme"), V("fontSans"), V("fontMono")),
            new BrandLinks(V("supportLink"), V("legalLink"), V("documentationLink")),
            V("supportEmail"),
            V("footer"),
            version);
    }
}

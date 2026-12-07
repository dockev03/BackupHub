using System.Text.Json;

namespace BackupHub.Domain.Branding;

/// <summary>
/// Brand overrides entered in Administration > Marque (W01). A single row for the whole instance:
/// ADR-0014 keeps the brand global in v1, so this entity has no <c>TenantId</c> and no tenant filter.
/// A brand per tenant is a post-v1 change (new entity or column), not something to anticipate here.
/// </summary>
public sealed class BrandSettings
{
    /// <summary>The only row.</summary>
    public static readonly Guid SingletonId = new("0193a1c0-0000-7000-8000-0000000000b1");

    private BrandSettings()
    {
    }

    public Guid Id { get; private init; } = SingletonId;

    /// <summary>JSON object of <see cref="BrandFields"/> key to value; only the fields that differ from the lower layers.</summary>
    public string Overrides { get; private set; } = "{}";

    public DateTimeOffset UpdatedAt { get; private set; }

    public static BrandSettings Create(DateTimeOffset now) => new() { UpdatedAt = now };

    public IReadOnlyDictionary<string, string> GetOverrides() =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(Overrides) ?? [];

    public void SetOverrides(IReadOnlyDictionary<string, string> overrides, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        Overrides = JsonSerializer.Serialize(overrides);
        UpdatedAt = now;
    }
}

/// <summary>An uploaded brand image. At most one per <see cref="BrandAssetSlot"/>; global like <see cref="BrandSettings"/> (ADR-0014).</summary>
public sealed class BrandAsset
{
    private BrandAsset()
    {
    }

    public BrandAssetSlot Slot { get; private init; }

    /// <summary>Detected from the content, never taken from the upload.</summary>
    public string ContentType { get; private set; } = string.Empty;

    public string Extension { get; private set; } = string.Empty;

    public byte[] Data { get; private set; } = [];

    public DateTimeOffset UpdatedAt { get; private set; }

    public string FileName => $"custom-{Slot.Name()}.{Extension}";

    public static BrandAsset Create(BrandAssetSlot slot, BrandAssetInspection inspection, byte[] data, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        var asset = new BrandAsset { Slot = slot };
        asset.Replace(inspection, data, now);
        return asset;
    }

    public void Replace(BrandAssetInspection inspection, byte[] data, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        ArgumentNullException.ThrowIfNull(data);
        if (!inspection.IsValid)
        {
            throw new ArgumentException("The asset was not validated.", nameof(inspection));
        }

        ContentType = inspection.ContentType!;
        Extension = inspection.Extension!;
        Data = data;
        UpdatedAt = now;
    }
}

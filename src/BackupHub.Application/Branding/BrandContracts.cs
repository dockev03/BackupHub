using BackupHub.Domain.Branding;

namespace BackupHub.Application.Branding;

/// <summary>An image of the active brand, ready to serve.</summary>
public sealed record BrandAssetContent(string FileName, string ContentType, byte[] Data, string ETag);

/// <summary>The active brand at a given moment: texts, and the images by file name.</summary>
/// <param name="Sources">Where each setting comes from: <c>database</c>, <c>directory</c> or <c>default</c>. Image slots are <c>logo.light</c>...</param>
public sealed record BrandSnapshot(
    BrandDocument Brand,
    IReadOnlyDictionary<string, BrandAssetContent> Assets,
    IReadOnlyDictionary<string, string> Sources);

/// <summary>
/// The brand of this instance (W01). Injected wherever a product name, a link or a logo is shown: pages, e-mails,
/// notifications, the TOTP issuer. Layers, highest first: database overrides, mounted folder, embedded default.
/// </summary>
public interface IBrandProvider
{
    Task<BrandSnapshot> GetAsync(CancellationToken cancellationToken);
}

/// <summary>State shown by Administration > Marque.</summary>
/// <param name="Overrides">What is stored in the database (the fields that differ from the lower layers).</param>
public sealed record BrandAdminState(
    BrandDocument Brand,
    IReadOnlyDictionary<string, string> Sources,
    IReadOnlyDictionary<string, string> Overrides,
    int MaxAssetBytes);

public sealed record BrandUpdateResult(BrandAdminState? State, IReadOnlyDictionary<string, string> Errors)
{
    public bool Succeeded => State is not null;
}

public sealed record BrandAssetResult(BrandAdminState? State, string? Error)
{
    public bool Succeeded => State is not null;
}

/// <summary>Changes the brand from the administration screen. Each change takes effect at once, without restart.</summary>
public interface IBrandAdmin
{
    Task<BrandAdminState> GetStateAsync(CancellationToken cancellationToken);

    /// <summary>Replaces the overrides: a null value (or a value equal to what the lower layers give) is inherited.</summary>
    Task<BrandUpdateResult> UpdateAsync(IReadOnlyDictionary<string, string?> submitted, CancellationToken cancellationToken);

    Task<BrandAssetResult> SetAssetAsync(BrandAssetSlot slot, byte[] data, CancellationToken cancellationToken);

    Task<BrandAdminState> RemoveAssetAsync(BrandAssetSlot slot, CancellationToken cancellationToken);

    /// <summary>Drops every override and uploaded image.</summary>
    Task<BrandAdminState> ResetAsync(CancellationToken cancellationToken);
}

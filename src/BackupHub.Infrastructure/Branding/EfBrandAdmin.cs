using BackupHub.Application.Branding;
using BackupHub.Domain.Branding;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Branding;

internal sealed class EfBrandAdmin(
    BackupHubDbContext db,
    BrandProvider provider,
    IOptions<BrandingOptions> options,
    TimeProvider timeProvider) : IBrandAdmin
{
    public async Task<BrandAdminState> GetStateAsync(CancellationToken cancellationToken)
    {
        var snapshot = await provider.GetAsync(cancellationToken);
        var settings = await db.BrandSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return new BrandAdminState(snapshot.Brand, snapshot.Sources, settings?.GetOverrides() ?? new Dictionary<string, string>(), options.Value.MaxAssetBytes);
    }

    public async Task<BrandUpdateResult> UpdateAsync(IReadOnlyDictionary<string, string?> submitted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(submitted);
        var errors = BrandResolver.Validate(submitted);
        if (errors.Count > 0)
        {
            return new BrandUpdateResult(null, errors);
        }

        var overrides = BrandResolver.Diff(submitted, provider.GetBaselineValues());
        var now = timeProvider.GetUtcNow();
        var settings = await db.BrandSettings.SingleOrDefaultAsync(cancellationToken);
        if (settings is null)
        {
            settings = BrandSettings.Create(now);
            db.BrandSettings.Add(settings);
        }

        settings.SetOverrides(overrides, now);
        await db.SaveChangesAsync(cancellationToken);
        provider.Invalidate();
        return new BrandUpdateResult(await GetStateAsync(cancellationToken), errors);
    }

    public async Task<BrandAssetResult> SetAssetAsync(BrandAssetSlot slot, byte[] data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        var inspection = BrandAssetInspector.Inspect(data, options.Value.MaxAssetBytes);
        if (!inspection.IsValid)
        {
            return new BrandAssetResult(null, inspection.Error);
        }

        var now = timeProvider.GetUtcNow();
        var existing = await db.BrandAssets.SingleOrDefaultAsync(a => a.Slot == slot, cancellationToken);
        if (existing is null)
        {
            db.BrandAssets.Add(BrandAsset.Create(slot, inspection, data, now));
        }
        else
        {
            existing.Replace(inspection, data, now);
        }

        await db.SaveChangesAsync(cancellationToken);
        provider.Invalidate();
        return new BrandAssetResult(await GetStateAsync(cancellationToken), null);
    }

    public async Task<BrandAdminState> RemoveAssetAsync(BrandAssetSlot slot, CancellationToken cancellationToken)
    {
        await db.BrandAssets.Where(a => a.Slot == slot).ExecuteDeleteAsync(cancellationToken);
        provider.Invalidate();
        return await GetStateAsync(cancellationToken);
    }

    public async Task<BrandAdminState> ResetAsync(CancellationToken cancellationToken)
    {
        await db.BrandAssets.ExecuteDeleteAsync(cancellationToken);
        await db.BrandSettings.ExecuteDeleteAsync(cancellationToken);
        provider.Invalidate();
        return await GetStateAsync(cancellationToken);
    }
}

using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Tenants;

/// <summary>
/// One of the few places where tenant filters are bypassed (S19). It exposes tenant ids and a flag, never an entity,
/// and every caller then works inside a tenant scope with the filters on.
/// </summary>
internal sealed class PlatformUserDirectory(BackupHubDbContext db, ILookupNormalizer normalizer) : IPlatformUserDirectory
{
    public async Task<Guid?> ResolveTenantByUserNameAsync(string userName, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userName);
        var normalized = normalizer.NormalizeName(userName);
        return await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.NormalizedUserName == normalized)
            .Select(u => (Guid?)u.TenantId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<Guid?> ResolveTenantByUserIdAsync(Guid userId, CancellationToken cancellationToken) =>
        await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (Guid?)u.TenantId)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<Guid?> ResolveTenantByActivationTokenHashAsync(string tokenHash, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokenHash);
        return await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.ActivationTokenHash == tokenHash)
            .Select(u => (Guid?)u.TenantId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public Task<bool> AnyUserAsync(CancellationToken cancellationToken) =>
        db.Users.IgnoreQueryFilters().AsNoTracking().AnyAsync(cancellationToken);
}

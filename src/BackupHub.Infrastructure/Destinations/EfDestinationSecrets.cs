using BackupHub.Application.Destinations;
using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Destinations;

/// <summary>Decrypts the configuration of a destination of the tenant in scope (S5, S19: global query filter, tenant key).</summary>
internal sealed class EfDestinationSecrets(BackupHubDbContext db, ITenantDataProtector protector) : IDestinationSecrets
{
    public async Task<DestinationSecrets?> GetAsync(Guid destinationId, CancellationToken cancellationToken)
    {
        var destination = await db.Destinations.AsNoTracking().SingleOrDefaultAsync(d => d.Id == destinationId, cancellationToken);
        return destination is null
            ? null
            : new DestinationSecrets(
                destination.Id,
                destination.Type,
                destination.RootFolder,
                destination.Status,
                DestinationConfigCodec.Unprotect(protector, destination.EncryptedRcloneConfig));
    }
}

using BackupHub.Application.Tenants;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BackupHub.Infrastructure.Tenants;

/// <summary>
/// Last line of the tenant isolation (S19): fills <c>TenantId</c> of new entities, and refuses an entity of another
/// tenant or a change of <c>TenantId</c>. A nullable <c>TenantId</c> left null is a platform entry (audit only).
/// </summary>
internal sealed class TenantSaveChangesInterceptor : SaveChangesInterceptor
{
    private const string TenantIdProperty = "TenantId";

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        Apply(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        Apply(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private static void Apply(DbContext? context)
    {
        if (context is not BackupHubDbContext db)
        {
            return;
        }

        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Detached or EntityState.Unchanged || entry.Metadata.FindProperty(TenantIdProperty) is not { } metadata)
            {
                continue;
            }

            var property = entry.Property(TenantIdProperty);
            var stored = property.CurrentValue as Guid?;
            if (entry.State == EntityState.Added)
            {
                if (stored is null && metadata.IsNullable)
                {
                    continue;
                }

                if (stored is null || stored == Guid.Empty)
                {
                    property.CurrentValue = db.CurrentTenantId;
                }
                else if (stored != db.CurrentTenantId)
                {
                    throw new TenantViolationException("An entity of another tenant cannot be saved.");
                }

                continue;
            }

            if (stored != db.CurrentTenantId || (entry.State == EntityState.Modified && property.OriginalValue as Guid? != stored))
            {
                throw new TenantViolationException("An entity of another tenant cannot be changed, and TenantId cannot change.");
            }
        }
    }
}

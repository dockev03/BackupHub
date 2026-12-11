using System.Globalization;
using BackupHub.Application.Alerts;
using BackupHub.Application.Audit;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Audit;
using BackupHub.Infrastructure.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>The tenant's alert thresholds, or the server's defaults (<c>BackupHub:Storage:QuotaWarningPercent</c>, two periods).</summary>
internal sealed class EfAlertThresholds(
    BackupHubDbContext db,
    ITenantContext tenant,
    IOptions<StorageOptions> storage,
    IAuditLog audit,
    TimeProvider timeProvider) : IAlertThresholds
{
    public async Task<AlertThresholdsDto> GetAsync(CancellationToken cancellationToken) =>
        ToDto(await db.AlertThresholds.AsNoTracking().SingleOrDefaultAsync(cancellationToken));

    public async Task<AlertThresholdsResult> SaveAsync(AlertThresholdsInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!AlertThresholds.TryValidate(input.QuotaWarningPercent, input.LateFactor, out var errors))
        {
            return new AlertThresholdsResult(null, errors);
        }

        var thresholds = await db.AlertThresholds.SingleOrDefaultAsync(cancellationToken);
        if (thresholds is null)
        {
            thresholds = AlertThresholds.Create(tenant.TenantId);
            db.AlertThresholds.Add(thresholds);
        }

        thresholds.Apply(input.QuotaWarningPercent, input.LateFactor, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        var effective = ToDto(thresholds);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.AlertThresholdsUpdated, true)
            {
                UserId = userId,
                Details = new Dictionary<string, string>
                {
                    ["quotaWarningPercent"] = effective.QuotaWarningPercent.ToString(CultureInfo.InvariantCulture),
                    ["lateFactor"] = effective.LateFactor.ToString(CultureInfo.InvariantCulture),
                },
            },
            CancellationToken.None);
        return new AlertThresholdsResult(effective);
    }

    private AlertThresholdsDto ToDto(AlertThresholds? thresholds) => new(
        thresholds?.QuotaWarningPercent ?? storage.Value.QuotaWarningPercent,
        thresholds?.LateFactor ?? JobAlerts.DefaultLateFactor,
        storage.Value.QuotaWarningPercent,
        JobAlerts.DefaultLateFactor);
}

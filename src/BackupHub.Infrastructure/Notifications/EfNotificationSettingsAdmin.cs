using System.Globalization;
using BackupHub.Application.Audit;
using BackupHub.Application.Notifications;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>The weekly report's settings, its sending on demand, and the anomalies of the tenant in scope (F33, F35).</summary>
internal sealed class EfNotificationSettingsAdmin(
    BackupHubDbContext db,
    WeeklyReports reports,
    ITenantContext tenant,
    IAuditLog audit,
    TimeProvider timeProvider) : INotificationSettingsAdmin
{
    public const int MaxAnomalies = 200;

    public async Task<NotificationSettingsDto> GetAsync(CancellationToken cancellationToken) =>
        ToDto(await db.NotificationSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken) ?? NotificationSettings.Defaults(tenant.TenantId));

    public async Task<NotificationResult<NotificationSettingsDto>> SaveAsync(NotificationSettingsInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!NotificationSettings.TryValidate(input, out var valid, out var errors))
        {
            return new NotificationResult<NotificationSettingsDto>(NotificationOutcome.Invalid, Errors: errors);
        }

        var settings = await db.NotificationSettings.SingleOrDefaultAsync(cancellationToken);
        if (settings is null)
        {
            settings = NotificationSettings.Defaults(tenant.TenantId);
            db.NotificationSettings.Add(settings);
        }

        var now = timeProvider.GetUtcNow();
        var before = settings.LatestSlot(now);
        settings.Apply(valid!, now);
        if (settings.LatestSlot(now) != before)
        {
            // A new time already past this week is not a report due now: the next one is.
            settings.MarkReported(settings.LatestSlot(now));
        }

        await db.SaveChangesAsync(cancellationToken);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.NotificationSettingsUpdated, true)
            {
                UserId = userId,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["reportDay"] = NotificationSettings.DayName(settings.ReportDay),
                    ["reportHour"] = settings.ReportHour.ToString(CultureInfo.InvariantCulture),
                    ["reportTimeZone"] = settings.ReportTimeZone,
                    ["anomalyFactor"] = settings.AnomalyFactor.ToString(CultureInfo.InvariantCulture),
                },
            },
            CancellationToken.None);
        return new NotificationResult<NotificationSettingsDto>(NotificationOutcome.Done, ToDto(settings));
    }

    public async Task<NotificationResult<int>> SendReportNowAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (!await db.NotificationRules.AsNoTracking().AnyAsync(r => r.Enabled && r.Event == NotificationEvent.WeeklyReport, cancellationToken))
        {
            return new NotificationResult<int>(NotificationOutcome.Conflict, Code: "no_report_rule");
        }

        var count = await reports.SendNowAsync(timeProvider.GetUtcNow(), cancellationToken);
        await audit.WriteAsync(
            new AuditEvent(AuditAction.WeeklyReportRequested, true)
            {
                UserId = userId,
                Details = new Dictionary<string, string>(StringComparer.Ordinal) { ["queued"] = count.ToString(CultureInfo.InvariantCulture) },
            },
            CancellationToken.None);
        return new NotificationResult<int>(NotificationOutcome.Done, count);
    }

    public async Task<IReadOnlyList<JobAnomalyDto>> ListAnomaliesAsync(Guid? jobId, int limit, CancellationToken cancellationToken)
    {
        var take = Math.Clamp(limit, 1, MaxAnomalies);
        var query = db.JobAnomalies.AsNoTracking();
        if (jobId is { } job)
        {
            query = query.Where(a => a.JobId == job);
        }

        var anomalies = await query.OrderByDescending(a => a.DetectedAt).ThenByDescending(a => a.Id).Take(take).ToListAsync(cancellationToken);
        var ids = anomalies.Select(a => a.JobId).Distinct().ToList();
        var names = await db.BackupJobs.AsNoTracking().Where(j => ids.Contains(j.Id)).ToDictionaryAsync(j => j.Id, j => j.Name, cancellationToken);
        return [.. anomalies.Select(a => new JobAnomalyDto(
            a.Id,
            a.JobId,
            names.GetValueOrDefault(a.JobId, string.Empty),
            a.RunId,
            a.AgentId,
            a.Metric == AnomalyMetric.DataAdded ? "dataAdded" : "duration",
            a.Value,
            a.Usual,
            a.Ratio,
            a.DetectedAt))];
    }

    private NotificationSettingsDto ToDto(NotificationSettings settings)
    {
        var now = timeProvider.GetUtcNow();
        var next = settings.LatestSlot(now.Add(WeeklyReports.Period));
        return new NotificationSettingsDto(
            NotificationSettings.DayName(settings.ReportDay),
            settings.ReportHour,
            settings.ReportTimeZone,
            settings.AnomalyFactor,
            settings.LastReportAt,
            next > now ? next : next.Add(WeeklyReports.Period));
    }
}

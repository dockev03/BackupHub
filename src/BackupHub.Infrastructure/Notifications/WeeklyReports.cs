using BackupHub.Application.Alerts;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// The weekly report of the tenant in scope (F33): built from the server's records over the seven days before its time,
/// and published as a notification, so that the rules of <see cref="NotificationEvent.WeeklyReport"/> send it. A report
/// time gives one report, whatever the number of passes; one missed by more than a day is skipped.
/// </summary>
internal sealed class WeeklyReports(
    BackupHubDbContext db,
    NotificationEngine engine,
    IAlertThresholds thresholds,
    ITenantContext tenant)
{
    public static readonly TimeSpan Period = TimeSpan.FromDays(7);

    /// <summary>An agent not seen for this long is offline in the report (the default of the rules).</summary>
    public static readonly TimeSpan OfflineAfter = TimeSpan.FromMinutes(NotificationRule.DefaultOfflineMinutes);

    private const string Subject = "report";

    /// <returns>The number of notifications queued.</returns>
    public async Task<int> SendDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = await db.NotificationSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken) ?? NotificationSettings.Defaults(tenant.TenantId);
        if (settings.DueReport(now) is not { } slot)
        {
            return 0;
        }

        var count = await PublishAsync(slot - Period, slot, $"report:{slot.UtcTicks}", cancellationToken);
        await MarkReportedAsync(slot, cancellationToken);
        return count;
    }

    /// <summary>Publishes the report of the last seven days now (« Send the report now »).</summary>
    /// <returns>The number of notifications queued; 0 when no rule takes the report.</returns>
    public Task<int> SendNowAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        PublishAsync(now - Period, now, $"report:now:{now.UtcTicks}", cancellationToken);

    public async Task<WeeklyReport> BuildAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        var agents = await db.Agents.AsNoTracking().Select(a => new { a.Id, a.Name, a.Status, a.LastSeenAt }).ToListAsync(cancellationToken);
        var jobs = await db.BackupJobs.AsNoTracking().Select(j => new { j.Id, j.Name, j.AgentId, j.Enabled, j.LateNotifiedAt }).ToListAsync(cancellationToken);
        var runs = await db.JobRuns.AsNoTracking()
            .Where(r => r.FinishedAt >= start && r.FinishedAt < end && (r.Status == RunStatus.Succeeded || r.Status == RunStatus.Failed))
            .GroupBy(r => r.JobId)
            .Select(g => new
            {
                JobId = g.Key,
                Succeeded = g.Count(r => r.Status == RunStatus.Succeeded),
                Failed = g.Count(r => r.Status == RunStatus.Failed),
                Added = g.Sum(r => r.Status == RunStatus.Succeeded ? r.DataAddedBytes ?? 0 : 0),
            })
            .ToDictionaryAsync(r => r.JobId, cancellationToken);
        var lastSuccess = await db.JobRuns.AsNoTracking()
            .Where(r => r.Status == RunStatus.Succeeded && r.FinishedAt < end)
            .GroupBy(r => r.JobId)
            .Select(g => new { JobId = g.Key, At = g.Max(r => r.FinishedAt) })
            .ToDictionaryAsync(r => r.JobId, r => r.At, cancellationToken);
        var anomalies = await db.JobAnomalies.AsNoTracking()
            .Where(a => a.DetectedAt >= start && a.DetectedAt < end)
            .OrderBy(a => a.DetectedAt)
            .ToListAsync(cancellationToken);
        var agentNames = agents.ToDictionary(a => a.Id, a => a.Name);
        var jobNames = jobs.ToDictionary(j => j.Id, j => j.Name);

        var reportJobs = jobs
            .Select(j =>
            {
                var counts = runs.GetValueOrDefault(j.Id);
                return new ReportJob(
                    j.Id,
                    j.Name,
                    agentNames.GetValueOrDefault(j.AgentId, string.Empty),
                    j.Enabled,
                    counts?.Succeeded ?? 0,
                    counts?.Failed ?? 0,
                    counts?.Added ?? 0,
                    lastSuccess.GetValueOrDefault(j.Id),
                    j.LateNotifiedAt is not null);
            })
            .OrderBy(j => j.AgentName, StringComparer.Ordinal)
            .ThenBy(j => j.Name, StringComparer.Ordinal)
            .ToList();
        var reportAgents = agents
            .Where(a => a.Status == AgentStatus.Active)
            .Select(a =>
            {
                var own = jobs.Where(j => j.AgentId == a.Id).Select(j => j.Id).ToHashSet();
                return new ReportAgent(
                    a.Id,
                    a.Name,
                    a.LastSeenAt is { } seen && end - seen <= OfflineAfter,
                    a.LastSeenAt,
                    own.Count,
                    own.Sum(id => runs.GetValueOrDefault(id)?.Succeeded ?? 0),
                    own.Sum(id => runs.GetValueOrDefault(id)?.Failed ?? 0));
            })
            .OrderBy(a => a.Name, StringComparer.Ordinal)
            .ToList();
        var destinations = await DestinationsAsync(end, cancellationToken);
        var reportAnomalies = anomalies
            .Select(a => new ReportAnomaly(a.JobId, jobNames.GetValueOrDefault(a.JobId, string.Empty), a.Metric, a.Value, a.Usual, a.Ratio, a.DetectedAt))
            .ToList();

        var quotaPercent = (await thresholds.GetAsync(cancellationToken)).QuotaWarningPercent;
        var actions = new List<ReportAction>();
        actions.AddRange(reportAgents.Where(a => !a.Online).Select(a => new ReportAction(ReportActionKind.AgentOffline, a.Name)));
        actions.AddRange(reportJobs.Where(j => j.Enabled && j.RunsFailed > 0 && j.RunsSucceeded == 0).Select(j => new ReportAction(ReportActionKind.JobFailing, j.Name)));
        actions.AddRange(reportJobs.Where(j => j.Enabled && j.Late).Select(j => new ReportAction(ReportActionKind.JobLate, j.Name)));
        actions.AddRange(destinations.Where(d => d.UsedPercent >= quotaPercent).Select(d => new ReportAction(ReportActionKind.QuotaNearlyFull, d.Name)));
        actions.AddRange(reportAnomalies.Select(a => a.JobName).Distinct(StringComparer.Ordinal).Select(name => new ReportAction(ReportActionKind.CheckAnomaly, name)));

        return new WeeklyReport(
            start,
            end,
            new ReportTotals(
                reportAgents.Count,
                reportJobs.Count,
                runs.Values.Sum(r => r.Succeeded),
                runs.Values.Sum(r => r.Failed),
                runs.Values.Sum(r => r.Added),
                reportAnomalies.Count),
            [.. reportAgents.Take(WeeklyReport.MaxItems)],
            [.. reportJobs.Take(WeeklyReport.MaxItems)],
            [.. destinations.Take(WeeklyReport.MaxItems)],
            [.. reportAnomalies.Take(WeeklyReport.MaxItems)],
            [.. actions.Take(WeeklyReport.MaxItems)]);
    }

    private async Task<int> PublishAsync(DateTimeOffset start, DateTimeOffset end, string eventKey, CancellationToken cancellationToken)
    {
        if (!await db.NotificationRules.AsNoTracking().AnyAsync(r => r.Enabled && r.Event == NotificationEvent.WeeklyReport, cancellationToken))
        {
            return 0;
        }

        var report = await BuildAsync(start, end, cancellationToken);
        return await engine.PublishAsync(new NotificationOccurrence(NotificationEvent.WeeklyReport, Subject, eventKey, null, null, new NotificationModel { Report = report }), cancellationToken);
    }

    private async Task MarkReportedAsync(DateTimeOffset slot, CancellationToken cancellationToken)
    {
        try
        {
            var settings = await db.NotificationSettings.SingleOrDefaultAsync(cancellationToken);
            if (settings is null)
            {
                settings = NotificationSettings.Defaults(tenant.TenantId);
                db.NotificationSettings.Add(settings);
            }

            settings.MarkReported(slot);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>Each destination by the last measure of its repositories before <paramref name="end"/>.</summary>
    private async Task<List<ReportDestination>> DestinationsAsync(DateTimeOffset end, CancellationToken cancellationToken)
    {
        var destinations = await db.Destinations.AsNoTracking().Select(d => new { d.Id, d.Name }).ToListAsync(cancellationToken);
        var repositories = await db.Repositories.AsNoTracking().Select(r => new { r.Id, r.DestinationId }).ToListAsync(cancellationToken);
        var repositoryIds = repositories.Select(r => r.Id).ToList();
        var measures = (await db.RepositoryStats.AsNoTracking()
                .Where(s => s.CollectedAt < end && repositoryIds.Contains(s.RepositoryId))
                .ToListAsync(cancellationToken))
            .GroupBy(s => s.RepositoryId)
            .Select(g => g.MaxBy(s => s.CollectedAt)!)
            .ToList();
        var list = new List<ReportDestination>();
        foreach (var destination in destinations.OrderBy(d => d.Name, StringComparer.Ordinal))
        {
            var own = repositories.Where(r => r.DestinationId == destination.Id).Select(r => r.Id).ToHashSet();
            var last = measures.Where(m => own.Contains(m.RepositoryId)).ToList();
            var quota = last.Where(m => m.QuotaTotalBytes is not null).MaxBy(m => m.CollectedAt);
            var used = RepositoryStats.UsedPercent(quota?.QuotaUsedBytes, quota?.QuotaTotalBytes);
            list.Add(new ReportDestination(destination.Id, destination.Name, last.Sum(m => m.StoredBytes), used is { } percent ? (int)Math.Floor(percent) : null));
        }

        return list;
    }
}

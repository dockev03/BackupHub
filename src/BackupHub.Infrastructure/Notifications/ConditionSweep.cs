using BackupHub.Application.Alerts;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// The conditions of the tenant in scope that no event announces, read from the server's own records: the active
/// agents not seen for a while, their current certificates close to the end, the accounts of the destinations nearly
/// full (last measure, F13). The engine reports what starts and closes what ends.
/// </summary>
internal sealed class ConditionSweep(BackupHubDbContext db, NotificationEngine engine, IAlertThresholds thresholds)
{
    public async Task<int> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var watched = await db.NotificationRules.AsNoTracking()
            .Where(r => r.Event == NotificationEvent.AgentOffline || r.Event == NotificationEvent.CertificateExpiring || r.Event == NotificationEvent.QuotaNearlyFull)
            .Select(r => r.Event)
            .Distinct()
            .ToListAsync(cancellationToken);
        if (watched.Count == 0 && !await db.NotificationConditions.AnyAsync(cancellationToken))
        {
            return 0;
        }

        var current = new Dictionary<NotificationEvent, IReadOnlyList<SweptSubject>>();
        var agents = await db.Agents.AsNoTracking().Where(a => a.Status == AgentStatus.Active)
            .Select(a => new { a.Id, a.Name, a.LastSeenAt, a.EnrolledAt })
            .ToListAsync(cancellationToken);

        var offline = new List<SweptSubject>();
        var online = new List<SweptSubject>();
        foreach (var agent in agents)
        {
            var seen = agent.LastSeenAt ?? agent.EnrolledAt;
            var model = new NotificationModel { AgentId = agent.Id, AgentName = agent.Name, LastSeenAt = agent.LastSeenAt };
            var subject = SubjectKeys.Agent(agent.Id);
            offline.Add(new SweptSubject(
                subject,
                agent.Id,
                model,
                rule => now - seen >= TimeSpan.FromMinutes(rule.OfflineMinutes),
                rule => model with { LateAfterMinutes = rule.OfflineMinutes }));
            online.Add(new SweptSubject(subject, agent.Id, model, _ => true, _ => model));
        }

        current[NotificationEvent.AgentOffline] = offline;
        current[NotificationEvent.AgentOnline] = online;

        var agentIds = agents.Select(a => a.Id).ToList();
        var certificates = (await db.AgentCertificates.AsNoTracking()
                .Where(c => c.RevokedAt == null && agentIds.Contains(c.AgentId))
                .ToListAsync(cancellationToken))
            .GroupBy(c => c.AgentId)
            .Select(g => g.MaxBy(c => c.NotAfter)!)
            .ToList();
        current[NotificationEvent.CertificateExpiring] =
        [
            .. certificates.Select(certificate =>
            {
                var model = new NotificationModel
                {
                    AgentId = certificate.AgentId,
                    AgentName = agents.First(a => a.Id == certificate.AgentId).Name,
                    ExpiresAt = certificate.NotAfter,
                };
                return new SweptSubject(
                    SubjectKeys.Certificate(certificate.Id),
                    certificate.AgentId,
                    model,
                    rule => certificate.NotAfter - now <= TimeSpan.FromDays(rule.CertificateDays),
                    _ => model);
            }),
        ];

        current[NotificationEvent.QuotaNearlyFull] = await QuotasAsync(cancellationToken);
        return await engine.SweepAsync(current, cancellationToken);
    }

    /// <summary>The account of each destination as its last measure tells it (any repository of the destination).</summary>
    private async Task<IReadOnlyList<SweptSubject>> QuotasAsync(CancellationToken cancellationToken)
    {
        var tenantPercent = (await thresholds.GetAsync(cancellationToken)).QuotaWarningPercent;
        var destinations = await db.Destinations.AsNoTracking().Select(d => new { d.Id, d.Name }).ToListAsync(cancellationToken);
        var repositories = await db.Repositories.AsNoTracking().Select(r => new { r.Id, r.DestinationId }).ToListAsync(cancellationToken);
        var repositoryIds = repositories.Select(r => r.Id).ToList();
        var measures = (await db.RepositoryStats.AsNoTracking()
                .Where(s => s.QuotaTotalBytes != null && repositoryIds.Contains(s.RepositoryId))
                .ToListAsync(cancellationToken))
            .GroupBy(s => s.RepositoryId)
            .Select(g => g.MaxBy(s => s.CollectedAt)!)
            .ToList();
        var subjects = new List<SweptSubject>();
        foreach (var destination in destinations)
        {
            var own = repositories.Where(r => r.DestinationId == destination.Id).Select(r => r.Id).ToHashSet();
            var last = measures.Where(m => own.Contains(m.RepositoryId)).MaxBy(m => m.CollectedAt);
            if (RepositoryStats.UsedPercent(last?.QuotaUsedBytes, last?.QuotaTotalBytes) is not { } used)
            {
                continue;
            }

            var percent = (int)Math.Floor(used);
            var model = new NotificationModel { DestinationId = destination.Id, DestinationName = destination.Name, UsedPercent = percent };
            subjects.Add(new SweptSubject(
                SubjectKeys.Destination(destination.Id),
                null,
                model,
                rule => used >= (rule.Threshold ?? tenantPercent),
                rule => model with { ThresholdPercent = rule.Threshold ?? tenantPercent }));
        }

        return subjects;
    }
}

/// <summary>
/// Runs <see cref="ConditionSweep"/>, then sends the weekly report when due (<see cref="WeeklyReports"/>), for every
/// tenant at the interval of <see cref="NotificationsOptions.SweepInterval"/>.
/// </summary>
internal sealed partial class NotificationSweeper(
    IServiceScopeFactory scopeFactory,
    IOptions<NotificationsOptions> options,
    TimeProvider timeProvider,
    ILogger<NotificationSweeper> logger) : BackgroundService
{
    /// <summary>One pass over every tenant; returns the number of notifications queued.</summary>
    internal Task<int> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        TenantRounds.RunAsync(
            scopeFactory,
            async services => await services.GetRequiredService<ConditionSweep>().SweepAsync(now, cancellationToken)
                + await services.GetRequiredService<WeeklyReports>().SendDueAsync(now, cancellationToken),
            cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.SweepInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(timeProvider.GetUtcNow(), stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogFailed(logger, exception.GetType().Name);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The notification conditions could not be checked ({ExceptionType}); trying again at the next pass")]
    private static partial void LogFailed(ILogger logger, string exceptionType);
}

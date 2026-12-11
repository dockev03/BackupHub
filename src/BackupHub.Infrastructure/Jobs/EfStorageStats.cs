using BackupHub.Application.Agents;
using BackupHub.Application.Alerts;
using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>What a measure asked to an agent ended with.</summary>
internal enum MeasureOutcome
{
    Stored,

    /// <summary>The job or its repository is gone, or the agent cannot measure now (offline, busy, not created yet).</summary>
    Skipped,

    /// <summary>The agent answered with an error or figures out of range.</summary>
    Failed,
}

/// <summary>
/// The measures of the repositories of the tenant in scope (F13, S19: global query filter and save interceptor). A
/// measure is asked to the repository's agent through one of its jobs (the agent needs the job's secrets) and stored
/// as one row; the rows older than <see cref="HistoryDays"/> are removed.
/// </summary>
internal sealed class EfStorageStats(
    BackupHubDbContext db,
    IAgentCommands commands,
    IConnectedAgents connected,
    IRepositoryStatsRequests requests,
    IAuditLog audit,
    IOptions<StorageOptions> options,
    IAlertThresholds thresholds,
    TimeProvider timeProvider) : IStorageStats
{
    /// <summary>Days of measures kept.</summary>
    public const int HistoryDays = 90;

    /// <summary>Days the trend covers, today included.</summary>
    public const int TrendDays = 30;

    public async Task<StorageOverviewDto> GetOverviewAsync(CancellationToken cancellationToken)
    {
        var destinations = await db.Destinations.AsNoTracking().OrderBy(d => d.Name).ThenBy(d => d.Id)
            .Select(d => new { d.Id, d.Name }).ToListAsync(cancellationToken);
        var repositories = await db.Repositories.AsNoTracking().OrderBy(r => r.CreatedAt)
            .Select(r => new { r.Id, r.AgentId, r.DestinationId, r.Path }).ToListAsync(cancellationToken);
        var measures = await db.RepositoryStats.AsNoTracking().OrderBy(s => s.CollectedAt).ToListAsync(cancellationToken);
        var byRepository = measures.GroupBy(m => m.RepositoryId).ToDictionary(g => g.Key, g => g.ToList());
        var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        var threshold = (await thresholds.GetAsync(cancellationToken)).QuotaWarningPercent;

        var result = new List<DestinationStorageDto>(destinations.Count);
        foreach (var destination in destinations)
        {
            var own = repositories.Where(r => r.DestinationId == destination.Id).ToList();
            var ownMeasures = own.SelectMany(r => byRepository.GetValueOrDefault(r.Id) ?? []).ToList();
            var rows = own.Select(r =>
            {
                var last = byRepository.GetValueOrDefault(r.Id)?.LastOrDefault();
                return new RepositoryStorageDto(r.Id, r.AgentId, r.Path, last?.CollectedAt, last?.StoredBytes, last?.UncompressedBytes, last?.SnapshotCount);
            }).ToList();
            var quota = ownMeasures.LastOrDefault(m => m.QuotaTotalBytes is not null);
            var percent = RepositoryStats.UsedPercent(quota?.QuotaUsedBytes, quota?.QuotaTotalBytes);
            result.Add(new DestinationStorageDto(
                destination.Id,
                destination.Name,
                rows.Sum(r => r.StoredBytes ?? 0),
                quota?.QuotaTotalBytes,
                quota?.QuotaUsedBytes,
                quota?.QuotaFreeBytes,
                quota?.QuotaTrashedBytes,
                percent,
                percent >= threshold,
                ownMeasures.Count == 0 ? null : ownMeasures.Max(m => m.CollectedAt),
                rows,
                Trend(ownMeasures, today)));
        }

        return new StorageOverviewDto(threshold, TrendDays, result);
    }

    /// <summary>
    /// One point per day from the first measure on, at most <see cref="TrendDays"/>: each repository counts with its
    /// last measure of that day or before, the account's use is the last reported by then.
    /// </summary>
    internal static List<StoragePointDto> Trend(IReadOnlyList<RepositoryStats> measures, DateOnly today)
    {
        var points = new List<StoragePointDto>();
        for (var day = today.AddDays(-(TrendDays - 1)); day <= today; day = day.AddDays(1))
        {
            var end = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            var known = measures.Where(m => m.CollectedAt < end).ToList();
            if (known.Count == 0)
            {
                continue;
            }

            var stored = known.GroupBy(m => m.RepositoryId).Sum(g => g.MaxBy(m => m.CollectedAt)!.StoredBytes);
            var quota = known.Where(m => m.QuotaUsedBytes is not null).MaxBy(m => m.CollectedAt)?.QuotaUsedBytes;
            points.Add(new StoragePointDto(day, stored, quota));
        }

        return points;
    }

    public async Task<StatsRefreshOutcome> RefreshAsync(Guid repositoryId, Guid userId, CancellationToken cancellationToken)
    {
        var repository = await db.Repositories.AsNoTracking().SingleOrDefaultAsync(r => r.Id == repositoryId, cancellationToken);
        if (repository is null)
        {
            return StatsRefreshOutcome.NotFound;
        }

        var outcome = repository.InitializedAt is null ? StatsRefreshOutcome.NotInitialized
            : !connected.IsConnected(repository.AgentId) ? StatsRefreshOutcome.AgentOffline
            : await JobOfAsync(repository.AgentId, repository.DestinationId, cancellationToken) is { } jobId ? Request(repository.TenantId, jobId)
            : StatsRefreshOutcome.NoJob;
        await audit.WriteAsync(
            new AuditEvent(AuditAction.RepositoryStatsRequested, outcome == StatsRefreshOutcome.Requested)
            {
                UserId = userId,
                AgentId = repository.AgentId,
                Target = repository.Path,
                Details = new Dictionary<string, string>
                {
                    ["repositoryId"] = repository.Id.ToString(),
                    ["result"] = outcome.ToString(),
                },
            },
            CancellationToken.None);
        return outcome;
    }

    /// <summary>The jobs to measure through: one per initialized repository of a connected agent whose last measure is old.</summary>
    internal async Task<List<Guid>> DueAsync(CancellationToken cancellationToken)
    {
        var before = timeProvider.GetUtcNow() - options.Value.StatsInterval;
        var candidates = await db.Repositories.AsNoTracking()
            .Where(r => r.InitializedAt != null)
            .Where(r => !db.RepositoryStats.Any(s => s.RepositoryId == r.Id && s.CollectedAt > before))
            .Select(r => new { r.AgentId, r.DestinationId })
            .ToListAsync(cancellationToken);
        var jobs = new List<Guid>();
        foreach (var candidate in candidates.Where(c => connected.IsConnected(c.AgentId)))
        {
            if (await JobOfAsync(candidate.AgentId, candidate.DestinationId, cancellationToken) is { } jobId)
            {
                jobs.Add(jobId);
            }
        }

        return jobs;
    }

    /// <summary>Asks the job's agent for the figures of the job's repository and stores them.</summary>
    internal async Task<MeasureOutcome> MeasureAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var target = await (
            from job in db.BackupJobs.AsNoTracking()
            where job.Id == jobId
            join repository in db.Repositories.AsNoTracking() on new { job.AgentId, job.DestinationId } equals new { repository.AgentId, repository.DestinationId }
            select new { repository.Id, repository.TenantId, repository.AgentId, repository.InitializedAt }).SingleOrDefaultAsync(cancellationToken);
        if (target is null || target.InitializedAt is null)
        {
            return MeasureOutcome.Skipped;
        }

        var result = await commands.GetRepositoryStatsAsync(target.TenantId, target.AgentId, new GetRepositoryStatsRequest(jobId), cancellationToken);
        if (result.Failure != AgentCommandFailure.None || result.Reply is not { } reply)
        {
            return result.Failure == AgentCommandFailure.InvalidResponse ? MeasureOutcome.Failed : MeasureOutcome.Skipped;
        }

        if (reply.Status is AgentReplyStatus.Busy or AgentReplyStatus.NotFound)
        {
            return MeasureOutcome.Skipped;
        }

        var now = timeProvider.GetUtcNow();
        if (reply.Status != AgentReplyStatus.Ok || reply.Stats is not { } stats
            || RepositoryStats.TryCreate(
                Guid.CreateVersion7(now), target.Id, now, stats.StoredBytes, stats.UncompressedBytes, stats.SnapshotCount,
                stats.QuotaTotalBytes, stats.QuotaUsedBytes, stats.QuotaFreeBytes, stats.QuotaTrashedBytes) is not { } measure)
        {
            return MeasureOutcome.Failed;
        }

        db.RepositoryStats.Add(measure);
        await db.SaveChangesAsync(cancellationToken);
        return MeasureOutcome.Stored;
    }

    /// <summary>Removes the measures older than <see cref="HistoryDays"/>.</summary>
    internal Task<int> PurgeAsync(CancellationToken cancellationToken)
    {
        var before = timeProvider.GetUtcNow().AddDays(-HistoryDays);
        return db.RepositoryStats.Where(s => s.CollectedAt < before).ExecuteDeleteAsync(cancellationToken);
    }

    private StatsRefreshOutcome Request(Guid tenantId, Guid jobId)
    {
        requests.Request(tenantId, jobId);
        return StatsRefreshOutcome.Requested;
    }

    /// <summary>A job of the agent on the destination, enabled ones first: the agent gets the repository's secrets through it.</summary>
    private Task<Guid?> JobOfAsync(Guid agentId, Guid destinationId, CancellationToken cancellationToken) =>
        db.BackupJobs.AsNoTracking()
            .Where(j => j.AgentId == agentId && j.DestinationId == destinationId)
            .OrderByDescending(j => j.Enabled).ThenBy(j => j.Id)
            .Select(j => (Guid?)j.Id)
            .FirstOrDefaultAsync(cancellationToken);
}

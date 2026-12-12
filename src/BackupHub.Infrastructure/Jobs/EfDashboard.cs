using BackupHub.Application.Agents;
using BackupHub.Application.Alerts;
using BackupHub.Application.Dashboard;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Maintenance;
using BackupHub.Infrastructure.Alerts;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// The dashboard of the tenant in scope (S19: global query filters). Every figure is worked out from the stored runs,
/// agents and measures as of the moment asked, so a test fixes the moment and checks exact values.
/// </summary>
internal sealed class EfDashboard(
    BackupHubDbContext db,
    IConnectedAgents connected,
    IStorageStats storage,
    IAlertThresholds thresholds,
    ICronSchedule cron) : IDashboard
{
    /// <summary>Days of the volume histogram, today included.</summary>
    public const int VolumeDays = 14;

    /// <summary>Days ahead of the planned runs.</summary>
    public const int UpcomingDays = 7;

    private const int NextRuns = 8;
    private const int MaxOccurrencesPerJob = 2200;
    private const int CertificateWarningDays = 30;
    private const int CertificateDangerDays = 7;
    private const int RecentSuccessesForExpectedVolume = 5;

    public async Task<DashboardDto> GetAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        now = now.ToUniversalTime();
        var agents = await db.Agents.AsNoTracking().Where(a => a.Status == AgentStatus.Active).ToListAsync(cancellationToken);
        var jobs = await db.BackupJobs.AsNoTracking().OrderBy(j => j.Name).ThenBy(j => j.Id).ToListAsync(cancellationToken);
        var agentNames = agents.ToDictionary(a => a.Id, a => a.Name);
        var overview = await storage.GetOverviewAsync(cancellationToken);
        var lateFactor = (await thresholds.GetAsync(cancellationToken)).LateFactor;

        var since48h = now.AddHours(-48);
        var since7d = now.AddDays(-7);
        var volumeStart = DateOnly.FromDateTime(now.UtcDateTime).AddDays(1 - VolumeDays);
        var runsFrom = new[] { since48h, since7d, new DateTimeOffset(volumeStart.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) }.Min();
        var recent = await db.JobRuns.AsNoTracking().Where(r => r.StartedAt >= runsFrom || r.Status == RunStatus.Running).ToListAsync(cancellationToken);

        var kpis = await KpisAsync(agents, recent, overview, now, cancellationToken);
        var databaseAgents = await db.DatabaseInstances.AsNoTracking().Select(i => i.AgentId).ToListAsync(cancellationToken);
        var integrity = await IntegrityAsync(cancellationToken);
        var health = Health(agents, recent, jobs, agentNames, databaseAgents, now) with { Integrity = integrity.Counts };
        var attention = await AttentionAsync(agents, jobs, overview, lateFactor, now, cancellationToken);
        attention = [.. attention, .. await MaintenanceAttentionAsync(jobs, integrity.Damaged, agentNames, cancellationToken)];
        attention = [.. attention.OrderBy(i => i.Severity == "danger" ? 0 : 1).ThenBy(i => i.Kind, StringComparer.Ordinal).ThenBy(i => i.Name, StringComparer.Ordinal)];
        return new DashboardDto(
            now,
            kpis,
            health,
            recent.Count(r => r.Status == RunStatus.Running),
            attention,
            overview,
            StorageByAgent(overview, agentNames),
            Volume(recent, volumeStart),
            await UpcomingAsync(jobs, agentNames, now, cancellationToken));
    }

    private async Task<DashboardKpisDto> KpisAsync(List<Agent> agents, List<JobRun> runs, StorageOverviewDto overview, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since24h = now.AddHours(-24);
        var since48h = now.AddHours(-48);
        int Count(Func<JobRun, bool> predicate, DateTimeOffset from, DateTimeOffset to) =>
            runs.Count(r => r.StartedAt >= from && r.StartedAt < to && predicate(r));
        static bool Failed(JobRun r) => r.Status is RunStatus.Failed or RunStatus.Lost;
        static bool Succeeded(JobRun r) => r.Status == RunStatus.Succeeded;

        var measured = overview.Destinations.SelectMany(d => d.Repositories).Where(r => r.StoredBytes is not null).ToList();
        long? protectedNow = measured.Count == 0 ? null : measured.Sum(r => r.StoredBytes!.Value);

        // The same sum seven days ago: the last measure of each repository at that time.
        var weekAgo = now.AddDays(-7);
        var old = await db.RepositoryStats.AsNoTracking().Where(s => s.CollectedAt <= weekAgo)
            .Select(s => new { s.RepositoryId, s.CollectedAt, s.StoredBytes }).ToListAsync(cancellationToken);
        long? protectedBefore = old.Count == 0
            ? null
            : old.GroupBy(s => s.RepositoryId).Sum(g => g.OrderByDescending(s => s.CollectedAt).First().StoredBytes);

        return new DashboardKpisDto(
            agents.Count(a => connected.IsConnected(a.Id)),
            agents.Count,
            Count(Succeeded, since24h, now.AddTicks(1)),
            Count(Succeeded, since48h, since24h),
            Count(Failed, since24h, now.AddTicks(1)),
            Count(Failed, since48h, since24h),
            protectedNow,
            protectedBefore);
    }

    private DashboardHealthDto Health(List<Agent> agents, List<JobRun> runs, List<BackupJob> jobs, Dictionary<Guid, string> agentNames, List<Guid> databaseAgents, DateTimeOffset now)
    {
        var since7d = now.AddDays(-7);
        var week = runs.Where(r => r.StartedAt >= since7d && r.StartedAt <= now).ToList();
        var succeeded = week.Count(r => r.Status == RunStatus.Succeeded);
        var failed = week.Count(r => r.Status is RunStatus.Failed or RunStatus.Lost);
        double? rate = succeeded + failed == 0 ? null : Math.Round(100.0 * succeeded / (succeeded + failed), 1);

        var platforms = agents.GroupBy(a => a.Os).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new PlatformCountDto(g.Key, g.Count(), g.Count(a => connected.IsConnected(a.Id)))).ToList();

        var databases = new DatabaseCountDto(
            databaseAgents.Count(agentNames.ContainsKey),
            databaseAgents.Count(id => agentNames.ContainsKey(id) && connected.IsConnected(id)));
        var jobNames = jobs.ToDictionary(j => j.Id, j => j.Name);
        var last = runs.Where(r => r.Status == RunStatus.Failed && r.FinishedAt is not null).MaxBy(r => r.FinishedAt);
        var lastFailure = last is null
            ? null
            : new LastFailureDto(
                last.Id,
                last.JobId,
                jobNames.GetValueOrDefault(last.JobId, string.Empty),
                agentNames.GetValueOrDefault(last.AgentId, string.Empty),
                last.FinishedAt!.Value,
                last.ErrorMessage);
        return new DashboardHealthDto(succeeded, failed, rate, platforms, databases, lastFailure);
    }

    /// <summary>What the last finished check of each repository says (07b, F20); the damaged ones for the attention list.</summary>
    private async Task<(IntegrityHealthDto Counts, List<(Guid RepositoryId, Guid AgentId, Guid DestinationId, DateTimeOffset? At)> Damaged)> IntegrityAsync(
        CancellationToken cancellationToken)
    {
        var repositories = await db.Repositories.AsNoTracking().Select(r => new { r.Id, r.AgentId, r.DestinationId }).ToListAsync(cancellationToken);
        var last = await db.IntegrityChecks.AsNoTracking()
            .Where(c => c.Status == OperationStatus.Succeeded || c.Status == OperationStatus.Failed || c.Status == OperationStatus.Lost)
            .GroupBy(c => c.RepositoryId)
            .Select(g => g.OrderByDescending(c => c.RequestedAt).Select(c => new { c.RepositoryId, c.Status, c.Damaged, c.FinishedAt }).First())
            .ToListAsync(cancellationToken);
        var byRepository = last.ToDictionary(c => c.RepositoryId);
        int healthy = 0, damagedCount = 0, failed = 0, unknown = 0;
        var damaged = new List<(Guid, Guid, Guid, DateTimeOffset?)>();
        foreach (var repository in repositories)
        {
            if (!byRepository.TryGetValue(repository.Id, out var check))
            {
                unknown++;
            }
            else if (check.Status != OperationStatus.Succeeded)
            {
                failed++;
            }
            else if (check.Damaged == true)
            {
                damagedCount++;
                damaged.Add((repository.Id, repository.AgentId, repository.DestinationId, check.FinishedAt));
            }
            else
            {
                healthy++;
            }
        }

        return (new IntegrityHealthDto(healthy, damagedCount, failed, unknown), damaged);
    }

    /// <summary>A damaged repository (danger) and a job whose last finished restore test did not pass (warning), 07b.</summary>
    private async Task<List<AttentionDto>> MaintenanceAttentionAsync(
        List<BackupJob> jobs,
        List<(Guid RepositoryId, Guid AgentId, Guid DestinationId, DateTimeOffset? At)> damaged,
        Dictionary<Guid, string> agentNames,
        CancellationToken cancellationToken)
    {
        var items = damaged
            .Select(d => new AttentionDto("repositoryDamaged", "danger", agentNames.GetValueOrDefault(d.AgentId, string.Empty), null, d.AgentId, d.DestinationId, d.At, null, null))
            .ToList();
        var lastTests = await db.RestoreTests.AsNoTracking()
            .Where(t => t.Status == OperationStatus.Succeeded || t.Status == OperationStatus.Failed || t.Status == OperationStatus.Lost)
            .GroupBy(t => t.JobId)
            .Select(g => g.OrderByDescending(t => t.RequestedAt).Select(t => new { t.JobId, t.Status, t.Passed, t.FinishedAt }).First())
            .ToListAsync(cancellationToken);
        var testByJob = lastTests.ToDictionary(t => t.JobId);
        foreach (var job in jobs.Where(j => j.Enabled && j.RestoreTestEnabled))
        {
            // A test that could not run (agent busy, offline) is not a failed restore: only a test that ran and did not pass.
            if (testByJob.TryGetValue(job.Id, out var test) && test.Status == OperationStatus.Succeeded && test.Passed == false)
            {
                items.Add(new AttentionDto("restoreTestFailed", "warning", job.Name, job.Id, job.AgentId, null, test.FinishedAt, null, null));
            }
        }

        return items;
    }

    private async Task<IReadOnlyList<AttentionDto>> AttentionAsync(
        List<Agent> agents,
        List<BackupJob> jobs,
        StorageOverviewDto overview,
        int lateFactor,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var items = new List<AttentionDto>();

        // The last ended run of each job, and its last success.
        var ended = await db.JobRuns.AsNoTracking()
            .Where(r => r.Status == RunStatus.Succeeded || r.Status == RunStatus.Failed || r.Status == RunStatus.Lost)
            .GroupBy(r => r.JobId)
            .Select(g => new
            {
                JobId = g.Key,
                LastEnd = g.Max(r => r.FinishedAt),
                LastSuccess = g.Where(r => r.Status == RunStatus.Succeeded).Max(r => r.FinishedAt),
            })
            .ToListAsync(cancellationToken);
        var lastEnds = ended.ToDictionary(e => e.JobId);
        var lastStatus = await db.JobRuns.AsNoTracking()
            .Where(r => r.Status == RunStatus.Succeeded || r.Status == RunStatus.Failed || r.Status == RunStatus.Lost)
            .GroupBy(r => r.JobId)
            .Select(g => g.OrderByDescending(r => r.FinishedAt).Select(r => new { r.JobId, r.Status }).First())
            .ToListAsync(cancellationToken);
        var latestStatus = lastStatus.ToDictionary(s => s.JobId, s => s.Status);

        foreach (var job in jobs.Where(j => j.Enabled))
        {
            lastEnds.TryGetValue(job.Id, out var end);
            var late = JobLateness.LateSince(job, end?.LastSuccess, now, lateFactor, cron, out _);
            if (late is { } lateSince)
            {
                items.Add(new AttentionDto("jobLate", "warning", job.Name, job.Id, job.AgentId, null, lateSince, null, null));
            }
            else if (latestStatus.TryGetValue(job.Id, out var status) && status is RunStatus.Failed or RunStatus.Lost)
            {
                items.Add(new AttentionDto("jobFailed", "danger", job.Name, job.Id, job.AgentId, null, end?.LastEnd, null, null));
            }
        }

        foreach (var agent in agents.Where(a => !connected.IsConnected(a.Id)))
        {
            items.Add(new AttentionDto("agentOffline", "warning", agent.Name, null, agent.Id, null, agent.LastSeenAt, null, null));
        }

        var certificates = await db.AgentCertificates.AsNoTracking()
            .Where(c => c.RevokedAt == null && c.NotAfter > now)
            .GroupBy(c => c.AgentId)
            .Select(g => new { AgentId = g.Key, NotAfter = g.Max(c => c.NotAfter) })
            .ToListAsync(cancellationToken);
        var certificateByAgent = certificates.ToDictionary(c => c.AgentId, c => c.NotAfter);
        foreach (var agent in agents)
        {
            if (certificateByAgent.TryGetValue(agent.Id, out var notAfter) && notAfter - now < TimeSpan.FromDays(CertificateWarningDays))
            {
                var danger = notAfter - now < TimeSpan.FromDays(CertificateDangerDays);
                items.Add(new AttentionDto("certificateExpiring", danger ? "danger" : "warning", agent.Name, null, agent.Id, null, null, notAfter, null));
            }
        }

        items.AddRange(overview.Destinations.Where(d => d.Warning)
            .Select(d => new AttentionDto("quotaWarning", "warning", d.Name, null, null, d.DestinationId, d.CollectedAt, null, d.UsedPercent)));

        return
        [
            .. items
                .OrderBy(i => i.Severity == "danger" ? 0 : 1)
                .ThenBy(i => i.Kind, StringComparer.Ordinal)
                .ThenBy(i => i.Name, StringComparer.Ordinal),
        ];
    }

    private static List<AgentStorageDto> StorageByAgent(StorageOverviewDto overview, Dictionary<Guid, string> agentNames) =>
    [
        .. overview.Destinations
            .SelectMany(d => d.Repositories)
            .Where(r => r.StoredBytes is not null)
            .GroupBy(r => r.AgentId)
            .Select(g => new AgentStorageDto(g.Key, agentNames.GetValueOrDefault(g.Key, string.Empty), g.Sum(r => r.StoredBytes!.Value)))
            .OrderByDescending(a => a.StoredBytes)
            .ThenBy(a => a.AgentName, StringComparer.Ordinal),
    ];

    private static List<VolumeDayDto> Volume(List<JobRun> runs, DateOnly first)
    {
        var byDay = runs
            .Where(r => r.Status == RunStatus.Succeeded && r.FinishedAt is not null && r.DataAddedBytes is not null)
            .GroupBy(r => DateOnly.FromDateTime(r.FinishedAt!.Value.UtcDateTime))
            .ToDictionary(g => g.Key, g => (Bytes: g.Sum(r => r.DataAddedBytes!.Value), Runs: g.Count()));
        return
        [
            .. Enumerable.Range(0, VolumeDays).Select(offset =>
            {
                var day = first.AddDays(offset);
                var (bytes, count) = byDay.GetValueOrDefault(day);
                return new VolumeDayDto(day, bytes, count);
            }),
        ];
    }

    private async Task<UpcomingDto> UpcomingAsync(List<BackupJob> jobs, Dictionary<Guid, string> agentNames, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var scheduled = jobs.Where(j => j.Enabled && j.Schedule is not null && agentNames.ContainsKey(j.AgentId)).ToList();
        var ids = scheduled.Select(j => j.Id).ToList();
        var expected = (await db.JobRuns.AsNoTracking()
                .Where(r => r.Status == RunStatus.Succeeded && r.DataAddedBytes != null && ids.Contains(r.JobId))
                .OrderByDescending(r => r.FinishedAt)
                .Select(r => new { r.JobId, Bytes = r.DataAddedBytes!.Value })
                .Take(Math.Max(ids.Count, 1) * RecentSuccessesForExpectedVolume * 4)
                .ToListAsync(cancellationToken))
            .GroupBy(r => r.JobId)
            .ToDictionary(g => g.Key, g => (long)g.Take(RecentSuccessesForExpectedVolume).Average(r => (double)r.Bytes));

        var until = now.AddDays(UpcomingDays);
        var slots = new Dictionary<DateTimeOffset, (int Runs, long Bytes)>();
        var next = new List<UpcomingRunDto>();
        foreach (var job in scheduled)
        {
            var bytes = expected.GetValueOrDefault(job.Id);
            var zone = TimeZoneInfo.FindSystemTimeZoneById(job.Schedule!.TimeZone);
            var cursor = now;
            for (var i = 0; i < MaxOccurrencesPerJob && cron.NextAfter(job.Schedule.Cron, cursor, zone) is { } at && at <= until; i++)
            {
                cursor = at;
                var hour = new DateTimeOffset(at.UtcDateTime.Year, at.UtcDateTime.Month, at.UtcDateTime.Day, at.UtcDateTime.Hour, 0, 0, TimeSpan.Zero);
                var (runs, total) = slots.GetValueOrDefault(hour);
                slots[hour] = (runs + 1, total + bytes);
                next.Add(new UpcomingRunDto(job.Id, job.Name, agentNames[job.AgentId], at.ToUniversalTime(), bytes));
            }
        }

        return new UpcomingDto(
            UpcomingDays,
            [.. slots.OrderBy(s => s.Key).Select(s => new UpcomingSlotDto(s.Key, s.Value.Runs, s.Value.Bytes))],
            [.. next.OrderBy(n => n.At).ThenBy(n => n.JobName, StringComparer.Ordinal).Take(NextRuns)]);
    }
}

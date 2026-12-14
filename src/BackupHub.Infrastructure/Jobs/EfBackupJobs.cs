using BackupHub.Application.Alerts;
using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Databases;
using BackupHub.Domain.Destinations;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// Backup jobs of the tenant in scope (S19: global query filter and save interceptor). A job references only the
/// tenant's agent and destination (another tenant's are not found), and its sources are checked against the roots the
/// agent declared (S4; the agent checks them again before running). Each change asks for a <c>SyncSchedule</c> to the
/// job's agent.
/// </summary>
internal sealed class EfBackupJobs(
    BackupHubDbContext db,
    ITenantDataProtector protector,
    TimeProvider timeProvider,
    IAuditLog audit,
    ICronSchedule cron,
    IScheduleSync scheduleSync) : IBackupJobs
{
    public async Task<IReadOnlyList<BackupJobDto>> ListAsync(Guid? agentId, CancellationToken cancellationToken)
    {
        var query = db.BackupJobs.AsNoTracking();
        if (agentId is { } agent)
        {
            query = query.Where(j => j.AgentId == agent);
        }

        var jobs = await query.OrderBy(j => j.Name).ThenBy(j => j.Id).ToListAsync(cancellationToken);
        var alerts = await JobAlertRules.LoadAsync(db, [.. jobs.Select(j => j.Id)], cancellationToken);
        return [.. jobs.Select(j => ToDto(j, JobAlertRules.Dto(alerts.TryGetValue(j.Id, out var a) ? a : null, j.AlertLateAfterHours)))];
    }

    public async Task<BackupJobDto?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var job = await db.BackupJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, cancellationToken);
        if (job is null)
        {
            return null;
        }

        var alerts = await JobAlertRules.LoadAsync(db, [id], cancellationToken);
        return ToDto(job, JobAlertRules.Dto(alerts.TryGetValue(id, out var a) ? a : null, job.AlertLateAfterHours));
    }

    public async Task<JobResult> CreateAsync(Guid agentId, Guid destinationId, JobInput input, Guid userId, CancellationToken cancellationToken, bool validateOnly = false)
    {
        ArgumentNullException.ThrowIfNull(input);
        var agent = await db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId, cancellationToken);
        if (agent is null)
        {
            return JobResult.Of(JobOutcome.AgentNotFound);
        }

        if (agent.Status != AgentStatus.Active)
        {
            return JobResult.Of(JobOutcome.AgentRevoked);
        }

        var destination = await db.Destinations.AsNoTracking().SingleOrDefaultAsync(d => d.Id == destinationId, cancellationToken);
        if (destination is null)
        {
            return JobResult.Of(JobOutcome.DestinationNotFound);
        }

        if (destination.Status != DestinationStatus.Connected)
        {
            return JobResult.Of(JobOutcome.DestinationNotConnected);
        }

        var validation = Validate(agent, input, cron);
        if (validation.Refusal is { } refusal)
        {
            return refusal;
        }

        var settings = validation.Settings!;
        if (await UnknownInstancesAsync(db, agentId, settings, cancellationToken) is { } unknown)
        {
            return unknown;
        }

        if (await UnknownProjectsAsync(db, agent, settings, cancellationToken) is { } unknownProjects)
        {
            return unknownProjects;
        }

        if (await NameTakenAsync(agentId, settings.Name, null, cancellationToken))
        {
            return JobResult.Of(JobOutcome.DuplicateName);
        }

        if (validateOnly)
        {
            return JobResult.Of(JobOutcome.Done);
        }

        var now = timeProvider.GetUtcNow();
        var job = BackupJob.Create(Guid.CreateVersion7(now), agentId, destinationId, settings, now);

        // The repository is created with the first job of the pair. Two concurrent creations: the unique index of
        // (agent, destination) refuses the second repository, which retries and finds the first one.
        for (var attempt = 0; ; attempt++)
        {
            NewRepository? created = null;
            Repository? repository = null;
            if (!await db.Repositories.AnyAsync(r => r.AgentId == agentId && r.DestinationId == destinationId, cancellationToken))
            {
                var password = RepositoryPasswords.Generate();
                repository = Repository.Create(
                    Guid.CreateVersion7(now),
                    agentId,
                    destinationId,
                    destination.RootFolder,
                    protector.Protect(RepositoryPasswords.Purpose, password),
                    now);
                db.Repositories.Add(repository);
                created = new NewRepository(repository.Id, repository.Path, password);
            }

            db.BackupJobs.Add(job);
            await JobAlertRules.StageAsync(db, job.Id, settings.Alerts, now, cancellationToken);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                db.ChangeTracker.Clear();
                if (await NameTakenAsync(agentId, settings.Name, null, cancellationToken))
                {
                    return JobResult.Of(JobOutcome.DuplicateName);
                }

                continue;
            }

            if (repository is not null)
            {
                await audit.WriteAsync(
                    new AuditEvent(AuditAction.RepositoryCreated, true)
                    {
                        UserId = userId,
                        AgentId = agentId,
                        Target = repository.Path,
                        Details = new Dictionary<string, string>
                        {
                            ["repositoryId"] = repository.Id.ToString(),
                            ["destinationId"] = destinationId.ToString(),
                        },
                    },
                    CancellationToken.None);
            }

            await WriteAuditAsync(AuditAction.JobCreated, userId, job);
            scheduleSync.Request(job.TenantId, job.AgentId);
            return new JobResult(JobOutcome.Done, ToDto(job, Alerts(settings)), created);
        }
    }

    public async Task<JobResult> UpdateAsync(Guid id, JobInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var job = await db.BackupJobs.SingleOrDefaultAsync(j => j.Id == id, cancellationToken);
        if (job is null)
        {
            return JobResult.Of(JobOutcome.NotFound);
        }

        var agent = await db.Agents.AsNoTracking().SingleAsync(a => a.Id == job.AgentId, cancellationToken);
        var validation = Validate(agent, input, cron);
        if (validation.Refusal is { } refusal)
        {
            return refusal;
        }

        var settings = validation.Settings!;
        if (await UnknownInstancesAsync(db, job.AgentId, settings, cancellationToken) is { } unknown)
        {
            return unknown;
        }

        if (await UnknownProjectsAsync(db, agent, settings, cancellationToken) is { } unknownProjects)
        {
            return unknownProjects;
        }

        if (await NameTakenAsync(job.AgentId, settings.Name, job.Id, cancellationToken))
        {
            return JobResult.Of(JobOutcome.DuplicateName);
        }

        var updatedAt = timeProvider.GetUtcNow();
        job.Update(settings, updatedAt);
        await JobAlertRules.StageAsync(db, job.Id, settings.Alerts, updatedAt, cancellationToken);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return JobResult.Of(JobOutcome.DuplicateName);
        }

        await WriteAuditAsync(AuditAction.JobUpdated, userId, job);
        scheduleSync.Request(job.TenantId, job.AgentId);
        return new JobResult(JobOutcome.Done, ToDto(job, Alerts(settings)));
    }

    public async Task<JobOutcome> DeleteAsync(Guid id, Guid userId, CancellationToken cancellationToken)
    {
        var job = await db.BackupJobs.SingleOrDefaultAsync(j => j.Id == id, cancellationToken);
        if (job is null)
        {
            return JobOutcome.NotFound;
        }

        db.BackupJobs.Remove(job);
        await db.SaveChangesAsync(cancellationToken);
        await WriteAuditAsync(AuditAction.JobDeleted, userId, job);
        scheduleSync.Request(job.TenantId, job.AgentId);
        return JobOutcome.Done;
    }

    /// <summary>The settings when the input is valid for this agent; otherwise the refusal to return.</summary>
    internal static Validation Validate(Agent agent, JobInput input, ICronSchedule cron)
    {
        var windows = string.Equals(agent.Os, "windows", StringComparison.Ordinal);
        var bandwidthValid = BandwidthLimit.TryCreate(input.Bandwidth, out var bandwidth, out var bandwidthErrors);
        var scheduleValid = JobSchedule.TryCreate(input.Schedule, cron, out var schedule, out var scheduleErrors);
        var retentionValid = RetentionPolicy.TryCreate(input.Retention, out var retention, out var retentionErrors);
        var hooksValid = JobHooks.TryCreate(input.Hooks, out var hooks, out var hooksErrors);
        var alertsValid = JobAlerts.TryCreate(input.Alerts, out var alerts, out var alertsErrors);
        var consistencyValid = DockerConsistency.TryCreate(input.DockerConsistency, out var consistency, out var consistencyErrors);
        if (!JobSettings.TryCreate(input.Name, input.Enabled, input.Sources, input.Excludes, windows, out var created, out var errors)
            || !bandwidthValid || !scheduleValid || !retentionValid || !hooksValid || !alertsValid || !consistencyValid)
        {
            foreach (var (field, messages) in bandwidthErrors.Concat(scheduleErrors).Concat(retentionErrors).Concat(hooksErrors).Concat(alertsErrors).Concat(consistencyErrors))
            {
                errors[field] = messages;
            }

            return new Validation(new JobResult(JobOutcome.Invalid, Errors: errors), null);
        }

        var settings = created! with { Bandwidth = bandwidth, Schedule = schedule, Retention = retention, Hooks = hooks, Alerts = alerts, DockerConsistency = consistency };
        var outside = settings.Paths.Where(s => !JobSourceRules.IsWithinRoots(s, agent.AllowedRoots, windows)).ToArray();
        if (outside.Length > 0)
        {
            return new Validation(new JobResult(JobOutcome.SourceOutsideRoots, Errors: new Dictionary<string, string[]> { ["sources"] = outside }), null);
        }

        // Only names the agent declared in its agent.json (its last Hello): the server never sends a command (S4).
        var undeclared = hooks.Undeclared(agent.AvailableHooks.ToArray());
        return undeclared.Count > 0
            ? new Validation(new JobResult(JobOutcome.HookUnknown, Errors: new Dictionary<string, string[]> { ["hooks"] = [.. undeclared] }), null)
            : new Validation(null, settings);
    }

    /// <summary>Every database source names an instance of this agent in the tenant (S19); otherwise the refusal to return.</summary>
    internal static async Task<JobResult?> UnknownInstancesAsync(BackupHubDbContext db, Guid agentId, JobSettings settings, CancellationToken cancellationToken)
    {
        var wanted = settings.DatabaseInstanceIds.ToArray();
        if (wanted.Length == 0)
        {
            return null;
        }

        var known = await db.DatabaseInstances.AsNoTracking()
            .Where(i => i.AgentId == agentId && wanted.Contains(i.Id))
            .Select(i => new { i.Id, i.Engine })
            .ToListAsync(cancellationToken);
        var unknown = wanted.Except(known.Select(i => i.Id)).Select(id => id.ToString()).ToArray();
        if (unknown.Length > 0)
        {
            return new JobResult(JobOutcome.DatabaseInstanceUnknown, Errors: new Dictionary<string, string[]> { ["sources"] = unknown });
        }

        // Redis and SQLite are saved whole (06d): a source naming databases of them would mean nothing.
        var whole = known.Where(i => DatabaseNames.IsSavedWhole(i.Engine)).Select(i => i.Id).ToHashSet();
        var listing = settings.Sources.OfType<DatabaseSource>().Where(s => whole.Contains(s.InstanceId) && s.Databases.Count > 0).ToArray();
        return listing.Length == 0
            ? null
            : new JobResult(JobOutcome.Invalid, Errors: new Dictionary<string, string[]>
            {
                ["sources"] = [.. listing.Select(s => $"Instance {s.InstanceId} (Redis or SQLite) is saved whole: list no database.")],
            });
    }

    /// <summary>
    /// Every Compose project of the job (sources and consistency mode) is in the agent's last Docker discovery; a source
    /// project also has a folder within the agent's roots (S4). The agent checks again against its own registry.
    /// </summary>
    internal static async Task<JobResult?> UnknownProjectsAsync(BackupHubDbContext db, Agent agent, JobSettings settings, CancellationToken cancellationToken)
    {
        var sourceProjects = settings.ComposeProjects.ToArray();
        var stopped = settings.DockerConsistency?.Project;
        if (sourceProjects.Length == 0 && stopped is null)
        {
            return null;
        }

        var discovery = await db.DockerDiscoveries.AsNoTracking().SingleOrDefaultAsync(d => d.AgentId == agent.Id, cancellationToken);
        var known = (discovery?.Projects ?? []).ToDictionary(p => p.Name, StringComparer.Ordinal);
        var windows = string.Equals(agent.Os, "windows", StringComparison.Ordinal);
        var refused = sourceProjects
            .Where(p => !known.TryGetValue(p, out var project)
                || project.WorkingDir is not { } folder
                || !JobSourceRules.TryValidateSource(folder, windows, out _)
                || !JobSourceRules.IsWithinRoots(folder, agent.AllowedRoots, windows))
            .ToList();
        if (stopped is not null && !known.ContainsKey(stopped))
        {
            refused.Add(stopped);
        }

        return refused.Count == 0
            ? null
            : new JobResult(JobOutcome.ComposeProjectUnknown, Errors: new Dictionary<string, string[]> { ["projects"] = [.. refused.Distinct(StringComparer.Ordinal)] });
    }

    private Task<bool> NameTakenAsync(Guid agentId, string name, Guid? exceptId, CancellationToken cancellationToken)
    {
        var lowered = name.ToLowerInvariant();
#pragma warning disable CA1862 // Translated to lower(...) in SQL: StringComparison cannot be translated.
        return db.BackupJobs.AnyAsync(j => j.AgentId == agentId && j.Id != exceptId && j.Name.ToLower() == lowered, cancellationToken);
#pragma warning restore CA1862
    }

    private Task WriteAuditAsync(AuditAction action, Guid userId, BackupJob job) =>
        audit.WriteAsync(
            new AuditEvent(action, true)
            {
                UserId = userId,
                AgentId = job.AgentId,
                Target = job.Name,
                Details = new Dictionary<string, string>
                {
                    ["jobId"] = job.Id.ToString(),
                    ["destinationId"] = job.DestinationId.ToString(),
                    ["revision"] = job.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            },
            CancellationToken.None);

    private BackupJobDto ToDto(BackupJob job, JobAlertsDto alerts) => JobMapping.ToDto(job, alerts, cron, timeProvider.GetUtcNow());

    private static JobAlertsDto Alerts(JobSettings settings) =>
        new(settings.Alerts.OnFailure, settings.Alerts.OnSuccess, settings.Alerts.OnLate, settings.Alerts.Recipients, settings.Alerts.LateAfterHours);

    internal sealed record Validation(JobResult? Refusal, JobSettings? Settings);
}

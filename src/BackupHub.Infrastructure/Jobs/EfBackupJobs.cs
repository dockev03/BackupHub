using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Destinations;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// Backup jobs of the tenant in scope (S19: global query filter and save interceptor). A job references only the
/// tenant's agent and destination (another tenant's are not found), and its sources are checked against the roots the
/// agent declared (S4; the agent checks them again before running).
/// </summary>
internal sealed class EfBackupJobs(
    BackupHubDbContext db,
    ITenantDataProtector protector,
    TimeProvider timeProvider,
    IAuditLog audit) : IBackupJobs
{
    public async Task<IReadOnlyList<BackupJobDto>> ListAsync(Guid? agentId, CancellationToken cancellationToken)
    {
        var query = db.BackupJobs.AsNoTracking();
        if (agentId is { } agent)
        {
            query = query.Where(j => j.AgentId == agent);
        }

        var jobs = await query.OrderBy(j => j.Name).ThenBy(j => j.Id).ToListAsync(cancellationToken);
        return [.. jobs.Select(ToDto)];
    }

    public async Task<BackupJobDto?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await db.BackupJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, cancellationToken) is { } job ? ToDto(job) : null;

    public async Task<JobResult> CreateAsync(Guid agentId, Guid destinationId, JobInput input, Guid userId, CancellationToken cancellationToken)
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

        var validation = Validate(agent, input);
        if (validation.Refusal is { } refusal)
        {
            return refusal;
        }

        var settings = validation.Settings!;
        if (await NameTakenAsync(agentId, settings.Name, null, cancellationToken))
        {
            return JobResult.Of(JobOutcome.DuplicateName);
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
            return new JobResult(JobOutcome.Done, ToDto(job), created);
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
        var validation = Validate(agent, input);
        if (validation.Refusal is { } refusal)
        {
            return refusal;
        }

        var settings = validation.Settings!;
        if (await NameTakenAsync(job.AgentId, settings.Name, job.Id, cancellationToken))
        {
            return JobResult.Of(JobOutcome.DuplicateName);
        }

        job.Update(settings, timeProvider.GetUtcNow());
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
        return new JobResult(JobOutcome.Done, ToDto(job));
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
        return JobOutcome.Done;
    }

    /// <summary>The settings when the input is valid for this agent; otherwise the refusal to return.</summary>
    private static Validation Validate(Agent agent, JobInput input)
    {
        var windows = string.Equals(agent.Os, "windows", StringComparison.Ordinal);
        var bandwidthValid = BandwidthLimit.TryCreate(input.Bandwidth, out var bandwidth, out var bandwidthErrors);
        if (!JobSettings.TryCreate(input.Name, input.Enabled, input.Sources, input.Excludes, windows, out var created, out var errors) || !bandwidthValid)
        {
            foreach (var (field, messages) in bandwidthErrors)
            {
                errors[field] = messages;
            }

            return new Validation(new JobResult(JobOutcome.Invalid, Errors: errors), null);
        }

        var settings = created! with { Bandwidth = bandwidth };
        var outside = settings.Sources.Where(s => !JobSourceRules.IsWithinRoots(s, agent.AllowedRoots, windows)).ToArray();
        return outside.Length > 0
            ? new Validation(new JobResult(JobOutcome.SourceOutsideRoots, Errors: new Dictionary<string, string[]> { ["sources"] = outside }), null)
            : new Validation(null, settings);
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

    private static BackupJobDto ToDto(BackupJob job) => new(
        job.Id,
        job.AgentId,
        job.DestinationId,
        job.Name,
        job.Enabled,
        job.Sources,
        job.Excludes,
        ToDto(job.Bandwidth),
        job.Revision,
        job.CreatedAt,
        job.UpdatedAt);

    private static BandwidthLimitDto? ToDto(BandwidthLimit? limit) => limit is null
        ? null
        : new BandwidthLimitDto(
            limit.DefaultKiBPerSecond,
            limit.TimeZone,
            [.. limit.Windows.Select(w => new BandwidthWindowDto(
                w.Start.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                w.End.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                BandwidthLimit.DayNames(w.Days),
                w.KiBPerSecond))]);

    private sealed record Validation(JobResult? Refusal, JobSettings? Settings);
}

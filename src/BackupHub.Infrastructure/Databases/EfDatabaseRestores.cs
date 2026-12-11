using System.Security.Cryptography;
using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Databases;
using BackupHub.Application.Jobs;
using BackupHub.Application.Tenants;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Databases;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using DatabaseSource = BackupHub.Domain.Jobs.DatabaseSource;

namespace BackupHub.Infrastructure.Databases;

/// <summary>
/// Database restores of the tenant in scope (06b, F22, S19: global query filter and save interceptor). A restore reads
/// a snapshot from the repository of a job that backs up the source database, into an instance of the same agent and
/// engine. Its secrets go to its agent only while it is pending or running; the end is audited. The context may live as
/// long as an agent stream: the tracker is cleared after each call that tracks.
/// </summary>
internal sealed class EfDatabaseRestores(
    BackupHubDbContext db,
    IJobSecrets jobSecrets,
    ITenantDataProtector protector,
    IAuditLog audit,
    TimeProvider timeProvider) : IDatabaseRestores
{
    public const int MaxListed = 200;

    public async Task<DatabaseRestoreDto?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await db.DatabaseRestores.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken) is { } restore
            ? DatabaseRestoreDto.From(restore)
            : null;

    public async Task<IReadOnlyList<DatabaseRestoreDto>> ListAsync(Guid? instanceId, int limit, CancellationToken cancellationToken)
    {
        var query = db.DatabaseRestores.AsNoTracking();
        if (instanceId is { } instance)
        {
            query = query.Where(r => r.SourceInstanceId == instance || r.TargetInstanceId == instance);
        }

        var restores = await query.OrderByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id)
            .Take(Math.Clamp(limit, 1, MaxListed)).ToListAsync(cancellationToken);
        return [.. restores.Select(DatabaseRestoreDto.From)];
    }

    public async Task<DatabaseRestorePreparation> PrepareAsync(Guid sourceInstanceId, DatabaseRestoreInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var source = await db.DatabaseInstances.AsNoTracking().SingleOrDefaultAsync(i => i.Id == sourceInstanceId, cancellationToken);
        if (source is null)
        {
            return DatabaseRestorePreparation.Of(DatabaseRestoreOutcome.NotFound);
        }

        // Redis and SQLite are restored by hand (06d): refused whatever the request holds.
        if (!DatabaseNames.SupportedEngines.Contains(source.Engine) || !DatabaseNames.CanRestore(source.Engine))
        {
            return DatabaseRestorePreparation.Of(DatabaseRestoreOutcome.EngineNotSupported);
        }

        var now = timeProvider.GetUtcNow();
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (input.JobId is not { } jobId || jobId == Guid.Empty)
        {
            errors["jobId"] = ["The job whose repository holds the snapshot is required."];
            jobId = Guid.Empty;
        }

        if (!DatabaseNames.IsDatabaseName(input.Database))
        {
            errors["database"] = ["A database name: letters, digits, _, $ and -, 64 characters at most, not starting with - or _."];
        }

        var snapshot = string.IsNullOrEmpty(input.Snapshot) ? DatabaseRestore.Latest : input.Snapshot;
        if (!DatabaseRestore.IsSnapshot(snapshot))
        {
            errors["snapshot"] = ["\"latest\" or a snapshot id (8 to 64 lowercase hexadecimal digits)."];
        }

        var targetDatabase = string.IsNullOrEmpty(input.TargetDatabase) && DatabaseNames.IsDatabaseName(input.Database)
            ? DatabaseRestore.DefaultTargetName(input.Database!, now)
            : input.TargetDatabase;
        if (!DatabaseNames.IsDatabaseName(targetDatabase))
        {
            errors["targetDatabase"] = ["A database name: letters, digits, _, $ and -, 64 characters at most, not starting with - or _."];
        }

        if (errors.Count > 0)
        {
            return new DatabaseRestorePreparation(DatabaseRestoreOutcome.Invalid, Errors: errors);
        }

        var database = input.Database!;

        var agentStatus = await db.Agents.AsNoTracking().Where(a => a.Id == source.AgentId).Select(a => (AgentStatus?)a.Status).SingleOrDefaultAsync(cancellationToken);
        if (agentStatus != AgentStatus.Active)
        {
            return DatabaseRestorePreparation.Of(DatabaseRestoreOutcome.AgentRevoked);
        }

        // The snapshot can only come from a job of the agent that backs up this database of this instance.
        var job = await db.BackupJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId && j.AgentId == source.AgentId, cancellationToken);
        var backedUp = job is not null && job.Sources.OfType<DatabaseSource>().Any(s =>
            s.InstanceId == source.Id && (s.Databases.Count == 0 || s.Databases.Contains(database, StringComparer.Ordinal)));
        if (!backedUp)
        {
            return DatabaseRestorePreparation.Of(DatabaseRestoreOutcome.NotBackedUp);
        }

        var targetId = input.TargetInstanceId ?? source.Id;
        var target = targetId == source.Id
            ? source
            : await db.DatabaseInstances.AsNoTracking().SingleOrDefaultAsync(i => i.Id == targetId && i.AgentId == source.AgentId, cancellationToken);
        if (target is null)
        {
            return DatabaseRestorePreparation.Of(DatabaseRestoreOutcome.TargetNotFound);
        }

        if (target.Engine != source.Engine)
        {
            return DatabaseRestorePreparation.Of(DatabaseRestoreOutcome.EngineMismatch);
        }

        if (target.Id == source.Id && string.Equals(targetDatabase, database, StringComparison.Ordinal) && !input.Overwrite)
        {
            return DatabaseRestorePreparation.Of(DatabaseRestoreOutcome.OverwriteRequired);
        }

        var restore = DatabaseRestore.Request(
            Guid.CreateVersion7(now), source.AgentId, jobId, source.Id, database, snapshot, target.Id, targetDatabase!, input.Overwrite, userId, now);
        db.DatabaseRestores.Add(restore);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var request = new RestoreDatabaseRequest(
            restore.Id, jobId, source.Id, database, snapshot, DatabaseInstanceDto.From(target), restore.TargetDatabase, restore.Overwrite);
        return new DatabaseRestorePreparation(DatabaseRestoreOutcome.Prepared, DatabaseRestoreDto.From(restore), request);
    }

    public async Task MarkNotStartedAsync(Guid restoreId, string reason, CancellationToken cancellationToken)
    {
        try
        {
            var restore = await db.DatabaseRestores.SingleOrDefaultAsync(r => r.Id == restoreId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            if (restore is not null && restore.Status == DatabaseRestoreStatus.Pending
                && restore.Finish(DatabaseRestoreStatus.Failed, now, null, null, reason, now))
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<RunEventOutcome> RecordEventAsync(Guid agentId, DatabaseRestoreEvent restoreEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(restoreEvent);
        DatabaseRestore? ended = null;
        try
        {
            var restore = await db.DatabaseRestores.SingleOrDefaultAsync(r => r.Id == restoreEvent.RestoreId, cancellationToken);
            if (restore is null || !restore.Matches(restoreEvent.JobId, agentId))
            {
                return RunEventOutcome.Refused;
            }

            var now = timeProvider.GetUtcNow();
            var at = Domain.Jobs.JobRun.EventTime(restoreEvent.TimestampUnixMs, now);
            var changed = restoreEvent.Status == DatabaseRestoreStatus.Running
                ? restore.Status != DatabaseRestoreStatus.Running && restore.Seen(at, now)
                : restore.Finish(restoreEvent.Status, at, restoreEvent.Bytes, restoreEvent.DurationMs, restoreEvent.Message, now);
            if (!changed)
            {
                return RunEventOutcome.Unchanged;
            }

            await db.SaveChangesAsync(cancellationToken);
            if (DatabaseRestore.IsFinal(restore.Status))
            {
                ended = restore;
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        if (ended is not null)
        {
            await audit.WriteAsync(
                new AuditEvent(AuditAction.DatabaseRestoreFinished, ended.Status == DatabaseRestoreStatus.Succeeded)
                {
                    AgentId = agentId,
                    Target = ended.TargetDatabase,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["restoreId"] = ended.Id.ToString(),
                        ["targetInstanceId"] = ended.TargetInstanceId.ToString(),
                        ["status"] = ended.Status.ToString(),
                        ["overwrite"] = ended.Overwrite ? "true" : "false",
                    },
                },
                CancellationToken.None);
        }

        return RunEventOutcome.Recorded;
    }

    public async Task<bool> ReportRunningAsync(Guid agentId, Guid restoreId, CancellationToken cancellationToken)
    {
        try
        {
            var restore = await db.DatabaseRestores.SingleOrDefaultAsync(r => r.Id == restoreId && r.AgentId == agentId, cancellationToken);
            if (restore is null)
            {
                return false;
            }

            var now = timeProvider.GetUtcNow();
            if (restore.Seen(now, now))
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            return true;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>One statement with the rule of <see cref="DatabaseRestore.MarkLostIfSilent"/>: an end recorded meanwhile wins.</summary>
    public Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cutoff = silentSince.ToUniversalTime();
        return db.DatabaseRestores
            .Where(r => (r.Status == DatabaseRestoreStatus.Pending || r.Status == DatabaseRestoreStatus.Running) && r.LastSeenAt < cutoff)
            .ExecuteUpdateAsync(
                set => set.SetProperty(r => r.Status, DatabaseRestoreStatus.Lost).SetProperty(r => r.FinishedAt, now),
                cancellationToken);
    }

    public async Task<JobSecretsResult> GetSecretsAsync(Guid agentId, Guid restoreId, CancellationToken cancellationToken)
    {
        var restore = await db.DatabaseRestores.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == restoreId && r.AgentId == agentId, cancellationToken);
        if (restore is null || restore.Status is not (DatabaseRestoreStatus.Pending or DatabaseRestoreStatus.Running))
        {
            return new JobSecretsResult(JobSecretsOutcome.Denied, Reason: "no_pending_restore");
        }

        var job = await jobSecrets.GetAsync(agentId, restore.JobId, cancellationToken);
        if (job.Outcome != JobSecretsOutcome.Granted)
        {
            return job;
        }

        var target = await db.DatabaseInstances.AsNoTracking()
            .Where(i => i.Id == restore.TargetInstanceId && i.AgentId == agentId)
            .Select(i => new { i.EncryptedPassword })
            .SingleOrDefaultAsync(cancellationToken);
        if (target is null)
        {
            return new JobSecretsResult(JobSecretsOutcome.Unusable, Reason: "target_missing");
        }

        // The target's password only: never the passwords of the job's other instances.
        var passwords = new Dictionary<Guid, string>();
        if (target.EncryptedPassword is { } encrypted)
        {
            try
            {
                passwords[restore.TargetInstanceId] = protector.Unprotect(DatabasePasswords.Purpose, encrypted);
            }
            catch (CryptographicException)
            {
                return new JobSecretsResult(JobSecretsOutcome.Unusable, Reason: "keys_unreadable");
            }
        }

        return job with { Secrets = job.Secrets! with { DatabasePasswords = passwords } };
    }
}

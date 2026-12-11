using BackupHub.Application.Agents;
using BackupHub.Application.Audit;
using BackupHub.Application.Jobs;
using BackupHub.Application.Restores;
using BackupHub.Domain.Agents;
using BackupHub.Domain.Audit;
using BackupHub.Domain.Restores;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Restores;

/// <summary>
/// File restores of the tenant in scope (07a-2, F21, F25, S19: global query filter and save interceptor). A restore
/// reads a snapshot from the repository of a job and writes on its target agent, the job's own or another agent of the
/// tenant. The secrets of the source repository go to the target agent only, once, while the restore is pending or
/// running, without any database password; the end is audited. The context may live as long as an agent stream: the
/// tracker is cleared after each call that tracks.
/// </summary>
internal sealed class EfFileRestores(
    BackupHubDbContext db,
    IJobSecrets jobSecrets,
    IAuditLog audit,
    TimeProvider timeProvider) : IFileRestores
{
    public const int MaxListed = 200;

    public async Task<FileRestoreDto?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        await db.FileRestores.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken) is { } restore
            ? FileRestoreDto.From(restore)
            : null;

    public async Task<IReadOnlyList<FileRestoreDto>> ListAsync(Guid? jobId, Guid? agentId, int limit, CancellationToken cancellationToken)
    {
        var query = db.FileRestores.AsNoTracking();
        if (jobId is { } job)
        {
            query = query.Where(r => r.JobId == job);
        }

        if (agentId is { } agent)
        {
            query = query.Where(r => r.SourceAgentId == agent || r.TargetAgentId == agent);
        }

        var restores = await query.OrderByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id)
            .Take(Math.Clamp(limit, 1, MaxListed)).ToListAsync(cancellationToken);
        return [.. restores.Select(FileRestoreDto.From)];
    }

    public async Task<FileRestorePreparation> PrepareAsync(Guid jobId, string? snapshotId, FileRestoreInput input, Guid userId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var job = await db.BackupJobs.AsNoTracking().Where(j => j.Id == jobId).Select(j => new { j.Id, j.AgentId }).SingleOrDefaultAsync(cancellationToken);
        if (job is null)
        {
            return FileRestorePreparation.Of(FileRestoreOutcome.NotFound);
        }

        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!FileRestore.IsSnapshotId(snapshotId))
        {
            errors["snapshotId"] = ["A snapshot id: 8 to 64 lowercase hexadecimal digits."];
        }

        var paths = input.Paths ?? [];
        if (paths.Count > FileRestore.MaxPaths)
        {
            errors["paths"] = [$"At most {FileRestore.MaxPaths} paths."];
        }
        else
        {
            for (var i = 0; i < paths.Count; i++)
            {
                if (!FileRestore.IsRestorablePath(paths[i]))
                {
                    errors[$"paths[{i}]"] = ["An absolute path of the snapshot (/ separators), other than /, without . or .. segments and without * ? [ ] or \\."];
                }
            }
        }

        if (input.TargetAgentId == Guid.Empty)
        {
            errors["targetAgentId"] = ["An agent id, or absent for the job's agent."];
        }

        if (errors.Count > 0)
        {
            return new FileRestorePreparation(FileRestoreOutcome.Invalid, Errors: errors);
        }

        var targetId = input.TargetAgentId ?? job.AgentId;
        var targetStatus = await db.Agents.AsNoTracking().Where(a => a.Id == targetId).Select(a => (AgentStatus?)a.Status).SingleOrDefaultAsync(cancellationToken);
        if (targetStatus is null)
        {
            return FileRestorePreparation.Of(FileRestoreOutcome.TargetNotFound);
        }

        if (targetStatus != AgentStatus.Active)
        {
            return FileRestorePreparation.Of(FileRestoreOutcome.TargetRevoked);
        }

        // The source agent may be revoked (a lost machine restored elsewhere, F25): its repository stays readable.
        var now = timeProvider.GetUtcNow();
        var restore = FileRestore.Request(Guid.CreateVersion7(now), job.Id, job.AgentId, targetId, snapshotId!, paths, userId, now);
        db.FileRestores.Add(restore);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var request = new RestoreFilesRequest(restore.Id, restore.JobId, restore.SnapshotId, [.. restore.Paths]);
        return new FileRestorePreparation(FileRestoreOutcome.Prepared, FileRestoreDto.From(restore), request);
    }

    public async Task MarkNotStartedAsync(Guid restoreId, string reason, CancellationToken cancellationToken)
    {
        try
        {
            var restore = await db.FileRestores.SingleOrDefaultAsync(r => r.Id == restoreId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            if (restore is not null && restore.Status == FileRestoreStatus.Pending
                && restore.Finish(FileRestoreStatus.Failed, now, null, null, null, reason, null, now))
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<RunEventOutcome> RecordEventAsync(Guid agentId, FileRestoreEvent restoreEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(restoreEvent);
        FileRestore? ended = null;
        try
        {
            var restore = await db.FileRestores.SingleOrDefaultAsync(r => r.Id == restoreEvent.RestoreId, cancellationToken);
            if (restore is null || !restore.Matches(restoreEvent.JobId, agentId))
            {
                return RunEventOutcome.Refused;
            }

            var now = timeProvider.GetUtcNow();
            var at = Domain.Jobs.JobRun.EventTime(restoreEvent.TimestampUnixMs, now);
            var changed = restoreEvent.Status == FileRestoreStatus.Running
                ? (restore.Status != FileRestoreStatus.Running || restore.RestoreDirectory is null) && restore.Seen(at, now, restoreEvent.RestoreDirectory)
                : restore.Finish(restoreEvent.Status, at, restoreEvent.Entries, restoreEvent.Bytes, restoreEvent.DurationMs, restoreEvent.Message, restoreEvent.RestoreDirectory, now);
            if (!changed)
            {
                return RunEventOutcome.Unchanged;
            }

            await db.SaveChangesAsync(cancellationToken);
            if (FileRestore.IsFinal(restore.Status))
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
                new AuditEvent(AuditAction.FileRestoreFinished, ended.Status == FileRestoreStatus.Succeeded)
                {
                    AgentId = agentId,
                    Target = ended.RestoreDirectory,
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["restoreId"] = ended.Id.ToString(),
                        ["jobId"] = ended.JobId.ToString(),
                        ["sourceAgentId"] = ended.SourceAgentId.ToString(),
                        ["crossAgent"] = ended.CrossAgent ? "true" : "false",
                        ["status"] = ended.Status.ToString(),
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
            var restore = await db.FileRestores.SingleOrDefaultAsync(r => r.Id == restoreId && r.TargetAgentId == agentId, cancellationToken);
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

    /// <summary>One statement with the rule of <see cref="FileRestore.MarkLostIfSilent"/>: an end recorded meanwhile wins.</summary>
    public Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cutoff = silentSince.ToUniversalTime();
        return db.FileRestores
            .Where(r => (r.Status == FileRestoreStatus.Pending || r.Status == FileRestoreStatus.Running) && r.LastSeenAt < cutoff)
            .ExecuteUpdateAsync(
                set => set.SetProperty(r => r.Status, FileRestoreStatus.Lost).SetProperty(r => r.FinishedAt, now),
                cancellationToken);
    }

    public async Task<JobSecretsResult?> GetSecretsAsync(Guid agentId, Guid restoreId, CancellationToken cancellationToken)
    {
        var restore = await db.FileRestores.AsNoTracking().SingleOrDefaultAsync(r => r.Id == restoreId, cancellationToken);
        if (restore is null)
        {
            return null;
        }

        if (restore.TargetAgentId != agentId || restore.Status is not (FileRestoreStatus.Pending or FileRestoreStatus.Running))
        {
            return new JobSecretsResult(JobSecretsOutcome.Denied, Reason: "no_pending_restore");
        }

        if (restore.SecretsIssuedAt is not null)
        {
            return new JobSecretsResult(JobSecretsOutcome.Denied, Reason: "secrets_already_issued");
        }

        // The source repository: the job's, on its own agent (which may be another agent, F25).
        var job = await jobSecrets.GetAsync(restore.SourceAgentId, restore.JobId, cancellationToken);
        if (job.Outcome != JobSecretsOutcome.Granted)
        {
            return job.Outcome == JobSecretsOutcome.Denied ? new JobSecretsResult(JobSecretsOutcome.Unusable, Reason: "job_missing") : job;
        }

        // Once only: a single statement, so that two concurrent calls cannot both be served.
        var now = timeProvider.GetUtcNow();
        var issued = await db.FileRestores
            .Where(r => r.Id == restoreId && r.TargetAgentId == agentId && r.SecretsIssuedAt == null
                && (r.Status == FileRestoreStatus.Pending || r.Status == FileRestoreStatus.Running))
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.SecretsIssuedAt, now), cancellationToken);
        if (issued != 1)
        {
            return new JobSecretsResult(JobSecretsOutcome.Denied, Reason: "secrets_already_issued");
        }

        // The repository only: never the passwords of the job's database instances.
        return job with { Secrets = job.Secrets! with { DatabasePasswords = new Dictionary<Guid, string>() } };
    }
}

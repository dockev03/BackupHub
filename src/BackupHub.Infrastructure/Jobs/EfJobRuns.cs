using BackupHub.Application.Alerts;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// Runs recorded from the agents, in the tenant in scope (S19: the session's, or the certificate's on the stream).
/// Idempotent: a known run is changed by its domain transitions only, and a creation that loses a race on the key
/// (<c>RunAccepted</c> through the API and <c>STARTED</c> on the stream) applies the event to the winner. The context
/// may live as long as an agent stream: the tracker is cleared after each call.
/// </summary>
internal sealed class EfJobRuns(BackupHubDbContext db, TimeProvider timeProvider, IRunAlerts alerts) : IJobRuns
{
    public async Task<JobRunDto?> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var run = await db.JobRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        return run is null ? null : ToDto(run);
    }

    public async Task<JobRunPage> ListAsync(Guid? jobId, Guid? agentId, int pageSize, RunPageCursor? after, CancellationToken cancellationToken)
    {
        var query = db.JobRuns.AsNoTracking();
        if (jobId is { } job)
        {
            query = query.Where(r => r.JobId == job);
        }

        if (agentId is { } agent)
        {
            query = query.Where(r => r.AgentId == agent);
        }

        if (after is not null)
        {
            var startedAt = after.StartedAt;
            var id = after.Id;
            query = query.Where(r => r.StartedAt < startedAt || (r.StartedAt == startedAt && r.Id.CompareTo(id) < 0));
        }

        // One more than the page: tells whether another page follows.
        var runs = await query.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).Take(pageSize + 1).ToListAsync(cancellationToken);
        var items = runs.Take(pageSize).Select(ToDto).ToList();
        var next = runs.Count > pageSize ? new RunPageCursor(runs[pageSize - 1].StartedAt, runs[pageSize - 1].Id).Encode() : null;
        return new JobRunPage(items, next);
    }

    public async Task RecordAcceptedAsync(Guid agentId, Guid jobId, Guid runId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await RecordAsync(
            runId,
            () => JobRun.Start(runId, jobId, agentId, RunTrigger.Manual, now, now),
            static _ => false,
            cancellationToken);
    }

    public async Task<RunEventOutcome> RecordEventAsync(Guid agentId, JobRunEvent jobEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobEvent);
        try
        {
            var known = await db.JobRuns.AsNoTracking()
                .Where(r => r.Id == jobEvent.RunId)
                .Select(r => new { r.JobId, r.AgentId })
                .SingleOrDefaultAsync(cancellationToken);
            if (known is null)
            {
                // A new run: only for a job of this agent (another agent's job is refused, without telling which).
                if (!await db.BackupJobs.AnyAsync(j => j.Id == jobEvent.JobId && j.AgentId == agentId, cancellationToken))
                {
                    return RunEventOutcome.Refused;
                }
            }
            else if (known.JobId != jobEvent.JobId || known.AgentId != agentId)
            {
                return RunEventOutcome.Refused;
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var now = timeProvider.GetUtcNow();
        var at = JobRun.EventTime(jobEvent.TimestampUnixMs, now);
        var changed = await RecordAsync(
            jobEvent.RunId,
            () => jobEvent.Status == RunStatus.Running
                ? JobRun.Start(jobEvent.RunId, jobEvent.JobId, agentId, jobEvent.Trigger, at, now)
                : JobRun.Ended(jobEvent.RunId, jobEvent.JobId, agentId, jobEvent.Trigger, jobEvent.Status, at, jobEvent.Summary, jobEvent.Message, now),
            run => run.Matches(jobEvent.JobId, agentId) && (jobEvent.Status == RunStatus.Running
                ? run.Status == RunStatus.Lost && run.Seen(now)
                : run.Finish(jobEvent.Status, at, jobEvent.Summary, jobEvent.Message, now)),
            cancellationToken);
        if (jobEvent.Status == RunStatus.Succeeded && jobEvent.RepositoryInitialized)
        {
            await MarkRepositoryInitializedAsync(agentId, jobEvent.JobId, at, cancellationToken);
        }

        if (changed && jobEvent.Status is RunStatus.Succeeded or RunStatus.Failed)
        {
            // Queues the e-mail alert the job asks for (F36); the send itself is the dispatcher's.
            await alerts.OnRunEndedAsync(jobEvent.RunId, cancellationToken);
        }

        return changed ? RunEventOutcome.Recorded : RunEventOutcome.Unchanged;
    }

    /// <summary>The repository of the job's agent on its destination; nothing when the job was deleted since.</summary>
    private async Task MarkRepositoryInitializedAsync(Guid agentId, Guid jobId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        try
        {
            var repository = await (
                from job in db.BackupJobs
                where job.Id == jobId && job.AgentId == agentId
                join candidate in db.Repositories on new { job.AgentId, job.DestinationId } equals new { candidate.AgentId, candidate.DestinationId }
                select candidate).SingleOrDefaultAsync(cancellationToken);
            if (repository is not null && repository.MarkInitialized(at))
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public Task<bool> IsRunningAsync(Guid agentId, Guid jobId, Guid runId, CancellationToken cancellationToken) =>
        db.JobRuns.AsNoTracking().AnyAsync(
            r => r.Id == runId && r.JobId == jobId && r.AgentId == agentId && r.Status == RunStatus.Running,
            cancellationToken);

    public async Task ReportRunningAsync(Guid agentId, Guid runId, CancellationToken cancellationToken)
    {
        try
        {
            var run = await db.JobRuns.SingleOrDefaultAsync(r => r.Id == runId && r.AgentId == agentId, cancellationToken);
            if (run is not null && run.Seen(timeProvider.GetUtcNow()))
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// One statement with the rule of <see cref="JobRun.MarkLostIfSilent"/>: an end recorded meanwhile is not
    /// overwritten, since the statement only touches runs still running and silent.
    /// </summary>
    public Task<int> MarkLostAsync(DateTimeOffset silentSince, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var cutoff = silentSince.ToUniversalTime();
        return db.JobRuns
            .Where(r => r.Status == RunStatus.Running && r.LastSeenAt < cutoff)
            .ExecuteUpdateAsync(
                set => set.SetProperty(r => r.Status, RunStatus.Lost).SetProperty(r => r.FinishedAt, now),
                cancellationToken);
    }

    /// <summary>
    /// Creates the run, or applies <paramref name="apply"/> to the known one. A concurrent creation of the same run
    /// fails on the key: the event is applied to the winner, once.
    /// </summary>
    /// <returns>True when the run was created or changed.</returns>
    private async Task<bool> RecordAsync(Guid runId, Func<JobRun> create, Func<JobRun, bool> apply, CancellationToken cancellationToken)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var run = await db.JobRuns.SingleOrDefaultAsync(r => r.Id == runId, cancellationToken);
                if (run is not null)
                {
                    if (!apply(run))
                    {
                        return false;
                    }

                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                }

                db.JobRuns.Add(create());
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                }
                catch (DbUpdateException)
                {
                    db.ChangeTracker.Clear();
                    if (attempt > 0)
                    {
                        // The key is taken by a run this tenant cannot see: never another tenant's run (S19).
                        return false;
                    }
                }
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private static JobRunDto ToDto(JobRun run) => new(
        run.Id,
        run.JobId,
        run.AgentId,
        run.Trigger,
        run.Status,
        run.StartedAt,
        run.FinishedAt,
        run.SnapshotId,
        run.FilesNew,
        run.FilesChanged,
        run.FilesUnmodified,
        run.DataAddedBytes,
        run.TotalBytesProcessed,
        run.DurationMs,
        run.ErrorMessage);
}

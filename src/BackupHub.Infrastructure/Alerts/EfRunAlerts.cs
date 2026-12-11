using BackupHub.Application.Alerts;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Jobs;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>
/// Turns the end of a run, and a job left too long without success, into queued mails (F36). Nothing is sent here:
/// the dispatcher sends. Idempotent (<see cref="MailMessage.DedupKey"/>), and a late alert goes out once per
/// lateness: the job remembers it until its next success, which sends the recovery alert.
/// </summary>
internal sealed class EfRunAlerts(
    BackupHubDbContext db,
    IAlertThresholds thresholds,
    ICronSchedule cron,
    TimeProvider timeProvider) : IRunAlerts
{
    public async Task OnRunEndedAsync(Guid runId, CancellationToken cancellationToken)
    {
        try
        {
            var run = await db.JobRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, cancellationToken);
            if (run is null || run.Status is not (RunStatus.Succeeded or RunStatus.Failed))
            {
                return;
            }

            // A deleted job has nobody to tell.
            var job = await db.BackupJobs.SingleOrDefaultAsync(j => j.Id == run.JobId, cancellationToken);
            if (job is null)
            {
                return;
            }

            var now = timeProvider.GetUtcNow();
            var agentName = await db.Agents.AsNoTracking().Where(a => a.Id == run.AgentId).Select(a => a.Name).SingleOrDefaultAsync(cancellationToken);
            var model = new MailModel(
                job.Name,
                agentName,
                job.Id,
                run.Id,
                run.StartedAt,
                run.FinishedAt,
                run.DurationMs ?? (run.FinishedAt is { } end ? (long)(end - run.StartedAt).TotalMilliseconds : null),
                run.DataAddedBytes,
                run.TotalBytesProcessed,
                run.ErrorMessage,
                null,
                null);
            var wantsMail = job.AlertRecipients.Count > 0;
            if (run.Status == RunStatus.Failed)
            {
                if (wantsMail && job.AlertOnFailure)
                {
                    Queue(MailKind.RunFailed, $"run:{run.Id:N}:failed", job, model, now);
                }
            }
            else
            {
                // A success ends the lateness; the recovery mail replaces the plain success mail.
                var recovered = job.ClearLate();
                if (wantsMail && recovered && job.AlertOnLate)
                {
                    Queue(MailKind.JobRecovered, $"run:{run.Id:N}:recovered", job, model, now);
                }
                else if (wantsMail && job.AlertOnSuccess)
                {
                    Queue(MailKind.RunSucceeded, $"run:{run.Id:N}:succeeded", job, model, now);
                }
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // The same event was queued meanwhile: one mail is enough.
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<int> SweepLateJobsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            var jobs = await db.BackupJobs
                .Where(j => j.Enabled && j.Cron != null && j.AlertOnLate && j.LateNotifiedAt == null)
                .ToListAsync(cancellationToken);
            jobs = [.. jobs.Where(j => j.AlertRecipients.Count > 0)];
            if (jobs.Count == 0)
            {
                return 0;
            }

            var ids = jobs.Select(j => j.Id).ToList();
            var lastSuccess = (await db.JobRuns.AsNoTracking()
                    .Where(r => r.Status == RunStatus.Succeeded && ids.Contains(r.JobId))
                    .GroupBy(r => r.JobId)
                    .Select(g => new { JobId = g.Key, At = g.Max(r => r.FinishedAt) })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.JobId, x => x.At);
            var agentNames = (await db.Agents.AsNoTracking().Select(a => new { a.Id, a.Name }).ToListAsync(cancellationToken))
                .ToDictionary(a => a.Id, a => a.Name);
            var factor = (await thresholds.GetAsync(cancellationToken)).LateFactor;

            var queued = 0;
            foreach (var job in jobs)
            {
                var upcoming = job.Schedule!.NextOccurrences(cron, now, 2);
                if (upcoming.Count < 2)
                {
                    continue;
                }

                var lateAfter = job.Alerts.LateAfter(upcoming[1] - upcoming[0], factor);
                var since = lastSuccess.GetValueOrDefault(job.Id) ?? job.CreatedAt;
                if (now - since <= lateAfter || !job.MarkLateNotified(now))
                {
                    continue;
                }

                var model = new MailModel(
                    job.Name,
                    agentNames.GetValueOrDefault(job.AgentId),
                    job.Id,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    lastSuccess.ContainsKey(job.Id) ? since : null,
                    (long)lateAfter.TotalMinutes);
                Queue(MailKind.JobLate, $"late:{job.Id:N}:{now.UtcTicks}", job, model, now);
                queued++;
            }

            if (queued > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }

            return queued;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private void Queue(MailKind kind, string key, BackupJob job, MailModel model, DateTimeOffset now) =>
        db.MailMessages.Add(MailMessage.Queue(Guid.CreateVersion7(now), kind, key, job.AlertRecipients, model, now));
}

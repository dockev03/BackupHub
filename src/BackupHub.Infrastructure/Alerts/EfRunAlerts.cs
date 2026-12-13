using BackupHub.Application.Alerts;
using BackupHub.Domain.Jobs;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>
/// Turns the end of a run, and a job left too long without success, into notifications (F36, phase 08). Nothing is
/// queued here directly: the engine matches the rules, the job's e-mail alerts being some of them. A success first ends
/// what the rules reported about the job (a failure, a lateness): each such rule tells the recovery, which replaces the
/// plain success on its channel. A lateness is found once, and forgotten at the next success. A success far from the
/// habit of its job is also an anomaly (F35): kept, and notified once per run.
/// </summary>
internal sealed class EfRunAlerts(
    BackupHubDbContext db,
    NotificationEngine engine,
    IAlertThresholds thresholds,
    ICronSchedule cron,
    TimeProvider timeProvider) : IRunAlerts
{
    private static readonly NotificationEvent[] JobConditions = [NotificationEvent.RunFailed, NotificationEvent.JobLate];

    public async Task OnRunEndedAsync(Guid runId, CancellationToken cancellationToken)
    {
        JobRun? run;
        BackupJob? job;
        string? agentName;
        try
        {
            run = await db.JobRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId, cancellationToken);
            if (run is null || run.Status is not (RunStatus.Succeeded or RunStatus.Failed))
            {
                return;
            }

            // A deleted job has nobody to tell.
            job = await db.BackupJobs.SingleOrDefaultAsync(j => j.Id == run.JobId, cancellationToken);
            if (job is null)
            {
                return;
            }

            agentName = await db.Agents.AsNoTracking().Where(a => a.Id == run.AgentId).Select(a => a.Name).SingleOrDefaultAsync(cancellationToken);
            if (run.Status == RunStatus.Succeeded && job.ClearLate())
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var model = JobRunModels.Of(run, job.Name, agentName);
        var subject = SubjectKeys.Job(job.Id);
        if (run.Status == RunStatus.Failed)
        {
            await engine.PublishAsync(new NotificationOccurrence(NotificationEvent.RunFailed, subject, $"run:{run.Id:N}:failed", run.AgentId, job.Id, model), cancellationToken);
            return;
        }

        var recovered = await engine.ResolveAsync(subject, JobConditions, NotificationEvent.Recovered, model with { Error = null }, $"run:{run.Id:N}:recovered", cancellationToken);
        await engine.PublishAsync(
            new NotificationOccurrence(NotificationEvent.RunSucceeded, subject, $"run:{run.Id:N}:succeeded", run.AgentId, job.Id, model with { Error = null }),
            recovered,
            cancellationToken);

        if (await DetectAnomalyAsync(run, cancellationToken) is { } finding)
        {
            var anomaly = model with
            {
                Error = null,
                AnomalyMetric = finding.Metric,
                AnomalyValue = finding.Value,
                AnomalyUsual = finding.Usual,
                AnomalyRatio = finding.Ratio,
            };
            await engine.PublishAsync(new NotificationOccurrence(NotificationEvent.Anomaly, subject, $"run:{run.Id:N}:anomaly", run.AgentId, job.Id, anomaly), cancellationToken);
        }
    }

    /// <summary>
    /// Compares a successful run with the previous successes of its job (F35) and keeps what is unusual, once per run and
    /// figure. Returns the finding to notify: the volume first, as the likelier sign of files encrypted en masse.
    /// </summary>
    private async Task<AnomalyFinding?> DetectAnomalyAsync(JobRun run, CancellationToken cancellationToken)
    {
        try
        {
            var factor = await db.NotificationSettings.AsNoTracking().Select(s => (int?)s.AnomalyFactor).SingleOrDefaultAsync(cancellationToken)
                ?? AnomalyDetector.DefaultFactor;
            var history = await db.JobRuns.AsNoTracking()
                .Where(r => r.JobId == run.JobId && r.Id != run.Id && r.Status == RunStatus.Succeeded && r.FinishedAt < run.FinishedAt)
                .OrderByDescending(r => r.FinishedAt)
                .Take(AnomalyDetector.HistorySize)
                .Select(r => new RunSample(r.DataAddedBytes, r.DurationMs))
                .ToListAsync(cancellationToken);
            var findings = AnomalyDetector.Detect(history, new RunSample(run.DataAddedBytes, run.DurationMs), factor);
            if (findings.Count == 0)
            {
                return null;
            }

            var known = await db.JobAnomalies.AsNoTracking().Where(a => a.RunId == run.Id).Select(a => a.Metric).ToListAsync(cancellationToken);
            var now = timeProvider.GetUtcNow();
            foreach (var finding in findings.Where(f => !known.Contains(f.Metric)))
            {
                db.JobAnomalies.Add(JobAnomaly.Create(Guid.CreateVersion7(now), run.JobId, run.Id, run.AgentId, finding, now));
            }

            await db.SaveChangesAsync(cancellationToken);
            return findings[0];
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    public async Task<int> SweepLateJobsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var late = new List<NotificationOccurrence>();
        try
        {
            var jobs = await db.BackupJobs
                .Where(j => j.Enabled && j.Cron != null && j.LateNotifiedAt == null)
                .ToListAsync(cancellationToken);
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

            foreach (var job in jobs)
            {
                var lastSuccessAt = lastSuccess.GetValueOrDefault(job.Id);
                if (JobLateness.LateSince(job, lastSuccessAt, now, factor, cron, out var lateAfter) is not { } since || !job.MarkLateNotified(now))
                {
                    continue;
                }

                var model = new NotificationModel
                {
                    JobName = job.Name,
                    AgentName = agentNames.GetValueOrDefault(job.AgentId),
                    JobId = job.Id,
                    AgentId = job.AgentId,
                    LastSuccessAt = lastSuccess.ContainsKey(job.Id) ? since : null,
                    LateAfterMinutes = (long)lateAfter.TotalMinutes,
                };
                late.Add(new NotificationOccurrence(NotificationEvent.JobLate, SubjectKeys.Job(job.Id), $"late:{job.Id:N}:{now.UtcTicks}", job.AgentId, job.Id, model));
            }

            if (late.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        var notified = 0;
        foreach (var occurrence in late)
        {
            notified += await engine.PublishAsync(occurrence, cancellationToken);
        }

        return notified;
    }
}

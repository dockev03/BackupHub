using BackupHub.Domain.Alerts;
using BackupHub.Domain.Jobs;

namespace BackupHub.Infrastructure.Alerts;

/// <summary>
/// When a scheduled job counts as late: no success for more than its tolerated delay (its own hours, or
/// <c>factor</c> periods of its schedule). The alert e-mail and the dashboard share this rule.
/// </summary>
internal static class JobLateness
{
    /// <param name="lastSuccess">The end of the job's last successful run; null if there never was one (the job's creation counts).</param>
    /// <returns>When the quiet period started; null when the job is not late (or not scheduled, or disabled).</returns>
    public static DateTimeOffset? LateSince(BackupJob job, DateTimeOffset? lastSuccess, DateTimeOffset now, int factor, ICronSchedule cron, out TimeSpan lateAfter)
    {
        lateAfter = TimeSpan.Zero;
        if (!job.Enabled || job.Schedule is not { } schedule)
        {
            return null;
        }

        var upcoming = schedule.NextOccurrences(cron, now, 2);
        if (upcoming.Count < 2)
        {
            return null;
        }

        lateAfter = job.Alerts.LateAfter(upcoming[1] - upcoming[0], factor);
        var since = lastSuccess ?? job.CreatedAt;
        return now - since > lateAfter ? since : null;
    }
}

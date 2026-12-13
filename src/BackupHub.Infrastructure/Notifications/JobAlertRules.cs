using BackupHub.Application.Alerts;
using BackupHub.Domain.Alerts;
using BackupHub.Domain.Notifications;
using BackupHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BackupHub.Infrastructure.Notifications;

/// <summary>
/// The « E-mail alerts » section of a job (F36) as rules of the notification engine (phase 08): one rule per box
/// (failure, success, lateness), owned by the job, on the tenant's default e-mail channel, with the job's recipients,
/// without minimal delay nor grouping, so that the job editor behaves as before. A failure and a lateness are followed by
/// their recovery.
/// </summary>
internal static class JobAlertRules
{
    /// <summary>The name of the default e-mail channel: a name of data, the same in every language.</summary>
    public const string DefaultChannelName = "E-mail";

    private static readonly NotificationEvent[] Boxes = [NotificationEvent.RunFailed, NotificationEvent.RunSucceeded, NotificationEvent.JobLate];

    /// <summary>Adds or changes the job's rules in the context; the caller saves them with the job.</summary>
    public static async Task StageAsync(BackupHubDbContext db, Guid jobId, JobAlerts alerts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(alerts);
        var channel = await DefaultChannelAsync(db, now, cancellationToken);
        var owned = await db.NotificationRules.Where(r => r.OwnerJobId == jobId).ToListAsync(cancellationToken);
        foreach (var notificationEvent in Boxes)
        {
            var enabled = notificationEvent switch
            {
                NotificationEvent.RunFailed => alerts.OnFailure,
                NotificationEvent.RunSucceeded => alerts.OnSuccess,
                _ => alerts.OnLate,
            };
            var rule = new ValidRule(
                string.Empty,
                notificationEvent,
                channel.Id,
                enabled,
                RuleFilter.Job(jobId),
                alerts.Recipients,
                null,
                0,
                0,
                NotificationEvents.HasRecovery(notificationEvent));
            if (owned.FirstOrDefault(r => r.Event == notificationEvent) is { } existing)
            {
                existing.Apply(rule, now);
            }
            else
            {
                db.NotificationRules.Add(NotificationRule.Create(Guid.CreateVersion7(now), rule, jobId, now));
            }
        }
    }

    /// <summary>The alerts of each job as the API shows them; a job without rules shows the defaults, without recipient.</summary>
    public static async Task<Dictionary<Guid, (bool OnFailure, bool OnSuccess, bool OnLate, IReadOnlyList<string> Recipients)>> LoadAsync(
        BackupHubDbContext db,
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rules = await db.NotificationRules.AsNoTracking()
            .Where(r => r.OwnerJobId != null && jobIds.Contains(r.OwnerJobId.Value))
            .ToListAsync(cancellationToken);
        return rules.GroupBy(r => r.OwnerJobId!.Value).ToDictionary(
            g => g.Key,
            g => (
                g.Any(r => r.Event == NotificationEvent.RunFailed && r.Enabled),
                g.Any(r => r.Event == NotificationEvent.RunSucceeded && r.Enabled),
                g.Any(r => r.Event == NotificationEvent.JobLate && r.Enabled),
                (IReadOnlyList<string>)(g.FirstOrDefault()?.Recipients ?? [])));
    }

    public static JobAlertsDto Dto((bool OnFailure, bool OnSuccess, bool OnLate, IReadOnlyList<string> Recipients)? alerts, int? lateAfterHours) =>
        alerts is { } a
            ? new JobAlertsDto(a.OnFailure, a.OnSuccess, a.OnLate, a.Recipients, lateAfterHours)
            : new JobAlertsDto(JobAlerts.Default.OnFailure, JobAlerts.Default.OnSuccess, JobAlerts.Default.OnLate, [], lateAfterHours);

    /// <summary>The tenant's default e-mail channel, created (in the context) the first time a job needs it.</summary>
    public static async Task<NotificationChannel> DefaultChannelAsync(BackupHubDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var channel = db.NotificationChannels.Local.FirstOrDefault(c => c.IsDefault)
            ?? await db.NotificationChannels.SingleOrDefaultAsync(c => c.IsDefault, cancellationToken);
        if (channel is null)
        {
            channel = NotificationChannel.CreateDefaultEmail(Guid.CreateVersion7(now), DefaultChannelName, now);
            db.NotificationChannels.Add(channel);
        }

        return channel;
    }
}

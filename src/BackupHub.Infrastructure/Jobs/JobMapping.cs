using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BackupHub.Application.Alerts;
using BackupHub.Application.Jobs;
using BackupHub.Domain.Jobs;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>A job as the API and the agent's schedule see it.</summary>
internal static class JobMapping
{
    public static BackupJobDto ToDto(BackupJob job, ICronSchedule cron, DateTimeOffset now)
    {
        var schedule = job.Schedule;
        var next = job.Enabled && schedule is not null ? schedule.NextOccurrences(cron, now, 1) : [];
        var retention = job.Retention;
        return new BackupJobDto(
            job.Id,
            job.AgentId,
            job.DestinationId,
            job.Name,
            job.Enabled,
            [.. job.Sources.Select(JobSourceDto.From)],
            job.Excludes,
            ToDto(job.Bandwidth),
            schedule is null ? null : new JobScheduleDto(schedule.Cron, schedule.TimeZone, schedule.CatchUp),
            new RetentionDto(
                retention.KeepLast,
                retention.KeepDaily,
                retention.KeepWeekly,
                retention.KeepMonthly,
                retention.KeepYearly,
                RetentionPolicy.ModeName(retention.Prune)),
            new JobHooksDto(job.PreHook, job.PostHook, job.ContinueOnPreHookFailure),
            new JobAlertsDto(job.AlertOnFailure, job.AlertOnSuccess, job.AlertOnLate, job.AlertRecipients, job.AlertLateAfterHours),
            next.Count > 0 ? next[0] : null,
            job.Revision,
            job.CreatedAt,
            job.UpdatedAt,
            job.DockerConsistency is { } consistency ? new DockerConsistencyDto(consistency.Project, consistency.MaxStopSeconds) : null);
    }

    /// <summary>
    /// Names a set of jobs and of the agent's database instances: SHA-256 of the sorted (id, revision) pairs, 32
    /// hexadecimal characters. Any change of a job or an instance raises its revision; one added or deleted changes the
    /// set. Without instances the value is the one of the jobs alone (05a-1). The tenant's minimum age of snapshots
    /// (07b, S15) counts only when it is not the default, so that the revisions known before stay valid. Nothing is
    /// stored for it.
    /// </summary>
    public static string ScheduleRevision(
        IEnumerable<(Guid Id, int Revision)> jobs,
        IEnumerable<(Guid Id, int Revision)>? instances = null,
        int minimumRetentionDays = Domain.Maintenance.ProtectionSettings.DefaultMinimumRetentionDays)
    {
        var text = new StringBuilder();
        foreach (var (id, revision) in jobs.OrderBy(j => j.Id))
        {
            text.Append(id.ToString("D")).Append(':').Append(revision.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        foreach (var (id, revision) in (instances ?? []).OrderBy(i => i.Id))
        {
            text.Append("db:").Append(id.ToString("D")).Append(':').Append(revision.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        if (minimumRetentionDays != Domain.Maintenance.ProtectionSettings.DefaultMinimumRetentionDays)
        {
            text.Append("min:").Append(minimumRetentionDays.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static BandwidthLimitDto? ToDto(BandwidthLimit? limit) => limit is null
        ? null
        : new BandwidthLimitDto(
            limit.DefaultKiBPerSecond,
            limit.TimeZone,
            [.. limit.Windows.Select(w => new BandwidthWindowDto(
                w.Start.ToString("HH:mm", CultureInfo.InvariantCulture),
                w.End.ToString("HH:mm", CultureInfo.InvariantCulture),
                BandwidthLimit.DayNames(w.Days),
                w.KiBPerSecond))]);
}

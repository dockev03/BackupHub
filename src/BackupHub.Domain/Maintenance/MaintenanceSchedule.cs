namespace BackupHub.Domain.Maintenance;

/// <summary>
/// When the maintenance pass starts a periodic operation (07b: integrity check of a repository, restore test of a job):
/// enabled, nothing of the kind waiting or running, the last success older than the interval (or none), and the last
/// attempt older than <see cref="RetryAfter"/> so that an operation which keeps failing is not started at every pass.
/// </summary>
public static class MaintenanceSchedule
{
    public const int MinIntervalDays = 1;

    public const int MaxIntervalDays = 90;

    /// <summary>After a failure (agent busy, offline, error), how long before trying again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(6);

    public static bool IsValidInterval(int days) => days is >= MinIntervalDays and <= MaxIntervalDays;

    /// <param name="lastSuccessAt">When the last successful operation of this kind was asked.</param>
    /// <param name="lastAttemptAt">When the last operation of this kind, whatever its end, was asked.</param>
    /// <param name="active">An operation of this kind is waiting or running.</param>
    public static bool IsDue(bool enabled, int intervalDays, DateTimeOffset? lastSuccessAt, DateTimeOffset? lastAttemptAt, bool active, DateTimeOffset now)
    {
        if (!enabled || active)
        {
            return false;
        }

        if (lastAttemptAt is { } attempt && now - attempt < RetryAfter && lastSuccessAt != attempt)
        {
            return false;
        }

        return lastSuccessAt is not { } success || now - success >= TimeSpan.FromDays(intervalDays);
    }
}

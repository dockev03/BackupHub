using BackupHub.Contracts.V1;
using Cronos;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// When a scheduled job runs, on the agent's clock (PHASE-05, 05a-2): the job's 5-field cron read by Cronos (the
/// parser the server validates with) in the job's IANA time zone. A skipped hour in spring runs once at the change, a
/// repeated hour in autumn runs once, an interval (<c>*/5</c>) keeps its interval in real time.
/// </summary>
public sealed class CronPlan
{
    private readonly CronExpression _expression;
    private readonly TimeZoneInfo _zone;

    private CronPlan(string cron, string timeZone, CronExpression expression, TimeZoneInfo zone)
    {
        Cron = cron;
        TimeZone = timeZone;
        _expression = expression;
        _zone = zone;
    }

    public string Cron { get; }

    public string TimeZone { get; }

    /// <summary>The plan of a job, or null when it runs on demand only (no cron) or cannot be read on this machine.</summary>
    /// <param name="error">Why a cron that is set cannot be used; empty otherwise.</param>
    public static CronPlan? TryCreate(JobDefinition job, out string error)
    {
        ArgumentNullException.ThrowIfNull(job);
        error = string.Empty;
        if (job.Cron.Length == 0)
        {
            return null;
        }

        // Exactly 5 fields, as the server checks: Cronos would also read macros such as @daily.
        if (job.Cron.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5
            || !CronExpression.TryParse(job.Cron, CronFormat.Standard, out var expression))
        {
            error = "Invalid cron expression.";
            return null;
        }

        try
        {
            return new CronPlan(job.Cron, job.Timezone, expression, TimeZoneInfo.FindSystemTimeZoneById(job.Timezone));
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            error = "Unknown time zone on this machine.";
            return null;
        }
    }

    /// <summary>The first occurrence strictly after <paramref name="after"/>; null when there is none.</summary>
    public DateTimeOffset? NextAfter(DateTimeOffset after) => _expression.GetNextOccurrence(after, _zone, inclusive: false);

    /// <summary>Whether an occurrence fell in (<paramref name="since"/>, <paramref name="now"/>]: a run was missed.</summary>
    public bool MissedBetween(DateTimeOffset since, DateTimeOffset now) => NextAfter(since) is { } next && next <= now;

    /// <summary>Same expression and same zone: a schedule resent unchanged keeps its next occurrence.</summary>
    public bool SameAs(CronPlan other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(Cron, other.Cron, StringComparison.Ordinal) && string.Equals(TimeZone, other.TimeZone, StringComparison.Ordinal);
    }
}

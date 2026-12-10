using BackupHub.Domain.Jobs;
using Cronos;

namespace BackupHub.Infrastructure.Jobs;

/// <summary>
/// <see cref="ICronSchedule"/> with Cronos (MIT), the parser the agent uses too: 5 fields (no seconds), time zones and
/// daylight saving time handled by the library (a skipped time runs at the change, a repeated time runs once).
/// </summary>
internal sealed class CronosSchedule : ICronSchedule
{
    public bool TryValidate(string expression, out string reason)
    {
        ArgumentNullException.ThrowIfNull(expression);
        reason = string.Empty;
        // Exactly 5 fields (PHASE-05): Cronos would also read macros such as @daily, kept out of the contract.
        if (expression.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length != 5)
        {
            reason = "Five fields expected: minute, hour, day of month, month, day of week.";
            return false;
        }

        if (!CronExpression.TryParse(expression, CronFormat.Standard, out _))
        {
            reason = "Invalid cron expression.";
            return false;
        }

        return true;
    }

    public DateTimeOffset? NextAfter(string expression, DateTimeOffset after, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return CronExpression.Parse(expression, CronFormat.Standard).GetNextOccurrence(after, zone, inclusive: false);
    }
}

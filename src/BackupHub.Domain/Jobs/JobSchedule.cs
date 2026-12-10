namespace BackupHub.Domain.Jobs;

/// <summary>
/// Reads 5-field cron expressions (port: the parser lives in the infrastructure, the agent uses the same one). Times are
/// worked out in a time zone, daylight saving time included: a time skipped in spring runs once at the change, a time
/// repeated in autumn runs once.
/// </summary>
public interface ICronSchedule
{
    /// <summary>False with a readable reason when the expression is not a valid 5-field cron expression.</summary>
    bool TryValidate(string expression, out string reason);

    /// <summary>The first occurrence strictly after <paramref name="after"/>, or null when there is none.</summary>
    /// <param name="expression">An expression accepted by <see cref="TryValidate"/>.</param>
    DateTimeOffset? NextAfter(string expression, DateTimeOffset after, TimeZoneInfo zone);
}

/// <summary>A schedule as received from the API: nothing is trusted before <see cref="JobSchedule.TryCreate"/>.</summary>
/// <param name="CatchUp">Absent means true.</param>
public sealed record JobScheduleInput(string? Cron, string? TimeZone, bool? CatchUp);

/// <summary>
/// When a job runs on its own (PHASE-05): a 5-field cron expression read in an IANA time zone, on the agent's clock.
/// A job without schedule runs only on demand. <see cref="CatchUp"/>: an agent that was off at the planned time runs the
/// job once when it starts again, if the last success is older than one period.
/// </summary>
public sealed record JobSchedule
{
    public const string DefaultTimeZone = "Europe/Paris";
    public const int CronMaxLength = 128;
    public const int TimeZoneMaxLength = 64;

    /// <summary>Two runs of a job are at least this far apart: Google Drive is not hammered (decision 05a).</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(5);

    /// <summary>Occurrences looked at for <see cref="MinInterval"/>: every daily, weekly and monthly pattern shows up.</summary>
    private const int IntervalCheckOccurrences = 4000;

    private static readonly TimeSpan IntervalCheckSpan = TimeSpan.FromDays(400);

    /// <summary>A fixed start: the check gives the same answer whatever the day.</summary>
    private static readonly DateTimeOffset IntervalCheckStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private JobSchedule(string cron, string timeZone, bool catchUp)
    {
        Cron = cron;
        TimeZone = timeZone;
        CatchUp = catchUp;
    }

    /// <summary>Fields separated by single spaces.</summary>
    public string Cron { get; }

    /// <summary>IANA identifier.</summary>
    public string TimeZone { get; }

    public bool CatchUp { get; }

    /// <summary>Rebuilds a schedule already validated and stored (no check).</summary>
    public static JobSchedule Restore(string cron, string timeZone, bool catchUp) => new(cron, timeZone, catchUp);

    /// <param name="schedule">Null when the input is absent or has no cron expression: the job runs only on demand.</param>
    /// <param name="errors">Field (<c>schedule.cron</c>, <c>schedule.timeZone</c>) to messages, empty when valid.</param>
    public static bool TryCreate(JobScheduleInput? input, ICronSchedule parser, out JobSchedule? schedule, out Dictionary<string, string[]> errors)
    {
        ArgumentNullException.ThrowIfNull(parser);
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        schedule = null;
        if (input is null || string.IsNullOrWhiteSpace(input.Cron))
        {
            return true;
        }

        var timeZone = string.IsNullOrWhiteSpace(input.TimeZone) ? DefaultTimeZone : input.TimeZone.Trim();
        TimeZoneInfo? zone = null;
        if (timeZone.Length > TimeZoneMaxLength || !TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out zone))
        {
            errors["schedule.timeZone"] = ["Unknown time zone: use an IANA identifier such as Europe/Paris."];
        }

        var cron = Normalize(input.Cron);
        if (cron.Length > CronMaxLength || cron.Any(char.IsControl))
        {
            errors["schedule.cron"] = [$"At most {CronMaxLength} characters, without control characters."];
        }
        else if (!parser.TryValidate(cron, out var error))
        {
            errors["schedule.cron"] = [error];
        }
        else if (zone is not null && CheckInterval(cron, zone, parser) is { } intervalError)
        {
            errors["schedule.cron"] = [intervalError];
        }

        if (errors.Count > 0)
        {
            return false;
        }

        schedule = new JobSchedule(cron, timeZone, input.CatchUp ?? true);
        return true;
    }

    /// <summary>The next <paramref name="count"/> occurrences after <paramref name="after"/>, fewer when the expression stops.</summary>
    public IReadOnlyList<DateTimeOffset> NextOccurrences(ICronSchedule parser, DateTimeOffset after, int count)
    {
        ArgumentNullException.ThrowIfNull(parser);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
        var occurrences = new List<DateTimeOffset>(count);
        var cursor = after;
        while (occurrences.Count < count && parser.NextAfter(Cron, cursor, zone) is { } next)
        {
            occurrences.Add(next);
            cursor = next;
        }

        return occurrences;
    }

    private static string Normalize(string cron) =>
        string.Join(' ', cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string? CheckInterval(string cron, TimeZoneInfo zone, ICronSchedule parser)
    {
        var end = IntervalCheckStart + IntervalCheckSpan;
        if (parser.NextAfter(cron, IntervalCheckStart, zone) is not { } previous)
        {
            // An expression for a day that does not exist (30 February): it would never run.
            return "This expression never runs.";
        }

        for (var i = 0; i < IntervalCheckOccurrences && previous < end; i++)
        {
            if (parser.NextAfter(cron, previous, zone) is not { } next)
            {
                break;
            }

            if (next - previous < MinInterval)
            {
                return $"Two runs must be at least {MinInterval.TotalMinutes:0} minutes apart.";
            }

            previous = next;
        }

        return null;
    }
}

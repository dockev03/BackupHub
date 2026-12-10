using BackupHub.Contracts.V1;

namespace BackupHub.Agent.Jobs;

/// <summary>
/// The upload limit that applies when a run starts (F12). The server sends the job's windows; the agent reads them in the
/// job's time zone and decides alone, once, at the start: the limit does not change during the run. Nothing the server
/// sent is trusted: a window that makes no sense is skipped, and the first window that holds the moment wins.
/// </summary>
public static class BandwidthPlan
{
    /// <summary>The largest limit restic is given (1 TiB/s, as the server accepts).</summary>
    public const int MaxKiBPerSecond = 1 << 30;

    private const int MinutesPerDay = 24 * 60;

    /// <param name="limit">The job's limit; null means unlimited.</param>
    /// <param name="now">The moment the run starts.</param>
    /// <param name="timeZoneUnknown">The time zone is not known on this machine: the windows were ignored, only the default limit applies.</param>
    /// <returns>The limit in KiB/s, or null when the upload is not limited.</returns>
    public static int? Resolve(BandwidthLimit? limit, DateTimeOffset now, out bool timeZoneUnknown)
    {
        timeZoneUnknown = false;
        if (limit is null)
        {
            return null;
        }

        var fallback = Normalize(limit.DefaultKibPerSecond);
        if (limit.Windows.Count == 0)
        {
            return fallback;
        }

        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(limit.TimeZone);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            timeZoneUnknown = true;
            return fallback;
        }

        var local = TimeZoneInfo.ConvertTime(now, zone);
        var minute = (local.Hour * 60) + local.Minute;
        var today = ((int)local.DayOfWeek + 6) % 7;
        var yesterday = (today + 6) % 7;

        foreach (var window in limit.Windows)
        {
            if (Holds(window, minute, today, yesterday))
            {
                return Normalize(window.KibPerSecond);
            }
        }

        return fallback;
    }

    /// <summary>0 or less means unlimited; above the largest limit, the largest limit.</summary>
    private static int? Normalize(int kibPerSecond) => kibPerSecond <= 0 ? null : Math.Min(kibPerSecond, MaxKiBPerSecond);

    private static bool Holds(BandwidthWindow window, int minute, int today, int yesterday)
    {
        if (window.StartMinute is < 0 or >= MinutesPerDay || window.EndMinute is < 0 or >= MinutesPerDay || window.StartMinute == window.EndMinute)
        {
            return false;
        }

        if (window.EndMinute > window.StartMinute)
        {
            return HasDay(window, today) && minute >= window.StartMinute && minute < window.EndMinute;
        }

        // Crosses midnight: the evening belongs to the day it starts on, the morning to the day before.
        return (HasDay(window, today) && minute >= window.StartMinute) || (HasDay(window, yesterday) && minute < window.EndMinute);
    }

    private static bool HasDay(BandwidthWindow window, int dayIndex) => (window.Days & (1 << dayIndex)) != 0;
}

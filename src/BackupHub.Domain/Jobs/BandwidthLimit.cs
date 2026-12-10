using System.Globalization;

namespace BackupHub.Domain.Jobs;

/// <summary>Days of the week as a mask. The bit values are the ones the protocol carries (<c>BandwidthWindow.days</c>).</summary>
[Flags]
public enum BandwidthDays
{
    None = 0,
    Monday = 1,
    Tuesday = 2,
    Wednesday = 4,
    Thursday = 8,
    Friday = 16,
    Saturday = 32,
    Sunday = 64,
    Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday,
    Weekend = Saturday | Sunday,
    Everyday = Weekdays | Weekend,
}

/// <summary>
/// One time window of the upload limit. <see cref="Start"/> is included, <see cref="End"/> excluded; a window whose end is
/// not after its start crosses midnight (22:00 to 06:00) and belongs to the days of its <em>start</em> (its part after
/// midnight falls on the next day).
/// </summary>
/// <param name="KiBPerSecond">The limit in the window; null means unlimited.</param>
public sealed record BandwidthWindow(TimeOnly Start, TimeOnly End, BandwidthDays Days, int? KiBPerSecond);

/// <summary>A window as received from the API: nothing is trusted before <see cref="BandwidthLimit.TryCreate"/>.</summary>
/// <param name="Days">Day names (<c>mon</c> to <c>sun</c>) or <c>weekdays</c>, <c>weekend</c>, <c>everyday</c>; absent means every day.</param>
public sealed record BandwidthWindowInput(string? Start, string? End, IReadOnlyList<string?>? Days, int? KiBPerSecond);

public sealed record BandwidthLimitInput(int? DefaultKiBPerSecond, string? TimeZone, IReadOnlyList<BandwidthWindowInput?>? Windows);

/// <summary>
/// The upload limit of a job (F12): a default limit and optional windows (hours and days) that replace it, read in
/// <see cref="TimeZone"/>. The agent works out the limit that applies when a run starts and passes it to restic
/// (<c>--limit-upload</c>, in KiB/s). A job without limit has no <see cref="BandwidthLimit"/> at all.
/// </summary>
public sealed record BandwidthLimit
{
    public const string DefaultTimeZone = "Europe/Paris";
    public const int MaxWindows = 16;
    public const int MinKiBPerSecond = 1;

    /// <summary>1 TiB/s: above any link, below the range of an <see cref="int"/>.</summary>
    public const int MaxKiBPerSecond = 1 << 30;

    private const int MinutesPerDay = 24 * 60;
    private const int MinutesPerWeek = 7 * MinutesPerDay;

    private BandwidthLimit(int? defaultKiBPerSecond, string timeZone, IReadOnlyList<BandwidthWindow> windows)
    {
        DefaultKiBPerSecond = defaultKiBPerSecond;
        TimeZone = timeZone;
        Windows = windows;
    }

    /// <summary>The limit outside every window; null means unlimited.</summary>
    public int? DefaultKiBPerSecond { get; }

    /// <summary>IANA identifier in which the windows are read.</summary>
    public string TimeZone { get; }

    public IReadOnlyList<BandwidthWindow> Windows { get; }

    /// <summary>Rebuilds a limit already validated and stored (no check).</summary>
    public static BandwidthLimit Restore(int? defaultKiBPerSecond, string timeZone, IReadOnlyList<BandwidthWindow> windows) =>
        new(defaultKiBPerSecond, timeZone, windows);

    /// <param name="limit">Null when the input is absent or limits nothing (no default limit, no window).</param>
    /// <param name="errors">Field (<c>bandwidth</c>, <c>bandwidth.windows[i]</c>) to messages, empty when valid.</param>
    public static bool TryCreate(BandwidthLimitInput? input, out BandwidthLimit? limit, out Dictionary<string, string[]> errors)
    {
        errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        limit = null;
        if (input is null)
        {
            return true;
        }

        var failures = new List<string>();
        if (input.DefaultKiBPerSecond is { } defaultLimit && !IsValidLimit(defaultLimit))
        {
            failures.Add($"The default limit is between {MinKiBPerSecond} and {MaxKiBPerSecond} KiB/s, or absent for unlimited.");
        }

        var timeZone = string.IsNullOrWhiteSpace(input.TimeZone) ? DefaultTimeZone : input.TimeZone.Trim();
        if (!IsKnownTimeZone(timeZone))
        {
            failures.Add("The time zone is not a known IANA identifier (for example Europe/Paris).");
        }

        var inputs = input.Windows ?? [];
        if (inputs.Count > MaxWindows)
        {
            failures.Add($"At most {MaxWindows} windows.");
        }

        if (failures.Count > 0)
        {
            errors["bandwidth"] = [.. failures];
        }

        var windows = new List<BandwidthWindow>();
        for (var i = 0; i < Math.Min(inputs.Count, MaxWindows); i++)
        {
            if (TryParseWindow(inputs[i], out var window, out var windowErrors))
            {
                windows.Add(window!);
            }
            else
            {
                errors[$"bandwidth.windows[{i}]"] = windowErrors;
            }
        }

        if (errors.Count == 0 && FindOverlap(windows) is { } overlap)
        {
            errors["bandwidth"] = [$"Windows {overlap.First + 1} and {overlap.Second + 1} overlap."];
        }

        if (errors.Count > 0)
        {
            return false;
        }

        if (input.DefaultKiBPerSecond is null && windows.Count == 0)
        {
            return true;
        }

        limit = new BandwidthLimit(input.DefaultKiBPerSecond, timeZone, windows);
        return true;
    }

    private static bool IsValidLimit(int kibPerSecond) => kibPerSecond is >= MinKiBPerSecond and <= MaxKiBPerSecond;

    private static bool IsKnownTimeZone(string id)
    {
        if (id.Length > 64)
        {
            return false;
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);
    }

    private static bool TryParseWindow(BandwidthWindowInput? input, out BandwidthWindow? window, out string[] errors)
    {
        window = null;
        var failures = new List<string>();
        if (input is null)
        {
            errors = ["The window is empty."];
            return false;
        }

        var startOk = TryParseTime(input.Start, out var start);
        var endOk = TryParseTime(input.End, out var end);
        if (!startOk)
        {
            failures.Add("The start is a time as HH:mm (00:00 to 23:59).");
        }

        if (!endOk)
        {
            failures.Add("The end is a time as HH:mm (00:00 to 23:59).");
        }

        if (startOk && endOk && start == end)
        {
            failures.Add("The start and the end must differ.");
        }

        if (input.KiBPerSecond is { } limit && !IsValidLimit(limit))
        {
            failures.Add($"The limit is between {MinKiBPerSecond} and {MaxKiBPerSecond} KiB/s, or absent for unlimited.");
        }

        var days = ParseDays(input.Days, out var dayError);
        if (dayError is not null)
        {
            failures.Add(dayError);
        }

        errors = [.. failures];
        if (failures.Count > 0)
        {
            return false;
        }

        window = new BandwidthWindow(start, end, days, input.KiBPerSecond);
        return true;
    }

    private static bool TryParseTime(string? value, out TimeOnly time) =>
        TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    private static readonly Dictionary<string, BandwidthDays> DayTokens = new(StringComparer.Ordinal)
    {
        ["mon"] = BandwidthDays.Monday,
        ["tue"] = BandwidthDays.Tuesday,
        ["wed"] = BandwidthDays.Wednesday,
        ["thu"] = BandwidthDays.Thursday,
        ["fri"] = BandwidthDays.Friday,
        ["sat"] = BandwidthDays.Saturday,
        ["sun"] = BandwidthDays.Sunday,
        ["weekdays"] = BandwidthDays.Weekdays,
        ["weekend"] = BandwidthDays.Weekend,
        ["everyday"] = BandwidthDays.Everyday,
    };

    private static BandwidthDays ParseDays(IReadOnlyList<string?>? names, out string? error)
    {
        error = null;
        if (names is null || names.Count == 0)
        {
            return BandwidthDays.Everyday;
        }

        var days = BandwidthDays.None;
        foreach (var name in names)
        {
            if (name is null || !DayTokens.TryGetValue(name.Trim().ToLowerInvariant(), out var day))
            {
                error = "A day is mon, tue, wed, thu, fri, sat or sun, or one of weekdays, weekend, everyday.";
                return BandwidthDays.None;
            }

            days |= day;
        }

        return days;
    }

    /// <summary>The names the API shows for a mask: <c>mon</c> to <c>sun</c>, in week order.</summary>
    public static IReadOnlyList<string> DayNames(BandwidthDays days)
    {
        (BandwidthDays Day, string Name)[] all =
        [
            (BandwidthDays.Monday, "mon"),
            (BandwidthDays.Tuesday, "tue"),
            (BandwidthDays.Wednesday, "wed"),
            (BandwidthDays.Thursday, "thu"),
            (BandwidthDays.Friday, "fri"),
            (BandwidthDays.Saturday, "sat"),
            (BandwidthDays.Sunday, "sun"),
        ];
        return [.. all.Where(d => days.HasFlag(d.Day)).Select(d => d.Name)];
    }

    /// <summary>The first pair of windows that share a minute of the week, or null.</summary>
    private static (int First, int Second)? FindOverlap(List<BandwidthWindow> windows)
    {
        var owner = new int[MinutesPerWeek];
        Array.Fill(owner, -1);
        for (var i = 0; i < windows.Count; i++)
        {
            foreach (var minute in MinutesOfWeek(windows[i]))
            {
                if (owner[minute] >= 0 && owner[minute] != i)
                {
                    return (owner[minute], i);
                }

                owner[minute] = i;
            }
        }

        return null;
    }

    /// <summary>The minutes of the week (Monday 00:00 is 0) a window covers; the part after midnight is on the next day.</summary>
    private static IEnumerable<int> MinutesOfWeek(BandwidthWindow window)
    {
        var start = (window.Start.Hour * 60) + window.Start.Minute;
        var end = (window.End.Hour * 60) + window.End.Minute;
        var length = end > start ? end - start : MinutesPerDay - start + end;
        for (var day = 0; day < 7; day++)
        {
            if (!window.Days.HasFlag((BandwidthDays)(1 << day)))
            {
                continue;
            }

            for (var i = 0; i < length; i++)
            {
                yield return ((day * MinutesPerDay) + start + i) % MinutesPerWeek;
            }
        }
    }
}
